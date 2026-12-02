using System.ComponentModel.DataAnnotations;
using System.Data;
using System.Globalization;
using System.Security.Claims;
using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;

namespace KCAS.Admin.Data;

public sealed record IalHistoricalHolding(int? LegacyClientId, string Account, string Fund, string Currency,
    decimal? Native, decimal? Zar);
public sealed record IalHistoricalSnapshot(DateOnly Date, string Basis, string Source, string? FileHash,
    IalHistoricalHolding[] Holdings, string? Reason = null);
public sealed record IalHistoricalFile(string Name, byte[] Content, IalReference[]? Rates = null);
public sealed record IalHistoricalPreview(DateOnly Date, string Source, int Holdings, string Action);
public sealed record IalHistoricalReview(string Stamp, IalHistoricalPreview[] Files, bool CanApply);
public sealed record IalHistoricalMonth(long Id, DateOnly Date, string Basis, string Source, int Count);
public sealed record IalHistoricalResult(IalHistoricalMonth[] Months, IalHistoricalHolding[] Holdings, string? ClientName);

public sealed class IalBalanceHistory(IDbContextFactory<ApplicationDbContext> factory)
{
    internal const string ArchiveAction = "IalHistoricalBalanceSnapshot";
    internal const string BaselineAction = "IalOpeningBalanceSnapshot";

    internal static async Task<IalHistoricalHolding[]> ArchiveForPolicyMatching(ApplicationDbContext db, DateOnly date)
    {
        var json = await db.ModelEvents.AsNoTracking().Where(e => e.Action == ArchiveAction)
            .Select(e => e.DetailJson).ToArrayAsync();
        return json.Select(FundModelJson.Read<IalHistoricalSnapshot>).Where(s => s.Date == date).SelectMany(s => s.Holdings).ToArray();
    }

    internal static void PreserveOpening(ApplicationDbContext db, string actor, IEnumerable<ClientFundValuation> current)
    {
        foreach (var group in current.Where(v => v.ValuationDate.HasValue).GroupBy(v => v.ValuationDate!.Value))
        {
            var snapshot = new IalHistoricalSnapshot(group.Key, "KCAS opening balances", "Existing KCAS valuation records", null,
                group.Select(v => new IalHistoricalHolding(v.LegacyClientId, v.InvestmentUniqueNumber ?? "", v.FundName,
                    Currency(v.FundName), v.AmountForeign, v.AmountZar)).ToArray());
            db.ModelEvents.Add(Event(BaselineAction, actor, snapshot));
        }
    }

    public async Task<IalHistoricalReview> PreviewAsync(IReadOnlyList<IalHistoricalFile> files, ClaimsPrincipal user)
    {
        await using var db = await factory.CreateDbContextAsync();
        await FundModelTransferService.AuthorizeAsync(db, user);
        var snapshots = Parse(files);
        return Inspect(snapshots, await Load(db));
    }

    public async Task<int> ArchiveAsync(IReadOnlyList<IalHistoricalFile> files, string stamp, string reason, ClaimsPrincipal user)
    {
        reason = ComplianceWorkflowAccess.Required(reason, "Archive reason", 2000);
        await using var db = await factory.CreateDbContextAsync();
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
        var actor = await FundModelTransferService.AuthorizeAsync(db, user);
        var snapshots = Parse(files);
        var review = Inspect(snapshots, await Load(db));
        if (!review.CanApply || review.Stamp != stamp)
            throw new ValidationException("The files or saved history changed, or dates conflict. Preview again before archiving.");
        var added = snapshots.Zip(review.Files).Where(pair => pair.Second.Action == "Archive")
            .Select(pair => Event(ArchiveAction, actor, pair.First with { Reason = reason })).ToArray();
        db.ModelEvents.AddRange(added);
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        return added.Length;
    }

