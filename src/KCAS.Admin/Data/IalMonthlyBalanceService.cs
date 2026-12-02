using System.ComponentModel.DataAnnotations;
using System.Data;
using System.Security.Claims;
using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;

namespace KCAS.Admin.Data;

public sealed record IalStatementFx(DateOnly StatementDate, IalFxQuote? Quote, string? Error, IalFxQuote? Sterling, string? SterlingError);
public sealed record IalImportRequest(string FileName, byte[] Statement, IalReference[] References,
    IalFxOverride? FxOverride = null, IalFxOverride? SterlingOverride = null, IalAbsentPolicyDecision[]? AbsenceDecisions = null);
public sealed record IalImportPreview(string Stamp, DateOnly Date, string FileHash, IalBalanceMatch Match, decimal? UsdRate,
    string[] Blockers, string[] LegacyBlockers, long? SavedBatchId, IalBalanceRow[] LargeChanges, IalFxQuote? Fx, IalFxQuote? Sterling,
    IalPolicyChange[]? SavedPolicies = null)
{
    public decimal? RateFor(string currency) => (currency == "GBP" ? Sterling : Fx)?.Value;
    public bool UsesEarlierFx => new[] { Fx, Sterling }.Any(q => q is not null && q.ObservedOn < Date);
}
public sealed record IalImportReceipt(string FileName, string FileHash, DateOnly Date, string Reason, IalReference[] References,
    IalBalanceRow[] Rows, IalPosition[] Exclusions, IalBalanceMap[] Retained, string[] Deferred, bool LegacyReady,
    IalFxQuote? Fx = null, IalFxQuote? Sterling = null, IalBalanceMap[]? Retired = null, IalPolicyChange[]? Policies = null);

public sealed class IalMonthlyBalanceService(IDbContextFactory<ApplicationDbContext> factory, IalExchangeRates exchangeRates)
{
    internal const string Category = "IalMonthlyBalanceBatch";

    public async Task<IalStatementFx> ReadStatementFxAsync(byte[] source, ClaimsPrincipal user)
    {
        await using (var db = await factory.CreateDbContextAsync())
            await FundModelTransferService.AuthorizeAsync(db, user);
        var date = IalMonthlyStatement.Read(source).Date;
        var usd = await PublishedFxAsync(date, false);
        var gbp = await PublishedFxAsync(date, true);
        return new(date, usd.Quote, usd.Error, gbp.Quote, gbp.Error);
    }

    public async Task<IalImportPreview> PreviewAsync(IalImportRequest request, ClaimsPrincipal user)
    {
        await using var db = await factory.CreateDbContextAsync();
        await FundModelTransferService.AuthorizeAsync(db, user);
        var statement = IalMonthlyStatement.Read(request.Statement);
        var usd = await ResolveFxAsync(statement.Date, request, false);
        var gbp = await ResolveFxAsync(statement.Date, request, true);
        return await InspectAsync(db, request, statement, usd, gbp);
    }

