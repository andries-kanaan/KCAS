using System.ComponentModel.DataAnnotations;
using System.Data;
using System.Security.Claims;
using Microsoft.EntityFrameworkCore;

namespace KCAS.Admin.Data;

public sealed record IalLegacyExportAbsence(string Policy, string Client, string Currency);
public sealed record IalLegacyExportPreview(long BatchId, DateOnly Date, string SourceFileName, int StatementHoldings,
    IalLegacyExportAbsence[] Absences, IalReference[] References, string[] AcceptedZeroPolicies,
    string[] Blockers, string Stamp, bool CanDownload, string? PreparedBy, DateTime? PreparedAtUtc);

public sealed class IalLegacyExportService(IDbContextFactory<ApplicationDbContext> factory)
{
    internal const string Category = "IalKanaanClientsExport";
    private static readonly string[] RequiredPrices = ["MG Price", "EO Price", "SO Price"];

    public async Task<IalLegacyExportPreview?> ReviewAsync(long? batchId, IalReference[]? prices, string[]? acceptedZeroPolicies,
        ClaimsPrincipal user)
    {
        await using var db = await factory.CreateDbContextAsync();
        await FundModelTransferService.AuthorizeAsync(db, user);
        var source = await FindAsync(db, batchId);
        return source is null ? null : Inspect(source, prices, acceptedZeroPolicies).Preview;
    }

    public async Task<IalLegacyExportPreview> PrepareAsync(long batchId, IalReference[] prices, string[] acceptedZeroPolicies,
        string stamp, string reason, ClaimsPrincipal user)
    {
        reason = ComplianceWorkflowAccess.Required(reason, "Export review reason", 2000);
        await using var db = await factory.CreateDbContextAsync();
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
        var actor = await FundModelTransferService.AuthorizeAsync(db, user);
        var source = await FindAsync(db, batchId) ?? throw new ValidationException("IAL batch not found.");
        var plan = Inspect(source, prices, acceptedZeroPolicies);
        if (stamp != plan.Preview.Stamp)
            throw new ValidationException("The batch or export choices changed. Review the export again.");
        if (plan.Preview.Blockers.Length != 0)
            throw new ValidationException("Resolve the export blockers before preparing the replacement file.");

        if (source.Prepared?.Receipt.Stamp != stamp)
        {
            var prepared = new ExportReceipt(batchId, source.Import.FileHash, stamp, plan.Preview.References,
                plan.Preview.AcceptedZeroPolicies, reason);
            var record = new ModelEvent
            {
                Action = Category, Actor = actor, AtUtc = DateTime.UtcNow, DetailJson = FundModelJson.Write(prepared)
            };
            db.ModelEvents.Add(record);
            await db.SaveChangesAsync();
            source = source with { Prepared = new(record, prepared) };
        }
        await transaction.CommitAsync();
        return Inspect(source, null, null).Preview;
    }

    internal static async Task<(byte[] Bytes, DateOnly Date)?> DownloadAsync(ApplicationDbContext db, long batchId)
    {
        var source = await FindAsync(db, batchId);
        if (source is not { Latest: true }) return null;
        var plan = Inspect(source, null, null);
        if (!plan.Preview.CanDownload) return null;
        return (IalMonthlyStatement.LegacyBundle(source.Import.Date, source.Import.Rows, plan.Preview.References, plan.Zeros),
            source.Import.Date);
    }

    private static async Task<ExportSource?> FindAsync(ApplicationDbContext db, long? batchId)
    {
        var batches = db.ModelEvents.AsNoTracking().Where(record => record.Action == IalMonthlyBalanceService.Category);
        var latestId = await batches.MaxAsync(record => (long?)record.Id);
        var id = batchId ?? latestId;
        if (id is null) return null;
        var json = await batches.Where(record => record.Id == id).Select(record => record.DetailJson).SingleOrDefaultAsync();
        if (json is null) return null;
        var import = FundModelJson.Read<IalImportReceipt>(json);
        var records = await db.ModelEvents.AsNoTracking().Where(record => record.Action == Category)
            .OrderByDescending(record => record.Id).ToListAsync();
        var prepared = records.Select(record => new PreparedExport(record, FundModelJson.Read<ExportReceipt>(record.DetailJson)))
            .FirstOrDefault(item => item.Receipt.BatchId == id && item.Receipt.FileHash == import.FileHash);
        return new(id.Value, id == latestId, import, prepared);
    }