    public async Task<IalHistoricalResult> FindAsync(long? snapshotId, int? clientId, string? account, ClaimsPrincipal user)
    {
        await using var db = await factory.CreateDbContextAsync();
        await FundModelTransferService.AuthorizeAsync(db, user);
        int? legacyId = null;
        string? name = null;
        if (clientId.HasValue)
        {
            var client = await db.Clients.AsNoTracking().Where(c => c.Id == clientId)
                .Select(c => new { c.LegacyClientId, c.DisplayName }).SingleOrDefaultAsync()
                ?? throw new ValidationException("Client not found.");
            legacyId = client.LegacyClientId;
            name = client.DisplayName;
            if (legacyId is null) return new([], [], name);
        }
        var snapshots = await Load(db);
        if (!snapshots.Any(x => x.Snapshot.Basis == "KCAS opening balances") &&
            !await IalMonthlyBalanceService.HasAppliedAsync(db))
        {
            var current = await db.ClientFundValuations.AsNoTracking().Where(v => v.ValuationDate.HasValue &&
                v.CompanyDescription == IalMonthlyStatement.Provider && v.Administrator == IalMonthlyStatement.Administrator).ToListAsync();
            foreach (var group in current.GroupBy(v => v.ValuationDate!.Value))
                snapshots.Add((-(long)group.Key.DayNumber, new(group.Key, "KCAS opening balances", "Existing KCAS valuation records", null,
                    group.Select(v => new IalHistoricalHolding(v.LegacyClientId, v.InvestmentUniqueNumber ?? "", v.FundName,
                        Currency(v.FundName), v.AmountForeign, v.AmountZar)).ToArray())));
        }
        var filtered = snapshots.Select(s => (s.Id, s.Snapshot, Holdings: s.Snapshot.Holdings.Where(h =>
            (!legacyId.HasValue || h.LegacyClientId == legacyId) &&
            (string.IsNullOrWhiteSpace(account) || h.Account.Equals(account.Trim(), StringComparison.OrdinalIgnoreCase))).ToArray()))
            .Where(s => s.Holdings.Length > 0).OrderByDescending(s => s.Snapshot.Date).ThenByDescending(s => s.Id).ToArray();
        var list = filtered.Select(s => new IalHistoricalMonth(s.Id, s.Snapshot.Date, s.Snapshot.Basis, s.Snapshot.Source, s.Holdings.Length)).ToArray();
        var selected = snapshotId.HasValue ? filtered.FirstOrDefault(s => s.Id == snapshotId) : filtered.FirstOrDefault();
        return new(list, selected.Holdings ?? [], name);
    }

    private static async Task<List<(long Id, IalHistoricalSnapshot Snapshot)>> Load(ApplicationDbContext db)
    {
        var events = await db.ModelEvents.AsNoTracking().Where(e => e.Action == ArchiveAction || e.Action == BaselineAction ||
            e.Action == IalMonthlyBalanceService.Category).OrderBy(e => e.Id).ToListAsync();
        return events.Select(e => (e.Id, Snapshot: e.Action == IalMonthlyBalanceService.Category
            ? FromApplied(FundModelJson.Read<IalImportReceipt>(e.DetailJson))
            : FundModelJson.Read<IalHistoricalSnapshot>(e.DetailJson))).ToList();
    }

    private static IalHistoricalSnapshot FromApplied(IalImportReceipt receipt)
    {
        return new(receipt.Date, "KCAS applied IAL statement", receipt.FileName, receipt.FileHash, receipt.Rows.Select(row =>
        {
            var currency = row.Currency;
            var rate = currency == "GBP" ? receipt.Sterling?.Value ?? receipt.References.SingleOrDefault(r => r.Name == IalExchangeRates.Gbp)?.Value
                : receipt.Fx?.Value ?? receipt.References.SingleOrDefault(r => r.Name == IalExchangeRates.Usd)?.Value;
            var native = row.Native;
            return new IalHistoricalHolding(row.Map.LegacyClientId, row.Map.Account, row.Map.Fund, currency, native,
                rate is decimal fx ? IalMonthlyStatement.Money(native * fx) : null);
        }).Concat((receipt.Policies ?? []).Where(policy => policy.StatementZero is not null).Select(policy =>
        {
            var zero = policy.StatementZero!;
            return new IalHistoricalHolding(zero.LegacyClientId, policy.Account, zero.Fund, zero.Currency, 0, 0);
        })).ToArray(), receipt.Reason);
    }

    private static IalHistoricalSnapshot[] Parse(IReadOnlyList<IalHistoricalFile> files)
    {
        if (files.Count is < 1 or > 12 || files.Sum(file => (long)file.Content.Length) > 16 * 1024 * 1024)
            throw new ValidationException("Select 1 to 12 historical files, up to 16 MB in total.");
        return files.Select(ParseFile).OrderBy(m => m.Date).ToArray();
    }

