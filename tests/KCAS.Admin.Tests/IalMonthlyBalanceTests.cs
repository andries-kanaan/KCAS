using System.ComponentModel.DataAnnotations;
using System.IO.Compression;
using System.Net;
using System.Text;
using KCAS.Admin.Data;
using KCAS.Admin.LegacyImport;
using KCAS.Admin.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;

namespace KCAS.Admin.Tests;

public class IalMonthlyBalanceTests
{
    internal const string Header = "Date of report,Account number,Instrument account numbers,Instrument code,Instrument name,Product,% of account,Market Value in System Currency,Trading Currency,Value,Preferred Currency";
    internal static byte[] Csv(params string[] rows) => Encoding.UTF8.GetBytes(Header + "\n" + string.Join('\n', rows));
    internal static string Row(string account, string amount, string fund = "Moriah Global FoF (USD)", string product = IalMonthlyStatement.ClientProduct,
        string date = "2026/09/30", string share = "25", string currency = "USD", string native = "999", string preferred = "USD",
        string code = "CODE") =>
        $"{date},{account},IA-{account},{code},{fund},{product},{share},{amount},{currency},{native},{preferred}";

    [Fact]
    public void CompletePolicyCanReplaceFundWithCashWithoutNewInvestmentAccount()
    {
        var statement = IalMonthlyStatement.Read(Csv(
            Row("01", "100", fund: "BCP cash account (USD)", share: "100"),
            Row("02", "20", share: "50")));
        var current = new[] { Map("01", "Moriah Global"), Map("02", "Moriah Global"), Map("03", "Moriah Global") };
        var result = IalPolicyReconciliation.Match(statement, current, [], []);
        var cash = Assert.Single(result.Matches);
        Assert.Equal("BCP cash account (USD)", cash.Map.Fund);
        Assert.True(cash.Map.Id < 0);
        Assert.Equal("01", Assert.Single(result.RetiredHoldings).Account);
        Assert.Equal(["02", "03"], result.Missing.Select(m => m.Account));
        Assert.True(result.HasHeldPolicies);
    }

    [Fact]
    public void MissingPolicyWithDuplicateOwnerOrRecentPositiveValuationIsNotTreatedAsSurrendered()
    {
        var statement = IalMonthlyStatement.Read(Csv(Row("02", "100", share: "100")));
        var evidence = new IalSurrenderEvidence(4, 5, new(2026, 9, 9));
        var owner = new IalPolicyOwner("01", 1, "Synthetic", "", "", true, 9, evidence);
        var previous = Map("01", "Moriah Global") with { PreviousDate = new(2026, 8, 31), PreviousUsd = 100 };
        Assert.Empty(IalPolicyReconciliation.Match(statement, [previous], [owner, owner with { Closed = false }], []).RetiredHoldings);
        Assert.Empty(IalPolicyReconciliation.Match(statement, [previous with { PreviousDate = new(2026, 9, 10) }], [owner], []).RetiredHoldings);
        var outOfScope = IalMonthlyStatement.Read(Csv(Row("01", "100", share: "100", product: "Other"),
            Row("02", "100", share: "100")));
        Assert.Empty(IalPolicyReconciliation.Match(outOfScope, [previous], [owner], []).RetiredHoldings);
    }

    [Fact]
    public void NewPolicyCanUseSameDateArchivedOwnerButConflictingOwnerBlocksIt()
    {
        var statement = IalMonthlyStatement.Read(Csv(Row("01", "100", fund: "BCP cash account (USD)", share: "100")));
        var archive = new IalHistoricalHolding(7, "01", "BCP cash account (USD)", "USD", 100m, null);
        Assert.Equal(7, Assert.Single(IalPolicyReconciliation.Match(statement, [], [], [archive]).Matches).Map.LegacyClientId);
        Assert.True(IalPolicyReconciliation.Match(statement, [], [], [archive with { Native = 99m }]).HasHeldPolicies);
        Assert.True(IalPolicyReconciliation.Match(statement, [], [new("01", 8, "Different owner", "", "", false)], [archive]).HasHeldPolicies);
    }