    public async Task<long> ApplyAsync(IalImportRequest request, string stamp, bool keepMissing, string reason, ClaimsPrincipal user,
        bool confirmEarlierRate = false)
    {
        reason = ComplianceWorkflowAccess.Required(reason, "Review reason", 2000);
        await using var db = await factory.CreateDbContextAsync();
        await FundModelTransferService.AuthorizeAsync(db, user);
        var statement = IalMonthlyStatement.Read(request.Statement);
        var usd = await ResolveFxAsync(statement.Date, request, false);
        var gbp = await ResolveFxAsync(statement.Date, request, true);
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
        var actor = await FundModelTransferService.AuthorizeAsync(db, user);
        var preview = await InspectAsync(db, request, statement, usd, gbp);
        if (preview.SavedBatchId is long existing) return existing;
        if (stamp != preview.Stamp) throw new ValidationException("The statement, decisions or balances changed. Preview again.");
        if (preview.Blockers.Length != 0) throw new ValidationException("Resolve the preview blockers before applying.");
        if (preview.Match.HasHeldPolicies && !keepMissing)
            throw new ValidationException("Confirm that policies still in review will not be updated.");
        if (preview.UsesEarlierFx && !confirmEarlierRate)
            throw new ValidationException("Confirm the earlier FX observation dates before applying.");

        var clients = await db.Clients.Where(c => c.LegacyClientId != null).Select(c => new { c.Id, c.LegacyClientId, c.KanaanId }).ToListAsync();
        var current = (await Current(db, tracking: true)).ToDictionary(x => x.Id);
        if (!await HasAppliedAsync(db))
            IalBalanceHistory.PreserveOpening(db, actor, current.Values);
        db.ClientFundValuations.RemoveRange(preview.Match.RetiredHoldings.Select(m => current[m.Id]));
        var nextId = Math.Min(0, (await db.ClientFundValuations.MinAsync(x => (int?)x.LegacyFundId)) ?? 0);
        var now = DateTime.UtcNow;
        foreach (var item in preview.Match.Matches)
        {
            var m = item.Map;
            var p = item.Position;
            if (!current.TryGetValue(m.Id, out var valuation))
            {
                var client = clients.Single(c => c.LegacyClientId == m.LegacyClientId);
                valuation = new ClientFundValuation
                {
                    LegacyFundId = checked(--nextId), ClientId = client.Id, LegacyClientId = m.LegacyClientId,
                    KanaanId = client.KanaanId, FundName = m.Fund, CompanyClientNumber = m.CompanyCode,
                    InvestmentUniqueNumber = m.Account, Administrator = IalMonthlyStatement.Administrator,
                    CompanyDescription = IalMonthlyStatement.Provider, ProductName = m.Product, ProductType = m.ProductType,
                    OpenedBy = actor
                };
                db.ClientFundValuations.Add(valuation);
            }
            valuation.ValuationDate = preview.Date;
            var rate = preview.RateFor(item.Currency)
                ?? throw new ValidationException($"No {item.Currency}/ZAR rate is available for this holding.");
            valuation.AmountForeign = item.Native;
            valuation.AmountZar = IalMonthlyStatement.Money(item.Native * rate);
            valuation.UpdatedBy = actor;
            valuation.ImportedAtUtc = now;
            valuation.PayloadJson = FundModelJson.Write(new HoldingSource(p.InstrumentAccount, p.Code, preview.FileHash, p.Row,
                rate, m.PreviousUsd, m.PreviousDate, item.Currency));
        }
        foreach (var policy in preview.Match.PolicyChanges.Where(policy => policy.StatementZero is not null))
        {
            var zero = policy.StatementZero!;
            var client = clients.Single(c => c.LegacyClientId == zero.LegacyClientId);
            var previous = preview.Match.RetiredHoldings.First(m => m.Account.Equals(policy.Account, StringComparison.OrdinalIgnoreCase));
            db.ClientFundValuations.Add(new ClientFundValuation
            {
                LegacyFundId = checked(--nextId), ClientId = client.Id, LegacyClientId = zero.LegacyClientId, KanaanId = client.KanaanId,
                InvestmentUniqueNumber = policy.Account, CompanyClientNumber = previous.CompanyCode,
                Administrator = IalMonthlyStatement.Administrator, CompanyDescription = IalMonthlyStatement.Provider,
                ProductName = previous.Product, ProductType = previous.ProductType, FundName = zero.Fund,
                FundDescription = policy.Detail, ValuationDate = preview.Date, AmountForeign = 0, AmountZar = 0,
                OpenedBy = actor, UpdatedBy = actor, ImportedAtUtc = now,
                PayloadJson = FundModelJson.Write(new { statementHash = preview.FileHash, policy.AbsenceDecision })
            });
        }
        var references = request.References.Where(r => r.Name is not (IalExchangeRates.Usd or IalExchangeRates.Gbp)).ToList();
        if (preview.Fx is { } usdQuote) references.Add(new(IalExchangeRates.Usd, usdQuote.ObservedOn, usdQuote.Value));
        if (preview.Sterling is { } gbpQuote) references.Add(new(IalExchangeRates.Gbp, gbpQuote.ObservedOn, gbpQuote.Value));
        var receipt = new IalImportReceipt(request.FileName, preview.FileHash, preview.Date, reason, references.ToArray(), preview.Match.Matches,
            [], preview.Match.Missing, preview.Match.PolicyChanges.Where(p => p.Status == "Review").Select(p => p.Detail).ToArray(),
            preview.LegacyBlockers.Length == 0, preview.Fx, preview.Sterling, preview.Match.RetiredHoldings, preview.Match.PolicyChanges);
        var record = new ModelEvent
        {
            Action = Category, Actor = actor, AtUtc = now, DetailJson = FundModelJson.Write(receipt)
        };
        db.ModelEvents.Add(record);
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        return record.Id;
    }

