using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.IO.Compression;
using System.Xml.Linq;
using KCAS.Admin.Data;
using KCAS.Admin.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace KCAS.Admin.Tests;

[Collection(KcasTestCollection.Name)]
public class AimsMonthlyBalanceTests(KcasWebApplicationFactory factory)
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OriginalLayoutsGroupWrapsAndKeepInvestorChoiceSeparate(bool portfolioColumn)
    {
        var input = Workbook("source.xlsx", portfolioColumn,
            new("001", "IA101", "FE1", "Provider equity", 600.23m, "Kanaan Equity SA Wrap"),
            new("001", "IA101", "FE2", "Provider bonds", 399.77m, "Kanaan Equity SA Wrap"),
            new("001", "IA101", "FA1", "Income option", 125m, "INVESTOR CHOICE"),
            new("001", "IA101", "FX1", "Negligible option", 99m, "INVESTOR CHOICE"),
            new("001", "IA101", "FT1", "AIMS Tax Provision", 900m, "Tax Application"),
            new("009", "IA109", "FE1", "Provider equity", 422m, "Kanaan Equity SA Wrap"));
        var read = AimsMarketValueStatement.Read(input, new HashSet<string> { "009" });
        Assert.Equal(6, read.Source.RowCount);
        Assert.Equal(1, read.ExcludedRows);
        var policy = Assert.Single(read.Policies, p => p.Policy == "IA101");
        Assert.Null(policy.Issue);
        Assert.Equal(2, policy.BelowThreshold);
        Assert.Equal(999m, policy.Excluded);
        Assert.Equal(1_000m, Assert.Single(policy.Holdings, h => h.Fund == "Equity SA").Amount);
        Assert.Equal(125m, Assert.Single(policy.Holdings, h => h.Fund == "Income option").Amount);
        Assert.True(Assert.Single(read.Policies, p => p.Policy == "IA109").OutOfScope);
    }

    [Fact]
    public void UnexpectedCurrencyCannotSilentlyBecomeRand()
    {
        var input = Workbook("source.xlsx", true,
            new Input("001", "IA101", "FE1", "Provider equity", 500m, "Kanaan Equity SA Wrap", "USD"));
        Assert.Throws<ValidationException>(() => AimsMarketValueStatement.Read(input, new HashSet<string>()));
    }

    [Fact]
    public async Task HoldsAbsentPolicyAndCanExportExplicitZeroThenRestoreSameDateValuation()
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var service = scope.ServiceProvider.GetRequiredService<AimsMonthlyBalanceService>();
        var admin = await ClientOnboardingServiceTests.ActorAsync(scope, KcasRoles.Administrator);
        var adviser = await ClientOnboardingServiceTests.ActorAsync(scope, KcasRoles.Advisor);
        var tag = Guid.NewGuid().ToString("N")[..10].ToUpperInvariant();
        var current = "IA" + tag + "A";
        var absent = "IA" + tag + "B";
        var exportDate = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(-1));
        var priorDate = exportDate.AddMonths(-1);
        var client = new Client { DisplayName = $"AIMS fixture {tag}", LegacyClientId = Random.Shared.Next(3_000_000, 5_000_000) };
        db.Clients.Add(client);
        await db.SaveChangesAsync();
        var start = await db.ModelEvents.MaxAsync(e => (long?)e.Id) ?? 0;
        var original = new[] { Prior(current, "Equity SA", 500m, 0), Prior(absent, "Stable SA", 700m, 1) };
        db.ClientFundValuations.AddRange(original);
        var openAccount = new ClientInvestmentAccount
        {
            ClientId = client.Id, AccountNumber = absent, Administrator = AimsMonthlyBalanceService.Administrator, IsFinal = true
        };
        db.ClientInvestmentAccounts.Add(openAccount);
        await db.SaveChangesAsync();
        try
        {
            var bulk = Workbook(tag + "-bulk.xlsx", true, new Input("00123", current, "FE1", "Component", 610.22m, "Kanaan Equity SA Wrap"));
            var first = new AimsBalanceRequest(exportDate, bulk, [], []);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.PreviewAsync(first, adviser));
            var preview = await service.PreviewAsync(first, admin);
            Assert.Empty(preview.Blockers);
            Assert.True(Assert.Single(preview.Policies, p => p.Policy == absent).Held);
            await Assert.ThrowsAsync<ValidationException>(() => service.ApplyAsync(first, preview.Stamp, "Confirm date", false, admin));
            var partial = await service.ApplyAsync(first, preview.Stamp, "Apply known balances", true, admin);
            Assert.Null(await service.DownloadAsync(partial, admin));
            var held = await db.ClientFundValuations.AsNoTracking().SingleAsync(v => v.Id == original[1].Id);
            Assert.Equal(priorDate, held.ValuationDate);
            Assert.Equal(700m, held.AmountZar);
            Assert.Equal(partial, (await service.PreviewAsync(first, admin)).SavedBatchId);
            Assert.True(await AimsMonthlyBalanceService.HasAppliedAsync(db));
            Assert.False(AimsMonthlyBalanceService.Owns("Glacier", "Glacier, Sanlam"));

            var duplicate = new AimsBalanceRequest(exportDate, bulk, [bulk], []);
            Assert.Contains((await service.PreviewAsync(duplicate, admin)).Blockers, b => b.Contains("more than once"));
            var unreferenced = first with { Absences = [new(absent, "")] };
            Assert.Contains((await service.PreviewAsync(unreferenced, admin)).Blockers, b => b.Contains("follow-up reference"));
            var present = first with { Absences = [new(current, "Administrator asked")] };
            Assert.Contains((await service.PreviewAsync(present, admin)).Blockers, b => b.Contains("missing from every report"));
            var absence = first with { Absences = [new(absent, "Administrator asked for written confirmation.")] };
            preview = await service.PreviewAsync(absence, admin);
            Assert.Empty(preview.Blockers);
            Assert.False(preview.HasHeld);
            Assert.Equal(AimsMonthlyBalanceService.RecordedAbsent, Assert.Single(preview.Policies, p => p.Policy == absent).Status);
            var zeroBatch = await service.ApplyAsync(absence, preview.Stamp, "Record statement absence", false, admin);
            var zero = await db.ClientFundValuations.AsNoTracking().SingleAsync(v => v.ClientId == client.Id && v.InvestmentUniqueNumber == absent);
            Assert.Equal(0, zero.AmountZar);
            Assert.Equal(exportDate, zero.ValuationDate);
            Assert.Null(await db.ClientInvestmentAccounts.Where(a => a.Id == openAccount.Id).Select(a => a.SurrenderDate).SingleAsync());
            Assert.Equal(zeroBatch, (await service.PreviewAsync(first, admin)).SavedBatchId);
            var absenceCsv = await service.DownloadAsync(zeroBatch, admin);
            Assert.NotNull(absenceCsv);
            using (var zeroParser = IalMonthlyStatement.Parser(absenceCsv))
            {
                var zeroLines = new List<string[]>();
                while (!zeroParser.EndOfData) zeroLines.Add(zeroParser.ReadFields()!);
                var zeroLine = Assert.Single(zeroLines, row => row[1] == absent);
                Assert.Equal("0.00", zeroLine[5]);
                Assert.Equal("Not listed on AIMS statement", zeroLine[4]);
            }
            var complete = first with { Supplements = [Workbook(tag + "-supplement.xlsx", false,
                new Input("00123", absent, "FS1", "Fund", 766.55m, "Kanaan Stable SA Wrap"))] };
            preview = await service.PreviewAsync(complete, admin);
            Assert.Empty(preview.Blockers);
            Assert.False(preview.HasHeld);
            await Assert.ThrowsAsync<ValidationException>(() => service.ApplyAsync(complete, "stale", "Reviewed supplemental report", false, admin));
            var finished = await service.ApplyAsync(complete, preview.Stamp, "Reviewed supplemental report", false, admin);
            Assert.Equal(finished, (await service.PreviewAsync(complete, admin)).SavedBatchId);
            Assert.Null(await service.DownloadAsync(partial, admin));
            Assert.Null(await service.DownloadAsync(zeroBatch, admin));
            var csv = await service.DownloadAsync(finished, admin);
            Assert.NotNull(csv);
            using var parser = IalMonthlyStatement.Parser(csv);
            var lines = new List<string[]>();
            while (!parser.EndOfData) lines.Add(parser.ReadFields()!);
            Assert.Equal(2, lines.Count);
            Assert.All(lines, row => { Assert.Equal(14, row.Length); Assert.Equal("00123", row[0]); Assert.Equal("AIMS, ABSA", row[10]); });
            Assert.Equal("766.55", Assert.Single(lines, row => row[1] == absent)[5]);
            var history = await service.HistoryAsync(null, client.Id, admin);
            var opening = Assert.Single(history.Batches, b => b.Date == priorDate);
            var restored = await service.HistoryAsync(opening.Id, client.Id, admin);
            Assert.Equal(500m, Assert.Single(restored.Rows, r => r.Policy == current).Amount);
        }
        finally
        {
            await db.ModelEvents.Where(e => e.Id > start &&
                (e.Action == AimsMonthlyBalanceService.Category || e.Action == AimsMonthlyBalanceService.Opening) &&
                e.DetailJson.Contains(tag)).ExecuteDeleteAsync();
            await db.ClientFundValuations.Where(v => v.ClientId == client.Id).ExecuteDeleteAsync();
            await db.ClientInvestmentAccounts.Where(a => a.Id == openAccount.Id).ExecuteDeleteAsync();
            await db.Clients.Where(c => c.Id == client.Id).ExecuteDeleteAsync();
        }

        ClientFundValuation Prior(string policy, string fund, decimal value, int index) => new()
        {
            ClientId = client.Id, LegacyClientId = client.LegacyClientId, LegacyFundId = client.LegacyClientId!.Value * 10 + index,
            CompanyDescription = AimsMonthlyBalanceService.Provider, Administrator = AimsMonthlyBalanceService.Administrator,
            CompanyClientNumber = "123", InvestmentUniqueNumber = policy, FundName = fund, AmountForeign = 0, AmountZar = value,
            ProductName = "Test investment", ProductType = "Annuity", ValuationDate = priorDate
        };
    }

    [Fact]
    public async Task SameDateFamilyFollowUpKeepsTheEvidencedOwnerAndDoesNotRewriteAppliedRows()
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var service = scope.ServiceProvider.GetRequiredService<AimsMonthlyBalanceService>();
        var admin = await ClientOnboardingServiceTests.ActorAsync(scope, KcasRoles.Administrator);
        var day = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(-1));
        var tag = Guid.NewGuid().ToString("N")[..10].ToUpperInvariant();
        var owner = new Client { DisplayName = "AIMS owner " + tag, FullName = "Different Name", SurnameOrEntityName = "Holder",
            KanaanId = tag, LegacyClientId = Random.Shared.Next(3_000_000, 4_000_000) };
        var relative = new Client { DisplayName = "AIMS related " + tag, FullName = "Related Person", SurnameOrEntityName = "Holder",
            KanaanId = tag, LegacyClientId = Random.Shared.Next(4_000_000, 5_000_000) };
        db.Clients.AddRange(owner, relative);
        await db.SaveChangesAsync();
        var since = await db.ModelEvents.MaxAsync(e => (long?)e.Id) ?? 0;
        var shared = "IA" + tag + "A";
        var ordinary = "IA" + tag + "B";
        var sharedOwner = Account(owner.Id);
        var sharedRelative = Account(relative.Id);
        db.ClientInvestmentAccounts.AddRange(sharedOwner, sharedRelative);
        var priorOwner = Holding(shared, 500m, 0);
        var priorOrdinary = Holding(ordinary, 400m, 1);
        db.ClientFundValuations.AddRange(priorOwner, priorOrdinary);
        await db.SaveChangesAsync();
        var main = new Input("01234", shared, "1", "Fund", 600m, "Kanaan Equity SA Wrap",
            Given: "Exact Person", Surname: "Holder");
        var original = new AimsBalanceRequest(day, Source(main), [], []);

        try
        {
            var partialPreview = await service.PreviewAsync(original, admin);
            Assert.True(Assert.Single(partialPreview.Policies, p => p.Policy == shared).Held);
            var partial = await service.ApplyAsync(original, partialPreview.Stamp, "Apply ordinary policy only", true, admin);
            var alreadyApplied = await db.ClientFundValuations.AsNoTracking().SingleAsync(v => v.Id == priorOrdinary.Id);

            owner.FullName = "Exact Person (EP)";
            relative.KanaanId = "DifferentFamily";
            await db.SaveChangesAsync();
            Assert.True(Assert.Single((await service.PreviewAsync(original, admin)).Policies, p => p.Policy == shared).Held);
            relative.KanaanId = tag;
            relative.FullName = "Exact Person";
            await db.SaveChangesAsync();
            Assert.True(Assert.Single((await service.PreviewAsync(original, admin)).Policies, p => p.Policy == shared).Held);
            relative.FullName = "Related Person";
            await db.SaveChangesAsync();
            var wrongInvestor = original with { Bulk = Source(main with { Client = "01235" }) };
            Assert.True(Assert.Single((await service.PreviewAsync(wrongInvestor, admin)).Policies, p => p.Policy == shared).Held);

            var review = await service.PreviewAsync(original, admin);
            Assert.Null(review.SavedBatchId);
            Assert.Empty(review.Blockers);
            var reconciled = Assert.Single(review.Policies, p => p.Policy == shared);
            Assert.True(reconciled.RetainedFamilyOwner);
            Assert.False(reconciled.Held);
            Assert.Equal("Exact Person (EP) Holder", reconciled.FullClientName);
            Assert.Equal("EP Holder", reconciled.ShortClientName);
            Assert.Equal(owner.Id, reconciled.MatchedClientId);
            var finished = await service.ApplyAsync(original, review.Stamp, "Retain verified Glacier owner", false, admin);
            Assert.NotEqual(partial, finished);
            var updated = await db.ClientFundValuations.AsNoTracking().SingleAsync(v => v.InvestmentUniqueNumber == shared);
            Assert.Equal(day, updated.ValuationDate);
            Assert.Equal(owner.Id, updated.ClientId);
            Assert.Equal(600m, updated.AmountZar);
            var untouched = await db.ClientFundValuations.AsNoTracking().SingleAsync(v => v.Id == priorOrdinary.Id);
            Assert.Equal(alreadyApplied.ImportedAtUtc, untouched.ImportedAtUtc);
            Assert.Equal(alreadyApplied.PayloadJson, untouched.PayloadJson);
            Assert.Equal(2, await db.ClientInvestmentAccounts.CountAsync(a => a.AccountNumber == shared));
            Assert.NotNull(await service.DownloadAsync(finished, admin));
            Assert.Equal(finished, (await service.PreviewAsync(original, admin)).SavedBatchId);
        }
        finally
        {
            await db.ModelEvents.Where(e => e.Id > since &&
                (e.Action == AimsMonthlyBalanceService.Category || e.Action == AimsMonthlyBalanceService.Opening) &&
                e.DetailJson.Contains(tag)).ExecuteDeleteAsync();
            await db.ClientFundValuations.Where(v => v.ClientId == owner.Id).ExecuteDeleteAsync();
            await db.ClientInvestmentAccounts.Where(a => a.AccountNumber == shared).ExecuteDeleteAsync();
            await db.Clients.Where(c => c.Id == owner.Id || c.Id == relative.Id).ExecuteDeleteAsync();
        }

        AimsStatementUpload Source(Input entry) => Workbook(tag + ".xlsx", true, entry,
            new Input("01234", ordinary, "1", "Fund", 410m, "Kanaan Equity SA Wrap"));
        ClientInvestmentAccount Account(int clientId) => new() { ClientId = clientId, AccountNumber = shared,
            Administrator = AimsMonthlyBalanceService.Administrator, IsFinal = true };
        ClientFundValuation Holding(string policy, decimal amount, int offset) => new()
        {
            ClientId = owner.Id, LegacyClientId = owner.LegacyClientId, LegacyFundId = owner.LegacyClientId!.Value * 10 + offset,
            KanaanId = tag, CompanyDescription = AimsMonthlyBalanceService.Provider, Administrator = AimsMonthlyBalanceService.Administrator,
            CompanyClientNumber = "1234", InvestmentUniqueNumber = policy, FundName = "Equity SA", AmountZar = amount,
            ValuationDate = day.AddMonths(-1)
        };
    }

    private sealed record Input(string Client, string Policy, string Component, string Fund, decimal Amount, string Wrap,
        string Currency = "ZAR", string Given = "Synthetic", string Surname = "Client");

    private static AimsStatementUpload Workbook(string name, bool portfolio, params Input[] inputs)
    {
        XNamespace m = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        XNamespace o = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            Add("xl/workbook.xml", new(m + "workbook", new XElement(m + "sheets",
                new XElement(m + "sheet", new XAttribute("name", "ClientMarketValuesPerFund"), new XAttribute(o + "id", "table")))));
            Add("xl/_rels/workbook.xml.rels", new("Relationships", new XElement("Relationship",
                new XAttribute("Id", "table"), new XAttribute("Target", "worksheets/sheet1.xml"))));
            var headers = new[] { "cl number", "Client Name", "Client Surname", "productname", "policy number", "component code", "name", "Market Value", "Currency Type", "Wrap Name" }.ToList();
            if (portfolio) headers.Insert(4, "Portfolio Number");
            var sheet = new XElement(m + "sheetData", Row(2, headers));
            var i = 3;
            foreach (var entry in inputs)
            {
                var columns = new[] { entry.Client, entry.Given, entry.Surname, "Test investment", entry.Policy, entry.Component, entry.Fund,
                    entry.Amount.ToString(CultureInfo.InvariantCulture), entry.Currency, entry.Wrap }.ToList();
                if (portfolio) columns.Insert(4, "123456");
                sheet.Add(Row(i++, columns));
            }
            Add("xl/worksheets/sheet1.xml", new(m + "worksheet", sheet));

            void Add(string path, XElement xml) { using var stream = zip.CreateEntry(path).Open(); xml.Save(stream); }
            XElement Row(int number, IEnumerable<string> values) => new(m + "row", new XAttribute("r", number),
                values.Select((v, index) => new XElement(m + "c", new XAttribute("r", $"{(char)('B' + index)}{number}"),
                    new XAttribute("t", "inlineStr"), new XElement(m + "is", new XElement(m + "t", v)))));
        }
        return new(name, buffer.ToArray());
    }
}