    [Fact]
    public void TreasuryDebitIsPreservedButUnsupportedHoldingDefersTheWholePolicy()
    {
        var valid = IalMonthlyStatement.Read(Csv(Row("01", "104", share: "104"),
            Row("01", "-4", fund: "CIL Treasury account (USD)", share: "-4", code: "CIL")));
        var current = new[] { Map("01", "Moriah Global") };
        var result = IalPolicyReconciliation.Match(valid, current, [], []);
        Assert.Equal(100m, result.Matches.Sum(r => r.Native));
        Assert.False(result.HasHeldPolicies);

        var invalid = IalMonthlyStatement.Read(Csv(Row("01", "90", share: "90"),
            Row("01", "10", fund: "CIL Treasury account (GBP)", share: "10", currency: "GBP", code: "GBP")));
        result = IalPolicyReconciliation.Match(invalid, current, [], []);
        Assert.Empty(result.Matches);
        Assert.Empty(result.RetiredHoldings);
        Assert.Single(result.Missing);
    }

    [Fact]
    public void SterlingCrossRateRequiresBothLegsOnTheSameObservationDate()
    {
        var date = new DateOnly(2026, 9, 30);
        const string usd = "observation_date,DEXSFUS\n2026-09-29,16.4299\n2026-09-30,16.4228";
        const string gbp = "observation_date,DEXUSUK\n2026-09-29,1.3212\n2026-09-30,1.3267";
        var exact = IalExchangeRates.Cross(usd, gbp, date);
        Assert.Equal(21.78812876m, exact.Value);
        Assert.Equal(16.4228m, exact.UsdZarLeg);
        Assert.Equal(1.3267m, exact.GbpUsdLeg);
        Assert.Equal(date, exact.ObservedOn);
        var fallback = IalExchangeRates.Cross(usd, gbp.Replace("1.3267", "."), date);
        Assert.Equal(date.AddDays(-1), fallback.ObservedOn);
        Assert.Equal(16.4299m * 1.3212m, fallback.Value);
        Assert.Throws<ValidationException>(() => IalExchangeRates.Cross(usd, "observation_date,DEXUSUK\n2026-09-28,1.33", date));
    }

    [Fact]
    public async Task FailedFredSterlingLookupUsesSameDateEcbCrossAndCachesItForReview()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var feed = new SterlingFallbackFeed();
        var exchange = new IalExchangeRates(feed, cache);
        var date = new DateOnly(2026, 9, 30);

        var usd = await exchange.FindAsync(date);
        var gbp = await exchange.FindAsync(date, sterling: true);