    private static ExportPlan Inspect(ExportSource source, IalReference[]? prices, string[]? accepted)
    {
        var import = source.Import;
        var blockers = new List<string>();
        if (!source.Latest)
            blockers.Add("Only the latest applied IAL month can replace KanaanClients balances.");
        if (import.Rows.Length == 0 || import.Retained.Length != 0 || import.Deferred.Length != 0 ||
            (import.Policies ?? []).Any(policy => policy.Status == "Review"))
            blockers.Add("This batch is incomplete. Held policies cannot be removed by a KanaanClients replacement export.");

        var references = MergeReferences(import, source.Prepared?.Receipt.References, prices ?? [], blockers);
        var known = new Dictionary<string, IalBalanceMap>(StringComparer.OrdinalIgnoreCase);
        var occupied = import.Rows.Select(row => row.Map.Account).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var absences = new List<IalLegacyExportAbsence>();
        foreach (var policy in (import.Policies ?? []).Where(policy => policy.StatementZero is not null || policy.AbsenceDecision is not null))
        {
            var zero = policy.StatementZero;
            var prior = (import.Retired ?? []).Where(row => row.Account.Equals(policy.Account, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (policy.Status != IalPolicyReconciliation.RecordedAbsent || policy.AbsenceDecision is null ||
                !policy.Account.Equals(policy.AbsenceDecision.Account, StringComparison.OrdinalIgnoreCase) ||
                zero is not { LegacyClientId: > 0, Currency: "USD" or "GBP" } ||
                prior.Length == 0 || prior.Any(row => row.LegacyClientId != zero.LegacyClientId) ||
                string.IsNullOrWhiteSpace(prior[0].CompanyCode) || occupied.Contains(policy.Account) || known.ContainsKey(policy.Account))
            {
                blockers.Add($"The saved zero for {policy.Account} could not be verified against the batch. No replacement file will be prepared.");
                continue;
            }
            var map = prior[0] with
            {
                Fund = zero.Fund,
                Description = "Not listed on IAL statement. Payout not confirmed; not a surrender."
            };
            known.Add(policy.Account, map);
            absences.Add(new(policy.Account, policy.ClientName ?? map.Name, zero.Currency));
        }
        var submitted = (accepted ?? source.Prepared?.Receipt.AcceptedZeroPolicies ?? [])
            .Order(StringComparer.OrdinalIgnoreCase).ToArray();
        var selected = submitted.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (selected.Count != submitted.Length || selected.Any(account => !known.ContainsKey(account)))
            blockers.Add("The selected policy zeros do not match this saved batch. Review the export again.");
        if (known.Keys.Any(account => !selected.Contains(account)))
            blockers.Add("Confirm each listed policy zero for the KanaanClients replacement file.");
        var zeros = known.Where(pair => selected.Contains(pair.Key)).OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
            .Select(pair => pair.Value).ToArray();
        var normalizedSelection = zeros.Select(map => map.Account).ToArray();
        var stamp = FundModelService.Hash(FundModelJson.Write(new { source.Id, import.FileHash, references, normalizedSelection }));
        var canDownload = blockers.Count == 0 && (source.Prepared?.Receipt.Stamp == stamp ||
            import.LegacyReady && source.Prepared is null && absences.Count == 0 && (prices?.Length ?? 0) == 0);
        return new(new(source.Id, import.Date, import.FileName, import.Rows.Length, absences.ToArray(), references,
            normalizedSelection, blockers.Distinct().ToArray(), stamp, canDownload, source.Prepared?.Record.Actor,
            source.Prepared?.Record.AtUtc), zeros);
    }

    private static IalReference[] MergeReferences(IalImportReceipt import, IalReference[]? prepared, IalReference[] supplied, List<string> blockers)
    {
        var refs = new Dictionary<string, IalReference>(StringComparer.Ordinal);
        foreach (var item in import.References)
        {
            var isFx = IsFx(item.Name);
            if (!IalMonthlyStatement.ReferenceNames.Contains(item.Name, StringComparer.Ordinal) ||
                item.Value is <= 0 or > 1000 || item.Date > import.Date ||
                (isFx ? item.Date < import.Date.AddDays(-4) : item.Date != import.Date) || !refs.TryAdd(item.Name, item))
                blockers.Add("The saved batch has invalid or duplicate price or exchange-rate references.");
        }
        foreach (var item in (prepared ?? []).Where(item => !IsFx(item.Name)))
            refs[item.Name] = item;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in supplied)
        {
            if (IsFx(item.Name) || !IalMonthlyStatement.ReferenceNames.Contains(item.Name, StringComparer.Ordinal) ||
                item.Date != import.Date || item.Value is <= 0 or > 1000 || !seen.Add(item.Name))
            {
                blockers.Add("Use unique fund price files dated on the saved statement date. The approved exchange rates cannot be replaced here.");
                continue;
            }
            refs[item.Name] = item;
        }
        var missing = RequiredPrices.Where(name => !refs.ContainsKey(name)).ToArray();
        if (missing.Length > 0) blockers.Add($"Missing fund prices: {string.Join(", ", missing)}.");
        if (!refs.ContainsKey(IalExchangeRates.Usd) || !refs.ContainsKey(IalExchangeRates.Gbp))
            blockers.Add("Both approved exchange rates must be present in the saved batch.");
        return refs.Values.OrderBy(item => item.Name, StringComparer.Ordinal).ToArray();
    }

    private static bool IsFx(string name) => name is IalExchangeRates.Usd or IalExchangeRates.Gbp;

    private sealed record ExportReceipt(long BatchId, string FileHash, string Stamp, IalReference[] References,
        string[] AcceptedZeroPolicies, string Reason);
    private sealed record PreparedExport(ModelEvent Record, ExportReceipt Receipt);
    private sealed record ExportSource(long Id, bool Latest, IalImportReceipt Import, PreparedExport? Prepared);
    private sealed record ExportPlan(IalLegacyExportPreview Preview, IalBalanceMap[] Zeros);
}