    public async Task<(byte[] Bytes, DateOnly Date)?> LegacyBundleAsync(long id, ClaimsPrincipal user)
    {
        await using var db = await factory.CreateDbContextAsync();
        await FundModelTransferService.AuthorizeAsync(db, user);
        var json = await db.ModelEvents.AsNoTracking().Where(e => e.Id == id && e.Action == Category)
            .Select(e => e.DetailJson).SingleOrDefaultAsync();
        if (json is null) return null;
        var receipt = FundModelJson.Read<IalImportReceipt>(json);
        if (!receipt.LegacyReady) return null;
        return (IalMonthlyStatement.LegacyBundle(receipt.Date, receipt.Rows, receipt.References), receipt.Date);
    }

    internal static Task<bool> HasAppliedAsync(ApplicationDbContext db, CancellationToken ct = default) =>
        db.ModelEvents.AnyAsync(e => e.Action == Category, ct);

    internal static bool Owns(string? provider, string? administrator) =>
        string.Equals(provider?.Trim(), IalMonthlyStatement.Provider, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(administrator?.Trim(), IalMonthlyStatement.Administrator, StringComparison.OrdinalIgnoreCase);

    private static Task<List<ClientFundValuation>> Current(ApplicationDbContext db, bool tracking = false)
    {
        var rows = db.ClientFundValuations.Where(x => x.CompanyDescription == IalMonthlyStatement.Provider &&
            x.Administrator == IalMonthlyStatement.Administrator);
        return (tracking ? rows : rows.AsNoTracking()).OrderBy(x => x.Id).ToListAsync();
    }

    private async Task<FxResolution> ResolveFxAsync(DateOnly date, IalImportRequest request, bool sterling)
    {
        var name = sterling ? IalExchangeRates.Gbp : IalExchangeRates.Usd;
        var pair = sterling ? "GBP/ZAR" : "USD/ZAR";
        var uploads = request.References.Where(r => r.Name == name).ToArray();
        try
        {
            if (uploads.Length > 1) throw new ValidationException($"Upload at most one {pair} override file.");
            if ((sterling ? request.SterlingOverride : request.FxOverride) is { } manual)
                return new(IalExchangeRates.Manual(date, manual, uploads.SingleOrDefault(), sterling), null);
            if (uploads.Length > 0) throw new ValidationException($"Enable the {pair} override and record its source and reason, or remove the uploaded rate file.");
            return await PublishedFxAsync(date, sterling);
        }
        catch (ValidationException ex)
        {
            return new(null, ex.Message);
        }
    }

    private async Task<FxResolution> PublishedFxAsync(DateOnly date, bool sterling)
    {
        try { return new(await exchangeRates.FindAsync(date, sterling), null); }
        catch (ValidationException ex) { return new(null, ex.Message); }
    }

    private static async Task<IalImportPreview> InspectAsync(ApplicationDbContext db, IalImportRequest request, IalStatement statement,
        FxResolution usd, FxResolution gbp)
    {
        _ = ComplianceWorkflowAccess.Required(request.FileName, "File name", 255);
        var hash = Convert.ToHexString(SHA256.HashData(request.Statement));
        var payloads = await db.ModelEvents.AsNoTracking().Where(e => e.Action == Category)
            .OrderByDescending(e => e.Id).Select(e => new { e.Id, e.DetailJson }).ToListAsync();
        var last = payloads.FirstOrDefault();
        var prior = payloads.FirstOrDefault(e => FundModelJson.Read<IalImportReceipt>(e.DetailJson).FileHash == hash);
        var current = await Current(db);
        var clientIds = current.Select(x => x.ClientId).ToHashSet();
        var clients = (await db.Clients.AsNoTracking().Where(c => c.LegacyClientId != null)
            .Select(c => new { c.Id, c.LegacyClientId, c.DisplayName }).ToListAsync());
        var clientById = clients.Where(c => clientIds.Contains(c.Id)).ToDictionary(c => c.Id);
        var maps = current.Select(v =>
        {
            var saved = v.PayloadJson.StartsWith("{\"instrumentAccount\":", StringComparison.Ordinal)
                ? FundModelJson.Read<HoldingSource>(v.PayloadJson) : null;
            return new IalBalanceMap(v.Id, v.CompanyClientNumber ?? v.InvestmentUniqueNumber ?? "", v.InvestmentUniqueNumber ?? "",
                clientById.GetValueOrDefault(v.ClientId)?.LegacyClientId ?? 0, clientById.GetValueOrDefault(v.ClientId)?.DisplayName ?? "",
                v.FundName, v.AmountForeign, v.ValuationDate, v.FundDescription ?? "", v.ProductName ?? "", v.ProductType ?? "",
                IalMonthlyStatement.Administrator, saved?.InstrumentAccount, saved?.InstrumentCode);
        }).ToList();
        var blockers = new List<string>();
        var uniqueClients = clients.GroupBy(c => c.LegacyClientId!.Value).Where(g => g.Count() == 1).ToDictionary(g => g.Key, g => g.Single());
        var byId = clients.ToDictionary(c => c.Id);
        var accounts = await db.ClientInvestmentAccounts.AsNoTracking().Where(a =>
                (a.Administrator == IalMonthlyStatement.Administrator || a.Administrator == "International Assurance Limited PCC") &&
                a.AccountNumber != null && (a.InvestmentDate == null || a.InvestmentDate <= statement.Date))
            .OrderBy(a => a.Id).Select(a => new { a.Id, a.ClientId, a.AccountNumber, a.Administrator, a.SurrenderDate,
                a.IsFinal, a.ProductName, a.ProductType }).ToListAsync();
        var reportedAccounts = statement.Positions.Select(p => p.Account).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var priorAccounts = maps.Select(m => m.Account).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var closureCandidates = accounts.Where(a => a.IsFinal && a.SurrenderDate <= statement.Date &&
            priorAccounts.Contains(a.AccountNumber!.Trim()) && !reportedAccounts.Contains(a.AccountNumber.Trim())).ToArray();
        var surrenderProof = new Dictionary<int, IalSurrenderEvidence>();
        if (closureCandidates.Length > 0)
        {
            var candidateIds = closureCandidates.Select(a => a.Id).ToArray();
            var from = closureCandidates.Min(a => a.SurrenderDate!.Value);
            var transactions = (await db.ClientInvestmentTransactions.AsNoTracking()
                .Where(t => candidateIds.Contains(t.ClientInvestmentAccountId) && !t.IsDeleted &&
                    t.TransactionDate >= from && t.TransactionDate <= statement.Date)
                .Select(t => new { t.Id, t.ClientInvestmentAccountId, t.TransactionDate, t.Description, t.InvestmentFrequency, t.IsFinal,
                    t.WithdrawalAmountForeign, t.WithdrawalAmountZar, t.InvestmentAmountForeign, t.InvestmentAmountZar, t.BalanceForeign, t.BalanceZar })
                .ToListAsync()).ToLookup(t => t.ClientInvestmentAccountId);
            foreach (var account in closureCandidates)
            {
                var date = account.SurrenderDate!.Value;
                var atClosure = transactions[account.Id].Where(t => t.TransactionDate >= date).ToArray();
                if (atClosure is [var t] && t.TransactionDate == date && t.IsFinal && t.BalanceForeign == 0 &&
                    t.BalanceZar is null or 0 && t.InvestmentAmountForeign is null or 0 && t.InvestmentAmountZar is null or 0 &&
                    (t.WithdrawalAmountForeign > 0 || t.WithdrawalAmountZar > 0) &&
                    string.Equals(t.InvestmentFrequency?.Trim(), "Once Off", StringComparison.OrdinalIgnoreCase) &&
                    IalPolicyReconciliation.IsFullRepurchase(t.Description))
                    surrenderProof.Add(account.Id, new(account.Id, t.Id, date));
            }
        }
        // The full legacy administrator name supplies closure evidence only; reported holdings keep their existing matching rules.
        var owners = accounts.Where(a => a.Administrator == IalMonthlyStatement.Administrator ||
            !reportedAccounts.Contains(a.AccountNumber!.Trim())).Select(a =>
        {
            var client = byId.GetValueOrDefault(a.ClientId);
            var legacyId = client?.LegacyClientId ?? 0;
            return new IalPolicyOwner(a.AccountNumber!.Trim(), uniqueClients.ContainsKey(legacyId) ? legacyId : 0, client?.DisplayName ?? "",
                a.ProductName ?? "", a.ProductType ?? "", a.SurrenderDate <= statement.Date, client?.Id,
                surrenderProof.GetValueOrDefault(a.Id));
        }).ToArray();
        var archive = await IalBalanceHistory.ArchiveForPolicyMatching(db, statement.Date);
        var absenceDecisions = new Dictionary<string, IalAbsentPolicyDecision>(StringComparer.OrdinalIgnoreCase);
        foreach (var decision in request.AbsenceDecisions ?? [])
        {
            var account = decision.Account?.Trim() ?? "";
            var reason = decision.Reason?.Trim() ?? "";
            if (account.Length is 0 or > 256 || reason.Length is 0 or > 1000 ||
                !absenceDecisions.TryAdd(account, new(account, reason)))
                blockers.Add("Enter one review reason for each policy you want to record as absent.");
        }
        var match = IalPolicyReconciliation.Match(statement, maps.Select(m => uniqueClients.ContainsKey(m.LegacyClientId) ? m : m with { LegacyClientId = 0 }).ToArray(),
            owners, archive.Where(h => h.LegacyClientId is int id && uniqueClients.ContainsKey(id)).ToArray(),
            uniqueClients.ToDictionary(pair => pair.Key, pair => pair.Value.DisplayName), absenceDecisions);
        if (absenceDecisions.Keys.Any(account => !match.PolicyChanges.Any(p => p.AbsenceDecision is not null &&
            p.Account.Equals(account, StringComparison.OrdinalIgnoreCase))))
            blockers.Add("One or more selected policies can no longer be recorded as absent. Remove those selections and preview again.");
        if (!match.PolicyChanges.Any(p => (p.Status is "Reconciled" or IalPolicyReconciliation.ConfirmedSurrender or IalPolicyReconciliation.RecordedAbsent) &&
            p.Updated + p.Added + p.Retired > 0))
            blockers.Add("The batch needs at least one reconciled policy with a balance update.");
        if (current.Any(v => v.ValuationDate > statement.Date) ||
            (last is not null && FundModelJson.Read<IalImportReceipt>(last.DetailJson).Date > statement.Date))
            blockers.Add("This statement is older than the current IAL balances. It cannot replace them.");
        if (last is not null && FundModelJson.Read<IalImportReceipt>(last.DetailJson).Date == statement.Date && prior is null)
            blockers.Add("A different statement was already applied for this date. Reconcile the correction separately.");

        var otherReferences = request.References.Where(r => r.Name is not (IalExchangeRates.Usd or IalExchangeRates.Gbp)).ToArray();
        var sameDate = otherReferences.Where(r => r.Date == statement.Date && r.Value is > 0 and <= 1000 &&
            IalMonthlyStatement.ReferenceNames.Contains(r.Name, StringComparer.Ordinal)).ToArray();
        if (usd.Error is { } usdError && (match.Matches.Any(r => r.Currency == "USD") || request.References.Any(r => r.Name == IalExchangeRates.Usd) || request.FxOverride is not null))
            blockers.Add($"USD/ZAR: {usdError}");
        if (gbp.Error is { } gbpError && (match.Matches.Any(r => r.Currency == "GBP") || request.References.Any(r => r.Name == IalExchangeRates.Gbp) || request.SterlingOverride is not null))
            blockers.Add($"GBP/ZAR: {gbpError}");
        if (sameDate.Length != otherReferences.Length || sameDate.Select(r => r.Name).Distinct().Count() != sameDate.Length)
            blockers.Add("Remove stale, unknown or duplicate price and exchange-rate files.");
        var legacy = new List<string>();
        if (match.HasHeldPolicies || match.Matches.Length == 0)
            legacy.Add("No KanaanClients bundle for partial or empty batches. The legacy upload replaces the whole provider balance set.");
        if (match.PolicyChanges.Any(p => p.AbsenceDecision is not null))
            legacy.Add("No KanaanClients replacement bundle while a recorded absence still needs closure confirmation.");
        if (new[] { "MG Price", "EO Price", "SO Price" }
            .Any(name => !sameDate.Any(r => r.Name == name)))
            legacy.Add("Supply same-date MG, EO and SO prices for the KanaanClients bundle.");
        if (usd.Quote is null || gbp.Quote is null) legacy.Add("Both USD/ZAR and GBP/ZAR are needed for the KanaanClients bundle.");
        var stamp = FundModelService.Hash(FundModelJson.Write(new { hash, request.FileName, request.References, usd, gbp,
            last = last?.Id, maps, match }));
        return new(stamp, statement.Date, hash, match, usd.Quote?.Value, blockers.Distinct().ToArray(),
            legacy.ToArray(), prior?.Id, match.Matches.Where(r => r.Map.PreviousUsd is > 0 &&
                Math.Abs(r.Native / r.Map.PreviousUsd.Value - 1) > .1m).ToArray(), usd.Quote, gbp.Quote,
            prior is null ? null : FundModelJson.Read<IalImportReceipt>(prior.DetailJson).Policies);
    }

    private sealed record HoldingSource(string InstrumentAccount, string InstrumentCode, string StatementHash, int SourceRow,
        decimal UsdZar, decimal? PreviousUsd, DateOnly? PreviousDate, string Currency = "USD");
    private sealed record FxResolution(IalFxQuote? Quote, string? Error);
}