        Assert.Equal(16.4228m, usd.Value);
        Assert.Equal(IalExchangeRates.OfficialSource, usd.Source);
        Assert.Equal(21.77819641m, gbp.Value);
        Assert.Equal(date, gbp.ObservedOn);
        Assert.Equal(18.6123m, gbp.EurZarLeg);
        Assert.Equal(0.85463m, gbp.EurGbpLeg);
        Assert.Equal(IalExchangeRates.EcbSource, gbp.Source);
        Assert.Equal(gbp, await exchange.FindAsync(date, sterling: true));
        Assert.Equal(3, feed.RequestCount);
    }

    [Fact]
    public void EcbCrossUsesTheLatestCommonDateAndRejectsMismatchedObservations()
    {
        var date = new DateOnly(2026, 9, 30);
        const string head = "KEY,TIME_PERIOD,OBS_VALUE\n";
        const string gbp = "EXR.D.GBP.EUR.SP00.A,2026-09-29,0.85718\n";
        const string zar = "EXR.D.ZAR.EUR.SP00.A,2026-09-29,18.5887\n";
        const string later = "EXR.D.GBP.EUR.SP00.A,2026-09-30,0.85463\nEXR.D.ZAR.EUR.SP00.A,2026-10-01,18.6123\n";
        Assert.Equal(date.AddDays(-1), IalExchangeRates.ParseEcb(head + gbp + zar + later, date).ObservedOn);
        Assert.Throws<ValidationException>(() => IalExchangeRates.ParseEcb(head + later, date));
        Assert.Throws<ValidationException>(() => IalExchangeRates.ParseEcb(head + gbp + gbp + zar, date));
    }

    private sealed class SterlingFallbackFeed : IHttpClientFactory
    {
        public int RequestCount { get; private set; }
        public HttpClient CreateClient(string name) => new(new Handler(this));

        private sealed class Handler(SterlingFallbackFeed feed) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                feed.RequestCount++;
                var uri = request.RequestUri!;
                if (uri.Host == "fred.stlouisfed.org")
                    return Task.FromResult(uri.Query.StartsWith("?id=DEXUSUK&", StringComparison.Ordinal)
                        ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                        : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("observation_date,DEXSFUS\n2026-09-30,16.4228") });

                Assert.Equal("data-api.ecb.europa.eu", uri.Host);
                Assert.Equal("/service/data/EXR/D.GBP+ZAR.EUR.SP00.A", uri.AbsolutePath);
                Assert.Equal("?startPeriod=2026-09-26&endPeriod=2026-09-30&format=csvdata", uri.Query);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("KEY,FREQ,CURRENCY,TIME_PERIOD,OBS_VALUE\n" +
                        "EXR.D.GBP.EUR.SP00.A,D,GBP,2026-09-30,0.85463\nEXR.D.ZAR.EUR.SP00.A,D,ZAR,2026-09-30,18.6123")
                });
            }
        }
    }

    [Fact]
    public void MatchesSterlingOnlyWhenItsNativeValueIsEvidenced()
    {
        const string sterling = "Stable Offshore FoF (GBP)";
        var input = IalMonthlyStatement.Read(Csv(Row("01", "145993.21", preferred: "GBP", native: "110049.68"),
            Row("02", "133", fund: sterling, currency: "GBP", native: "100", preferred: "GBP"),
            Row("03", "85", fund: sterling, currency: "GBP", native: "85", preferred: "USD")));
        var match = IalMonthlyStatement.Match(input, [Map("01", "Moriah Global"), Map("02", sterling), Map("03", sterling)]);
        Assert.Equal(145993.21m, match.Matches.Single(m => m.Currency == "USD").Native);
        Assert.Equal(100m, match.Matches.Single(m => m.Currency == "GBP").Native);
        Assert.Equal("03", Assert.Single(match.Missing).Account);
        Assert.Single(match.Deferred);
    }

    [Fact]
    public void PublishedRatePrefersExactDateAndNeverUsesFutureOrStaleData()
    {
        var date = new DateOnly(2026, 9, 30);
        const string header = "observation_date,DEXSFUS\n";
        var exact = IalExchangeRates.Parse(header + "2026-09-30,16.4228\n2026-09-29,16.4299\n2026-10-01,20", date);
        Assert.Equal(16.4228m, exact.Value);
        Assert.Equal(date, exact.ObservedOn);
        var earlier = IalExchangeRates.Parse(header + "2026-09-30,.\n2026-09-29,16.4299\n2026-10-01,20", date);
        Assert.Equal(date.AddDays(-1), earlier.ObservedOn);
        Assert.Throws<ValidationException>(() => IalExchangeRates.Parse(header + "2026-09-25,16.30\n2026-10-01,20", date));
        Assert.Throws<ValidationException>(() => IalExchangeRates.Parse(header + "2026-09-29,16\n2026-09-29,17", date));
    }

    [Fact]
    public void OverrideRequiresEvidenceAndBundleRetainsObservationDateAndPrecision()
    {
        var date = new DateOnly(2026, 9, 30);
        var imported = new IalReference(IalExchangeRates.Usd, date.AddDays(-1), 16.4299m);
        Assert.Throws<ValidationException>(() => IalExchangeRates.Manual(date, new(16.4299m, null, "Policy", "Reason"), null));
        Assert.Throws<ValidationException>(() => IalExchangeRates.Manual(date, new(null, null, "Policy", ""), imported));
        Assert.Throws<ValidationException>(() => IalExchangeRates.Manual(date, new(16m, null, "Policy", "Reason"), imported));
        var rate = IalExchangeRates.Manual(date, new(null, null, "Kanaan rate sheet", "Preserve valuation basis"), imported);
        Assert.Equal(imported.Value, rate.Value);
        Assert.Equal("Preserve valuation basis", rate.OverrideReason);
        using var archive = new ZipArchive(new MemoryStream(IalMonthlyStatement.LegacyBundle(date, [], [imported])));
        using var reader = new StreamReader(archive.GetEntry("miscDollar Exchange Rate.csv")!.Open());
        Assert.Equal("29-Sep-2026,16.4299", reader.ReadLine());
    }

    [Fact]
    public void MatchesIndependentlyOfOrderUsesSystemValueAndKeepsMappedSmallPositions()
    {
        var input = IalMonthlyStatement.Read(Csv(Row("02", "480", fund: "Stable Offshore FoF (USD)"),
            Row("01", "1.25", share: "0.1"), Row("03", "200000", product: "Sub-funds Cell2"),
            Row("04", "88"), Row("05", "2", share: "0.01")));
        var result = IalMonthlyStatement.Match(input, [Map("01", "Moriah Global"), Map("02", "Stable Offshore"), Map("06", "Moriah Global")]);
        Assert.Equal([1.25m, 480m], result.Matches.Select(x => x.Position.SystemValue));
        Assert.Equal("06", Assert.Single(result.Missing).Account);
        Assert.Equal("04", Assert.Single(result.Unmapped).Account);
        Assert.Equal(2, result.Excluded);
    }

    [Fact]
    public void DuplicatePositionsAndMixedDatesAreNotAccepted()
    {
        var holding = Map("01", "Moriah Global");
        Assert.Single(IalMonthlyStatement.Match(IalMonthlyStatement.Read(Csv(Row("01", "600"), Row("01", "700"))), [holding]).Blockers);
        Assert.Throws<ValidationException>(() => IalMonthlyStatement.Read(Csv(Row("01", "600"), Row("02", "700", date: "2026/08/31"))));
    }

    [Fact]
    public void NegativePositionIsDeferredRatherThanAppliedOrTreatedAsZero()
    {
        var result = IalMonthlyStatement.Match(IalMonthlyStatement.Read(Csv(Row("01", "-10"))), [Map("01", "Moriah Global")]);
        Assert.Empty(result.Matches);
        Assert.Equal("01", Assert.Single(result.Missing).Account);
        Assert.Contains("negative", Assert.Single(result.Deferred));
    }

    private static IalBalanceMap Map(string account, string fund) =>
        new(1, account, account, 1, "Synthetic", fund, null, null, "", fund, "", IalMonthlyStatement.Administrator);
}