    internal static IalHistoricalSnapshot ParseFile(IalHistoricalFile file)
    {
        var source = ComplianceWorkflowAccess.Required(file.Name, "Archive file name", 255);
        var dates = new HashSet<DateOnly>();
        var holdings = new List<IalHistoricalHolding>();
        var seen = new HashSet<(int, string, string)>();
        var rates = file.Rates ?? [];
        using var parser = IalMonthlyStatement.Parser(file.Content);
        while (!parser.EndOfData)
        {
            var number = parser.LineNumber;
            var row = parser.ReadFields();
            if (row is not { Length: 11 or 12 } || holdings.Count >= 10000 ||
                !row[10].Equals(IalMonthlyStatement.Administrator, StringComparison.OrdinalIgnoreCase) ||
                !int.TryParse(row[2], NumberStyles.None, CultureInfo.InvariantCulture, out var clientId) || clientId <= 0 ||
                row[1].Length is 0 or > 256 || row[4].Length is 0 or > 256 ||
                !IalMonthlyStatement.Number(row[5].Replace(" ", "").Replace("\u00A0", ""), out var native) ||
                native is < -1_000_000_000_000m or > 1_000_000_000_000m)
                throw new ValidationException($"{source}, row {number}: expected a prepared KanaanClients IAL balance row.");
            var date = IalMonthlyStatement.Date(row[6]);
            if (date.Year < 2000 || date > DateOnly.FromDateTime(DateTime.Today))
                throw new ValidationException($"{source}, row {number}: invalid historical valuation date.");
            if (!seen.Add((clientId, row[1].ToUpperInvariant(), row[4].ToUpperInvariant())))
                throw new ValidationException($"{source}, row {number}: duplicate client, account and fund.");
            dates.Add(date);
            var currency = Currency(row[4]);
            var rateName = currency == "GBP" ? "Sterling Exchange Rate" : IalExchangeRates.Usd;
            var matching = rates.Where(r => r.Name == rateName && r.Date == date).ToArray();
            if (matching.Length > 1 || matching.Any(r => r.Value is <= 0 or > 1000))
                throw new ValidationException($"{source}: conflicting or invalid {currency}/ZAR rate for {date:yyyy-MM-dd}.");
            holdings.Add(new(clientId, row[1], row[4], currency, native, matching.Length == 1
                ? IalMonthlyStatement.Money(native * matching[0].Value) : null));
        }
        if (dates.Count != 1) throw new ValidationException($"{source}: use one actual valuation date per prepared IAL file.");
        return new(dates.Single(), "Archived KanaanClients CSV", source, Convert.ToHexString(SHA256.HashData(file.Content)), holdings.ToArray());
    }

    private static IalHistoricalReview Inspect(IalHistoricalSnapshot[] incoming, List<(long Id, IalHistoricalSnapshot Snapshot)> saved)
    {
        var previous = saved.Where(x => x.Snapshot.Basis == "Archived KanaanClients CSV").ToArray();
        var rows = incoming.Select(file =>
        {
            var sameDate = previous.Where(x => x.Snapshot.Date == file.Date).Select(x => x.Snapshot).ToArray();
            var action = incoming.Count(x => x.Date == file.Date) > 1 ? "Conflicting files for date" :
                sameDate.Length == 0 ? "Archive" : sameDate.Any(p => ContentDigest(p) == ContentDigest(file)) ? "Already archived" : "Conflicts with saved archive";
            return new IalHistoricalPreview(file.Date, file.Source, file.Holdings.Length, action);
        }).ToArray();
        var stamp = FundModelService.Hash(FundModelJson.Write(new { files = incoming.Select(ContentDigest), ids = previous.Select(p => p.Id) }));
        return new(stamp, rows, rows.All(x => x.Action is "Archive" or "Already archived"));
    }

    private static string ContentDigest(IalHistoricalSnapshot s) => FundModelService.Hash(FundModelJson.Write(new { s.Date, s.FileHash, s.Holdings }));
    private static string Currency(string fund) => fund.Contains("(GBP)", StringComparison.OrdinalIgnoreCase) ? "GBP" : "USD";
    private static ModelEvent Event(string action, string actor, IalHistoricalSnapshot snapshot) =>
        new() { Action = action, Actor = actor, AtUtc = DateTime.UtcNow, DetailJson = FundModelJson.Write(snapshot) };
}