[Collection(KcasTestCollection.Name)]
public class IalMonthlyBalanceWorkflowTests(KcasWebApplicationFactory factory)
{
    [Fact]
    public async Task StatementKeepsDatedZeroAndSurrenderSeparateAndPreservesPreviousMonth()
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var actor = await ClientOnboardingServiceTests.ActorAsync(scope, KcasRoles.Administrator);
        var tag = Guid.NewGuid().ToString("N")[..10];
        var client = new Client { DisplayName = "Synthetic IAL " + tag, LegacyClientId = Random.Shared.Next(3_000_000, 5_000_000) };
        db.Add(client);
        await db.SaveChangesAsync();
        var date = new DateOnly(2026, 10, 31);
        var before = date.AddMonths(-1);
        var approvedEnd = new DateOnly(2026, 10, 10);
        var suffixes = new[] { "Closed", "Absent", "Current", "RequestOnly" };
        var accounts = suffixes.Select(suffix => new ClientInvestmentAccount
        {
            ClientId = client.Id, AccountNumber = tag + suffix, Administrator = "International Assurance Limited PCC", IsFinal = true,
            SurrenderDate = suffix is "Closed" or "RequestOnly" ? approvedEnd : null
        }).ToArray();
        db.AddRange(accounts);
        db.AddRange(accounts.Select((a, i) => new ClientFundValuation
        {
            ClientId = client.Id, LegacyClientId = client.LegacyClientId, LegacyFundId = client.LegacyClientId!.Value * 10 + i,
            Administrator = IalMonthlyStatement.Administrator, CompanyDescription = IalMonthlyStatement.Provider,
            InvestmentUniqueNumber = a.AccountNumber, CompanyClientNumber = a.AccountNumber, FundName = "Moriah Global",
            AmountForeign = 100, AmountZar = 1800, ValuationDate = before
        }));
        await db.SaveChangesAsync();
        db.AddRange(accounts.Where(a => a.SurrenderDate is not null).Select(a => new ClientInvestmentTransaction
        {
            ClientInvestmentAccountId = a.Id, TransactionDate = approvedEnd,
            Description = a.AccountNumber == tag + "Closed" ? "Full Repurchase" : "Full Repurchase requested",
            WithdrawalAmountForeign = 101, BalanceForeign = 0, BalanceZar = 0, InvestmentFrequency = "Once Off", IsFinal = true
        }));
        await db.SaveChangesAsync();
        var import = scope.ServiceProvider.GetRequiredService<IalMonthlyBalanceService>();
        var history = scope.ServiceProvider.GetRequiredService<IalBalanceHistory>();
        var request = new IalImportRequest("synthetic-absence.csv", IalMonthlyBalanceTests.Csv(
            IalMonthlyBalanceTests.Row(tag + "Current", "120", date: "2026/10/31", share: "100")), [],
            new(17.50m, date, "Synthetic FX", "Test"), new(23m, date, "Synthetic FX", "Test"));
        long? batch = null;
        try
        {
            var initial = await import.PreviewAsync(request, actor);
            Assert.Equal(2, initial.Match.PolicyChanges.Count(policy => policy.Account.StartsWith(tag) && policy.AdministratorFollowUp));
            Assert.Equal(approvedEnd, Assert.Single(initial.Match.PolicyChanges, policy => policy.Account == tag + "Closed").Surrender?.Date);
            request = request with { AbsenceDecisions = [new(tag + "Absent", "Reflect the statement; confirm payout with IAL.")] };
            var preview = await import.PreviewAsync(request, actor);
            var absent = Assert.Single(preview.Match.PolicyChanges, policy => policy.Account == tag + "Absent");
            Assert.NotNull(absent.StatementZero);
            Assert.True(absent.AdministratorFollowUp);
            Assert.Null(absent.Surrender);
            Assert.Equal("Review", Assert.Single(preview.Match.PolicyChanges, policy => policy.Account == tag + "RequestOnly").Status);
            Assert.Contains(preview.LegacyBlockers, blocker => blocker.Contains("recorded absence"));
            await Assert.ThrowsAsync<ValidationException>(() => import.ApplyAsync(request, initial.Stamp, true, "Synthetic review", actor));
            batch = await import.ApplyAsync(request, preview.Stamp, true, "Synthetic review", actor);
            var all = await db.ClientFundValuations.AsNoTracking().Where(v => v.ClientId == client.Id).ToListAsync();
            var currentZero = Assert.Single(all, v => v.InvestmentUniqueNumber == tag + "Absent");
            Assert.Equal(0, currentZero.AmountZar);
            Assert.Equal(date, currentZero.ValuationDate);
            Assert.Contains("Not listed on IAL statement", currentZero.FundName);
            Assert.DoesNotContain(all, v => v.InvestmentUniqueNumber == tag + "Closed");
            Assert.Equal(before, Assert.Single(all, v => v.InvestmentUniqueNumber == tag + "RequestOnly").ValuationDate);
            Assert.Null(await db.ClientInvestmentAccounts.AsNoTracking().Where(a => a.Id == accounts[1].Id).Select(a => a.SurrenderDate).SingleAsync());
            var prior = await history.FindAsync(null, client.Id, tag + "Absent", actor);
            Assert.Equal(new[] { date, before }, prior.Months.Select(month => month.Date));
            Assert.Equal(0, Assert.Single(prior.Holdings).Zar);
            var opening = await history.FindAsync(prior.Months[^1].Id, client.Id, tag + "Absent", actor);
            Assert.Equal(1800m, Assert.Single(opening.Holdings).Zar);
            Assert.Null(await import.LegacyBundleAsync(batch.Value, actor));
            var export = scope.ServiceProvider.GetRequiredService<IalLegacyExportService>();
            var exportReview = (await export.ReviewAsync(batch.Value,
                [new("MG Price", date, 1m), new("EO Price", date, 1m), new("SO Price", date, 1m)],
                [tag + "Absent"], actor))!;
            Assert.Contains(exportReview.Blockers, issue => issue.Contains("Held policies"));
            Assert.False(exportReview.CanDownload);
            var receipt = await import.PreviewAsync(request, actor);
            Assert.Contains(receipt.SavedPolicies!, policy => policy.Account == tag + "Absent" && policy.AbsenceDecision is not null);
        }
        finally
        {
            if (batch is long id) await db.ModelEvents.Where(e => e.Id == id).ExecuteDeleteAsync();
            await db.ModelEvents.Where(e => e.Action == IalBalanceHistory.BaselineAction && e.Actor == actor.Identity!.Name).ExecuteDeleteAsync();
            await db.Clients.Where(c => c.Id == client.Id).ExecuteDeleteAsync();
        }
    }

    [Fact]
    public async Task ApplyUpdatesOnceExportsReviewedRowsAndProtectsThemFromLegacyRefresh()
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var feed = new TestExchangeRateFeed();
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var import = new IalMonthlyBalanceService(scope.ServiceProvider.GetRequiredService<IDbContextFactory<ApplicationDbContext>>(),
            new IalExchangeRates(feed, cache));
        var actor = await ClientOnboardingServiceTests.ActorAsync(scope, KcasRoles.Administrator);
        var adviser = await ClientOnboardingServiceTests.ActorAsync(scope, KcasRoles.Advisor);
        var tag = Guid.NewGuid().ToString("N")[..10];
        var client = new Client { DisplayName = "Synthetic IAL " + tag,
            LegacyClientId = 500000 + Random.Shared.Next(1000000), KanaanId = tag };
        db.Clients.Add(client);
        await db.SaveChangesAsync();
        var value = new ClientFundValuation
        {
            ClientId = client.Id, LegacyClientId = client.LegacyClientId, LegacyFundId = client.LegacyClientId!.Value,
            CompanyDescription = IalMonthlyStatement.Provider, Administrator = IalMonthlyStatement.Administrator,
            CompanyClientNumber = tag, InvestmentUniqueNumber = tag, FundName = "Moriah Global",
            ValuationDate = new(2026, 8, 31), AmountForeign = 100, AmountZar = 1800
        };
        const string sterlingFund = "Stable Offshore FoF (GBP)";
        var sterling = new ClientFundValuation
        {
            ClientId = client.Id, LegacyClientId = client.LegacyClientId, LegacyFundId = -client.LegacyClientId!.Value,
            CompanyDescription = IalMonthlyStatement.Provider, Administrator = IalMonthlyStatement.Administrator,
            CompanyClientNumber = tag, InvestmentUniqueNumber = tag, FundName = sterlingFund,
            ValuationDate = new(2026, 8, 31), AmountForeign = 10, AmountZar = 220
        };
        var replaced = new ClientFundValuation
        {
            ClientId = client.Id, LegacyClientId = client.LegacyClientId, LegacyFundId = sterling.LegacyFundId - 1,
            CompanyDescription = IalMonthlyStatement.Provider, Administrator = IalMonthlyStatement.Administrator,
            CompanyClientNumber = tag, InvestmentUniqueNumber = tag, FundName = "Equity Offshore",
            ValuationDate = new(2026, 8, 31), AmountForeign = 40, AmountZar = 720
        };
        var policyAccount = new ClientInvestmentAccount
        {
            ClientId = client.Id, AccountNumber = tag, Administrator = IalMonthlyStatement.Administrator
        };
        db.AddRange(value, sterling, replaced, policyAccount);
        await db.SaveChangesAsync();
        var date = new DateOnly(2026, 9, 30);
        var references = new[] { "MG Price", "EO Price", "SO Price" }
            .Select(name => new IalReference(name, date, 1.50m)).ToArray();
        var request = new IalImportRequest("synthetic.csv", IalMonthlyBalanceTests.Csv(
            IalMonthlyBalanceTests.Row(tag, "120.50", share: "88", preferred: "GBP"),
            IalMonthlyBalanceTests.Row(tag, "16", sterlingFund, share: "12", currency: "GBP", native: "12", preferred: "GBP", code: "GBP")), references);
        long? batch = null;
        try
        {
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => import.PreviewAsync(request, adviser));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => import.ReadStatementFxAsync(request.Statement, adviser));
            var suggested = await import.ReadStatementFxAsync(request.Statement, actor);
            Assert.Equal(date, suggested.StatementDate);
            Assert.Equal(date.AddDays(-1), suggested.Quote?.ObservedOn);
            Assert.Equal(17.5m, suggested.Quote?.Value);
            Assert.Null(suggested.Error);
            Assert.Equal(22.75m, suggested.Sterling?.Value);
            var stale = request with { References = [new("MG Price", date.AddDays(-1), 1.5m)] };
            Assert.NotEmpty((await import.PreviewAsync(stale, actor)).Blockers);
            var preview = await import.PreviewAsync(request, actor);
            Assert.Empty(preview.Blockers);
            Assert.Equal(17.5m, preview.Fx?.Value);
            Assert.Equal(date.AddDays(-1), preview.Fx?.ObservedOn);
            Assert.Equal(IalExchangeRates.OfficialSource, preview.Fx?.Source);
            Assert.Equal(suggested.Quote, preview.Fx);
            Assert.Equal(suggested.Sterling, preview.Sterling);
            Assert.Contains(preview.Match.RetiredHoldings, h => h.Id == replaced.Id);
            Assert.Contains(preview.LargeChanges, r => r.Map.Id == value.Id);
            Assert.Equal(100m, await db.ClientFundValuations.Where(v => v.Id == value.Id).Select(v => v.AmountForeign).SingleAsync());
            await Assert.ThrowsAsync<ValidationException>(() => import.ApplyAsync(request, "invalid", true, "Synthetic review", actor));
            await Assert.ThrowsAsync<ValidationException>(() => import.ApplyAsync(request, preview.Stamp, true, "Synthetic review", actor));
            var differentRate = request with { FxOverride = new(17m, date, "Test rate", "Changed rate") };
            await Assert.ThrowsAsync<ValidationException>(() => import.ApplyAsync(differentRate, preview.Stamp, true, "Synthetic review", actor, true));
            batch = await import.ApplyAsync(request, preview.Stamp, true, "Synthetic review", actor, true);
            var applied = await db.ClientFundValuations.AsNoTracking().SingleAsync(v => v.Id == value.Id);
            Assert.Equal(120.50m, applied.AmountForeign);
            Assert.Equal(2108.75m, applied.AmountZar);
            var appliedGbp = await db.ClientFundValuations.AsNoTracking().SingleAsync(v => v.Id == sterling.Id);
            Assert.Equal(12m, appliedGbp.AmountForeign);
            Assert.Equal(273m, appliedGbp.AmountZar);
            Assert.False(await db.ClientFundValuations.AnyAsync(v => v.Id == replaced.Id));
            Assert.Null(await db.ClientInvestmentAccounts.Where(a => a.Id == policyAccount.Id).Select(a => a.SurrenderDate).SingleAsync());
            var receiptJson = await db.ModelEvents.Where(e => e.Id == batch).Select(e => e.DetailJson).SingleAsync();
            var receipt = FundModelJson.Read<IalImportReceipt>(receiptJson);
            Assert.Equal(preview.Fx, receipt.Fx);
            Assert.Contains(receipt.References, r => r.Name == IalExchangeRates.Usd && r.Date == date.AddDays(-1) && r.Value == 17.5m);
            Assert.Equal(preview.Sterling, receipt.Sterling);
            Assert.Contains(receipt.References, r => r.Name == IalExchangeRates.Gbp && r.Date == date.AddDays(-1) && r.Value == 22.75m);
            Assert.Equal(2, feed.RequestCount);
            var history = scope.ServiceProvider.GetRequiredService<IalBalanceHistory>();
            var months = await history.FindAsync(null, client.Id, null, actor);
            Assert.Equal(new[] { date, date.AddMonths(-1).AddDays(1) }, months.Months.Select(m => m.Date));
            Assert.Equal(120.50m, months.Holdings.Single(h => h.Currency == "USD").Native);
            Assert.Equal(273m, months.Holdings.Single(h => h.Currency == "GBP").Zar);
            var opening = await history.FindAsync(months.Months[^1].Id, client.Id, tag, actor);
            Assert.Equal(100m, opening.Holdings.Single(h => h.Fund == "Moriah Global").Native);
            Assert.Equal(40m, opening.Holdings.Single(h => h.Fund == "Equity Offshore").Native);
            var oldDate = new DateOnly(2026, 7, 31);
            var old = new IalHistoricalFile("older.csv", Encoding.UTF8.GetBytes(
                $"{tag},{tag},{client.LegacyClientId},Synthetic,Moriah Global,80,31-Jul-26,,Product,Type,International Assurance,\n"),
                [new(IalExchangeRates.Usd, oldDate, 16.25m)]);
            var historic = await history.PreviewAsync([old], actor);
            Assert.True(historic.CanApply);
            Assert.Equal(1, await history.ArchiveAsync([old], historic.Stamp, "Synthetic archive", actor));
            historic = await history.PreviewAsync([old], actor);
            Assert.Equal("Already archived", Assert.Single(historic.Files).Action);
            Assert.Equal(0, await history.ArchiveAsync([old], historic.Stamp, "Synthetic retry", actor));
            var revised = old with { Rates = [new(IalExchangeRates.Usd, oldDate, 17m)] };
            Assert.False((await history.PreviewAsync([revised], actor)).CanApply);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => history.FindAsync(null, client.Id, tag, adviser));
            var all = await history.FindAsync(null, client.Id, tag, actor);
            var july = await history.FindAsync(all.Months.Single(m => m.Date == oldDate).Id, client.Id, tag, actor);
            Assert.Equal(1300m, Assert.Single(july.Holdings).Zar);
            Assert.Equal(120.50m, await db.ClientFundValuations.Where(v => v.Id == value.Id).Select(v => v.AmountForeign).SingleAsync());
            Assert.Equal(batch, (await import.PreviewAsync(request, actor)).SavedBatchId);
            Assert.Equal(batch.Value, await import.ApplyAsync(request, preview.Stamp, true, "Synthetic retry", actor));
            Assert.Equal(2, await db.ClientFundValuations.CountAsync(v => v.ClientId == client.Id));
            if (preview.Match.Missing.Length == 0)
            {
                var bundle = await import.LegacyBundleAsync(batch.Value, actor);
                using var archive = new ZipArchive(new MemoryStream(bundle!.Value.Bytes));
                using var reader = new StreamReader(archive.GetEntry("moriah global.csv")!.Open());
                var csv = await reader.ReadToEndAsync();
                Assert.Contains("\"120.50\",\"30-Sep-26\"", csv);
                Assert.Contains("\"12.00\",\"30-Sep-26\"", csv);
                using var sterlingRate = new StreamReader(archive.GetEntry("miscSterling Exchange Rate.csv")!.Open());
                var rate = IalMonthlyStatement.ReadReference("miscSterling Exchange Rate.csv", Encoding.UTF8.GetBytes((await sterlingRate.ReadLineAsync())!));
                Assert.Equal(new IalReference(IalExchangeRates.Gbp, date.AddDays(-1), 22.75m), rate);
            }
            Assert.True(await IalMonthlyBalanceService.HasAppliedAsync(db));
            Assert.True(IalMonthlyBalanceService.Owns(applied.CompanyDescription, applied.Administrator));
        }
        finally
        {
            if (batch is long id) await db.ModelEvents.Where(e => e.Id == id).ExecuteDeleteAsync();
            await db.ModelEvents.Where(e => (e.Action == IalBalanceHistory.BaselineAction || e.Action == IalBalanceHistory.ArchiveAction)
                && e.Actor == actor.Identity!.Name).ExecuteDeleteAsync();
            await db.ClientFundValuations.Where(v => v.Id == value.Id || v.Id == sterling.Id || v.Id == replaced.Id).ExecuteDeleteAsync();
            await db.Clients.Where(c => c.Id == client.Id).ExecuteDeleteAsync();
        }
    }

    private sealed class TestExchangeRateFeed : IHttpClientFactory
    {
        public int RequestCount { get; private set; }
        public HttpClient CreateClient(string name) => new(new Handler(this));

        private sealed class Handler(TestExchangeRateFeed feed) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                feed.RequestCount++;
                Assert.Equal("fred.stlouisfed.org", request.RequestUri!.Host);
                var usd = request.RequestUri.Query.StartsWith("?id=DEXSFUS&", StringComparison.Ordinal);
                Assert.Equal($"?id={(usd ? "DEXSFUS" : "DEXUSUK")}&cosd=2026-09-26&coed=2026-09-30", request.RequestUri.Query);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(usd ? "observation_date,DEXSFUS\n2026-09-29,17.5000\n2026-09-30,.\n"
                        : "observation_date,DEXUSUK\n2026-09-29,1.3000\n2026-09-30,1.3100\n")
                });
            }
        }
    }
}
