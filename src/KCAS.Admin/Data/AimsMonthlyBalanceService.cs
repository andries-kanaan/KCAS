using System.ComponentModel.DataAnnotations;
using System.Data;
using System.Globalization;
using System.Security.Claims;
using System.Text;
using Microsoft.EntityFrameworkCore;

namespace KCAS.Admin.Data;

public sealed record AimsAbsenceDecision(string Policy, string FollowUpReference);
public sealed record AimsBalanceRequest(DateOnly Date, AimsStatementUpload Bulk, AimsStatementUpload[] Supplements,
    string[] ExcludedClientNumbers, AimsAbsenceDecision[]? Absences = null);
public sealed record AimsBalanceRow(int ClientId, int? LegacyClientId, string ClientName, string? KanaanId, string CompanyCode,
    string Policy, string Fund, DateOnly? ValuationDate, decimal Amount, string Product, string ProductType, string Source, int[] SourceRows);
public sealed record AimsPolicyReview(string Policy, string Client, string? CompanyCode, string Status, string Detail,
    decimal Previous, decimal Reported, decimal Current, int Added, int Removed,
    bool CanRecordAbsent = false, string? AbsenceReference = null, bool RetainedFamilyOwner = false)
{
    public string? FullClientName { get; init; }
    public string? ShortClientName { get; init; }
    public int? MatchedClientId { get; init; }
    public bool Held => Status == "Review";
    public bool Changed => RetainedFamilyOwner || Added != 0 || Removed != 0 ||
        (Previous != 0 && Math.Abs(Current - Previous) / Math.Abs(Previous) > .1m);
}
public sealed record AimsBalancePreview(DateOnly Date, string Stamp, AimsStatementSource[] Sources, AimsPolicyReview[] Policies,
    int ExcludedSourceRows, int BelowThreshold, string[] Blockers, long? SavedBatchId)
{
    public bool HasHeld => Policies.Any(p => p.Held);
}
public sealed record AimsBalanceBatch(long Id, DateOnly Date, string Source, bool LegacyReady, int HoldingCount, int Held, int RecordedAbsent);
public sealed record AimsBalanceHistory(AimsBalanceBatch[] Batches, AimsBalanceRow[] Rows, string? ClientName);

public sealed class AimsMonthlyBalanceService(IDbContextFactory<ApplicationDbContext> factory)
{
    internal const string Category = "AimsMonthlyBalanceBatch";
    internal const string Opening = "AimsOpeningBalanceSnapshot";
    internal const string Provider = "AIMS";
    internal const string Administrator = "AIMS, ABSA";
    internal const string RecordedAbsent = "Absent, recorded at zero";
    private const string AbsenceLabel = "Not listed on AIMS statement";
    private const int MaxSupplements = 15;
    private static readonly StringComparer Key = StringComparer.OrdinalIgnoreCase;
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    internal static bool Owns(string? provider, string? administrator) =>
        Key.Equals(provider?.Trim(), Provider) && Key.Equals(administrator?.Trim(), Administrator);

    internal static Task<bool> HasAppliedAsync(ApplicationDbContext db, CancellationToken ct = default) =>
        db.ModelEvents.AnyAsync(e => e.Action == Category, ct);

    public async Task<AimsBalancePreview> PreviewAsync(AimsBalanceRequest request, ClaimsPrincipal user)
    {
        await using var db = await factory.CreateDbContextAsync();
        await FundModelTransferService.AuthorizeAsync(db, user);
        return (await InspectAsync(db, request, Parse(request), tracking: false)).Preview;
    }

    public async Task<long> ApplyAsync(AimsBalanceRequest request, string stamp, string reason, bool retainHeld, ClaimsPrincipal user)
    {
        reason = ComplianceWorkflowAccess.Required(reason, "Review reason", 2000);
        await using var db = await factory.CreateDbContextAsync();
        var actor = await FundModelTransferService.AuthorizeAsync(db, user);
        var statements = Parse(request);
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
        await FundModelTransferService.AuthorizeAsync(db, user);
        var plan = await InspectAsync(db, request, statements, tracking: true);
        if (plan.Preview.SavedBatchId is long existing) return existing;
        if (plan.Preview.Stamp != stamp || plan.Preview.Blockers.Length != 0)
            throw new ValidationException("The source, policy ownership or balances changed, or there are blockers. Review the preview again.");
        if (plan.Preview.HasHeld && !retainHeld)
            throw new ValidationException("Confirm that policies needing review retain their original balances and dates.");

        var now = DateTime.UtcNow;
        if (plan.Latest is null)
            foreach (var group in plan.Previous.Where(p => p.Row.ValuationDate is not null).GroupBy(p => p.Row.ValuationDate!.Value))
                db.ModelEvents.Add(Event(Opening, actor, now, new Receipt(group.Key, [], [], [], group.Select(p => p.Row).ToArray(),
                    "Opening KCAS balances", false)));
        db.ClientFundValuations.RemoveRange(plan.Retired);
        var next = Math.Min(0, (await db.ClientFundValuations.MinAsync(v => (int?)v.LegacyFundId)) ?? 0);
        foreach (var change in plan.Accepted)
        {
            var row = change.Row;
            var valuation = change.Existing ?? new ClientFundValuation
            {
                ClientId = row.ClientId, LegacyClientId = row.LegacyClientId, LegacyFundId = checked(--next), OpenedBy = actor,
                CompanyDescription = Provider, Administrator = Administrator
            };
            if (change.Existing is null) db.ClientFundValuations.Add(valuation);
            valuation.KanaanId = row.KanaanId;
            valuation.CompanyClientNumber = row.CompanyCode;
            valuation.InvestmentUniqueNumber = row.Policy;
            valuation.FundName = row.Fund;
            valuation.ValuationDate = request.Date;
            valuation.AmountForeign = 0;
            valuation.AmountZar = row.Amount;
            valuation.ProductName = row.Product;
            valuation.ProductType = row.ProductType;
            valuation.UpdatedBy = actor;
            valuation.ImportedAtUtc = now;
            var absence = change.Absence;
            valuation.FundDescription = absence is null ? valuation.FundDescription : "Administrator follow-up pending. No surrender recorded.";
            valuation.PayloadJson = FundModelJson.Write(new { row.Source, change.SourceHash, row.SourceRows, Provider, Absence = absence });
        }
        var receipt = new Receipt(request.Date, plan.Preview.Sources, NormalizeExclusions(request.ExcludedClientNumbers),
            plan.Preview.Policies, plan.SnapshotRows, reason, !plan.Preview.HasHeld);
        var record = Event(Category, actor, now, receipt);
        db.ModelEvents.Add(record);
        await db.SaveChangesAsync();
        await transaction.CommitAsync();
        return record.Id;
    }

    public async Task<string[]> SavedExclusionsAsync(ClaimsPrincipal user)
    {
        await using var db = await factory.CreateDbContextAsync();
        await FundModelTransferService.AuthorizeAsync(db, user);
        return (await LatestAsync(db))?.Receipt.ExcludedClientNumbers ?? [];
    }

    public async Task<AimsBalanceBatch?> LatestBatchAsync(ClaimsPrincipal user)
    {
        await using var db = await factory.CreateDbContextAsync();
        await FundModelTransferService.AuthorizeAsync(db, user);
        return await LatestAsync(db) is { } latest ? Summary(latest.Id, latest.Receipt, latest.Receipt.Rows.Length) : null;
    }

    public async Task<AimsBalanceHistory> HistoryAsync(long? batchId, int? clientId, ClaimsPrincipal user)
    {
        await using var db = await factory.CreateDbContextAsync();
        await FundModelTransferService.AuthorizeAsync(db, user);
        var clientName = clientId.HasValue
            ? ClientNameFormatter.ShortName(await db.Clients.AsNoTracking().SingleOrDefaultAsync(c => c.Id == clientId)
                ?? throw new ValidationException("Client not found."))
            : null;
        var records = await db.ModelEvents.AsNoTracking().Where(e => e.Action == Category || e.Action == Opening)
            .OrderByDescending(e => e.Id).Select(e => new { e.Id, e.DetailJson }).ToArrayAsync();
        var snapshots = records.Select(r => new Stored(r.Id, FundModelJson.Read<Receipt>(r.DetailJson))).ToList();
        if (snapshots.Count == 0)
        {
            var current = await db.ClientFundValuations.AsNoTracking().Include(v => v.Client)
                .Where(v => v.CompanyDescription == Provider && v.Administrator == Administrator && v.ValuationDate.HasValue &&
                    (!clientId.HasValue || v.ClientId == clientId)).ToListAsync();
            snapshots.AddRange(current.GroupBy(v => v.ValuationDate!.Value).OrderByDescending(g => g.Key)
                .Select(g => new Stored(-g.Key.DayNumber, new(g.Key, [], [], [], g.Select(AsRow).ToArray(), "Opening KCAS balances", false))));
        }
        var batches = snapshots
            .Select(r => (r.Id, r.Receipt, Rows: r.Receipt.Rows.Where(row => !clientId.HasValue || row.ClientId == clientId).ToArray()))
            .Where(r => r.Rows.Length > 0 || !clientId.HasValue).ToArray();
        var selected = batchId.HasValue ? batches.FirstOrDefault(b => b.Id == batchId) : batches.FirstOrDefault();
        var rows = selected.Rows ?? [];
        var ids = rows.Select(row => row.ClientId).Distinct().ToArray();
        var clients = ids.Length == 0 ? Array.Empty<Client>() : await db.Clients.AsNoTracking().Where(c => ids.Contains(c.Id)).ToArrayAsync();
        var names = clients.ToDictionary(c => c.Id, ClientNameFormatter.ShortName);
        return new(batches.Select(b => Summary(b.Id, b.Receipt, b.Rows.Length)).ToArray(),
            rows.Select(row => row with { ClientName = names.GetValueOrDefault(row.ClientId, row.ClientName) }).ToArray(), clientName);
    }

    public async Task<byte[]?> DownloadAsync(long id, ClaimsPrincipal user)
    {
        await using var db = await factory.CreateDbContextAsync();
        await FundModelTransferService.AuthorizeAsync(db, user);
        var batch = await LatestAsync(db);
        return batch is { Receipt.LegacyReady: true } && batch.Id == id && batch.Receipt.Rows.Length > 0
            ? LegacyCsv(batch.Receipt.Rows, batch.Receipt.Date)
            : null;
    }

    internal static byte[] LegacyCsv(IEnumerable<AimsBalanceRow> rows, DateOnly date)
    {
        var csv = new StringBuilder();
        foreach (var r in rows.OrderBy(r => r.CompanyCode, Key).ThenBy(r => r.Policy, Key).ThenBy(r => r.Fund, Key))
        {
            var fields = new[] { r.CompanyCode, r.Policy, r.LegacyClientId!.Value.ToString(Invariant), r.ClientName, r.Fund,
                r.Amount.ToString("F2", Invariant), date.ToString("d-MMM-yy", Invariant), "", r.Product, r.ProductType, Administrator, "", "", "" };
            csv.AppendJoin(',', fields.Select(value => "\"" + value.Replace("\"", "\"\"").Replace("\r", " ").Replace("\n", " ") + "\""));
            csv.Append("\r\n");
        }
        return Encoding.UTF8.GetBytes(csv.ToString());
    }

    private static AimsMarketValueStatement[] Parse(AimsBalanceRequest request)
    {
        if (request.Date < new DateOnly(2000, 1, 1) || request.Date > DateOnly.FromDateTime(DateTime.UtcNow.AddHours(2)))
            throw new ValidationException("Enter the actual valuation date from the AIMS portal, not the download date.");
        if (request.Supplements.Length > MaxSupplements ||
            request.Bulk.Content.LongLength + request.Supplements.Sum(s => s.Content.LongLength) > 24L * 1024 * 1024)
            throw new ValidationException("Choose at most 15 supplemental reports and no more than 24 MB in total.");
        var exclusions = NormalizeExclusions(request.ExcludedClientNumbers).ToHashSet(Key);
        return new[] { request.Bulk }.Concat(request.Supplements).Select(s => AimsMarketValueStatement.Read(s, exclusions)).ToArray();
    }

    private static string[] NormalizeExclusions(string[] entries)
    {
        var normalized = entries.Select(x => x.Trim().ToUpperInvariant()).Where(x => x != "").Distinct().Order().ToArray();
        if (normalized.Length > 100 || normalized.Any(x => x.Length > 40 || !x.All(char.IsAsciiLetterOrDigit)))
            throw new ValidationException("Enter no more than 100 exact administrator client numbers to exclude.");
        return normalized;
    }

    private static async Task<Plan> InspectAsync(ApplicationDbContext db, AimsBalanceRequest request,
        AimsMarketValueStatement[] statements, bool tracking)
    {
        var latest = await LatestAsync(db);
        var sources = statements.Select(s => s.Source).ToArray();
        var exclusions = NormalizeExclusions(request.ExcludedClientNumbers);
        var bulk = sources[0];
        var sourceHash = statements.SelectMany(s => s.Policies.Select(p => (p.Policy, s.Source.Hash)))
            .ToLookup(p => p.Policy, p => p.Hash, Key);
        var profiles = statements.SelectMany(s => s.Policies).ToLookup(p => p.Policy, Key);
        var query = db.ClientFundValuations.Where(v => v.CompanyDescription == Provider && v.Administrator == Administrator)
            .Include(v => v.Client).OrderBy(v => v.Id);
        var valuations = await (tracking ? query : query.AsNoTracking()).ToListAsync();
        var previous = valuations.Select(v => new Previous(v, AsRow(v))).ToArray();
        var priorPolicies = previous.ToLookup(r => r.Row.Policy, Key);
        var policyNumbers = profiles.Select(g => g.Key).Concat(priorPolicies.Select(g => g.Key))
            .Distinct(Key).Order(Key).ToArray();
        var policiesInScope = policyNumbers.ToHashSet(Key);
        var providerAccounts = await db.ClientInvestmentAccounts.AsNoTracking().Where(a => a.AccountNumber != null &&
            (a.Administrator == Administrator || a.Administrator == Provider || a.Administrator == "Glacier Partners - Absa"))
            .Include(a => a.Client).ToArrayAsync();
        var accounts = providerAccounts.Where(a => policiesInScope.Contains(a.AccountNumber!.Trim())).ToArray();
        var accountOwners = accounts.ToLookup(a => a.AccountNumber!.Trim(), Key);
        var legacyIds = previous.Select(p => p.Row.LegacyClientId).Concat(accounts.Select(a => a.Client.LegacyClientId))
            .Where(i => i.HasValue).Select(i => i!.Value).Distinct().ToArray();
        var uniqueIds = (await db.Clients.AsNoTracking().Where(c => c.LegacyClientId.HasValue && legacyIds.Contains(c.LegacyClientId.Value))
            .GroupBy(c => c.LegacyClientId!.Value).Where(g => g.Count() == 1).Select(g => g.Key).ToArrayAsync()).ToHashSet();
        var blockers = new List<string>();
        var held = new List<AimsBalanceRow>();
        var retire = new List<ClientFundValuation>();
        var accepted = new List<Change>();
        var reviews = new List<AimsPolicyReview>();
        var reviewClients = new Dictionary<string, Client>(Key);
        var proofs = await ConfirmedSurrendersAsync(db, request.Date, accounts.Where(a => !profiles.Contains(a.AccountNumber!.Trim())));

        if (sources.Select(s => s.Hash).Distinct().Count() != sources.Length)
            blockers.Add("The same AIMS file was selected more than once.");
        foreach (var group in profiles.Where(g => g.Count() != 1))
            blockers.Add($"Policy {group.Key} occurs in multiple reports. Only supplement policies absent from the bulk workbook; do not combine two reports for one policy.");
        if (valuations.Any(v => v.ValuationDate > request.Date) || latest?.Receipt.Date > request.Date)
            blockers.Add("This statement is older than current AIMS balances and cannot replace them.");
        if (valuations.Any(v => string.IsNullOrWhiteSpace(v.InvestmentUniqueNumber)))
            blockers.Add("An existing AIMS holding has no policy number. Reconcile it before replacing balances.");

        var currentFiles = sources.Select(s => s.Hash).ToHashSet();
        var prior = latest?.Receipt;
        var sameDate = prior?.Date == request.Date;
        var savedAbsences = sameDate
            ? prior!.Policies.Where(p => p.AbsenceReference is not null).ToDictionary(p => p.Policy, p => p.AbsenceReference!, Key)
            : new(Key);
        var choices = new Dictionary<string, string>(Key);
        foreach (var decision in request.Absences ?? [])
        {
            var policy = decision.Policy?.Trim() ?? "";
            var reference = decision.FollowUpReference?.Trim() ?? "";
            if (policy.Length is 0 or > 40 || reference.Length is 0 or > 1000 || !choices.TryAdd(policy, reference))
                blockers.Add("Enter one administrator follow-up reference (up to 1,000 characters) for each policy to record as absent.");
        }
        foreach (var pair in savedAbsences.Where(p => !profiles.Contains(p.Key)))
            if (!choices.TryAdd(pair.Key, pair.Value) && choices[pair.Key] != pair.Value)
                blockers.Add($"The recorded follow-up for {pair.Key} cannot be replaced in a same-date review.");
        var matchingBase = sameDate && prior!.Sources.FirstOrDefault()?.Hash == bulk.Hash &&
            prior.Sources.All(s => currentFiles.Contains(s.Hash)) && prior.ExcludedClientNumbers.SequenceEqual(exclusions);
        var sameInputs = matchingBase && prior!.Sources.Length == sources.Length &&
            choices.Count == savedAbsences.Count && choices.All(p => savedAbsences.TryGetValue(p.Key, out var reference) && reference == p.Value);
        var existing = sameInputs ? latest?.Id : null;
        if (sameDate && !matchingBase)
            blockers.Add("Keep the original bulk report, previously approved supplements and scope exclusions when following up on this date.");

        foreach (var number in policyNumbers)
        {
            if (number == "") continue;
            var before = priorPolicies[number].ToArray();
            var reported = profiles[number].FirstOrDefault();
            var owners = accountOwners[number].ToArray();
            var clientIds = before.Select(b => b.Row.ClientId).Concat(owners.Select(a => a.ClientId)).Distinct().ToArray();
            var knownClient = before.FirstOrDefault()?.Entity.Client ?? owners.FirstOrDefault()?.Client;
            if (clientIds.Length == 1 && knownClient is not null)
                reviewClients[number] = knownClient;
            var original = before.Sum(r => r.Row.Amount);
            var name = before.FirstOrDefault()?.Row.ClientName ?? owners.FirstOrDefault()?.Client.DisplayName ?? reported?.ReportedName ?? "";
            void Hold(string detail, bool canRecordAbsent = false)
            {
                held.AddRange(before.Select(r => r.Row));
                reviews.Add(new(number, name, reported?.ClientNumber, "Review", detail, original,
                    reported?.Reported ?? 0, original, 0, 0, CanRecordAbsent: canRecordAbsent));
            }

            if (reported is null)
            {
                if (owners.Length == 1 && clientIds.Length == 1 && proofs.TryGetValue(owners[0].Id, out var proof) &&
                    before.All(r => r.Row.ValuationDate <= proof.Date || IsAbsence(r.Row)))
                {
                    retire.AddRange(before.Select(r => r.Entity));
                    reviews.Add(new(number, name, before.FirstOrDefault()?.Row.CompanyCode, "Confirmed surrender",
                        $"Full surrender dated {proof.Date:dd MMM yyyy}; transaction #{proof.TransactionId} confirms zero balance.",
                        original, 0, 0, 0, before.Length));
                }
                else
                {
                    var priorRow = before.FirstOrDefault()?.Row;
                    var canRecord = priorRow is { LegacyClientId: > 0, CompanyCode.Length: > 0 } &&
                        uniqueIds.Contains(priorRow.LegacyClientId.Value) && clientIds.Length == 1 &&
                        owners.Any(a => a.IsFinal && (a.SurrenderDate is null || a.SurrenderDate > request.Date)) &&
                        before.All(p => p.Row.LegacyClientId == priorRow.LegacyClientId &&
                            p.Row.ValuationDate.HasValue && Key.Equals(AimsMarketValueStatement.ClientNumberKey(p.Row.CompanyCode),
                                AimsMarketValueStatement.ClientNumberKey(priorRow.CompanyCode)));
                    if (canRecord && choices.TryGetValue(number, out var reference))
                    {
                        var existingZero = before.FirstOrDefault(p => IsAbsence(p.Row));
                        var removed = before.Where(p => p != existingZero).ToArray();
                        retire.AddRange(removed.Select(p => p.Entity));
                        accepted.Add(new(priorRow! with { Fund = AbsenceLabel, Amount = 0, ValuationDate = request.Date,
                            Source = bulk.Name, SourceRows = [] }, existingZero?.Entity, bulk.Hash, reference));
                        reviews.Add(new(number, name, priorRow!.CompanyCode, RecordedAbsent,
                            "Administrator follow-up pending; no surrender or transfer recorded.",
                            original, 0, 0, existingZero is null ? 1 : 0, removed.Length,
                            CanRecordAbsent: !savedAbsences.ContainsKey(number), AbsenceReference: reference));
                    }
                    else Hold("Not listed in the supplied report. Retain its previous date and balance. Obtain the complete same-date policy report; absence is not a surrender.", canRecord);
                }
                continue;
            }
            if (reported.Issue is not null) { Hold(reported.Issue); continue; }
            if (reported.OutOfScope)
            {
                if (before.Length != 0) { Hold("Already carried as an AIMS holding. Confirm its actual status; a scope exclusion cannot remove it."); continue; }
                reviews.Add(new(number, name, reported.ClientNumber, "Excluded", "Approved administrator client number is outside scope.",
                    0, reported.Reported, 0, 0, 0));
                continue;
            }
            if (before.Length == 0 && reported.Holdings.Length == 0)
            {
                reviews.Add(new(number, name, reported.ClientNumber, "Below thresholds",
                    "No reportable holdings under the legacy balance thresholds.", 0, reported.Reported, 0, 0, 0));
                continue;
            }
            var retainedOwner = clientIds.Length > 1 && CanRetainFamilyOwner(reported, before, owners, request.Date);
            if (clientIds.Length != 1 && !retainedOwner)
            {
                Hold(clientIds.Length == 0 ? "No matching AIMS investment account or previous valuation in KCAS." :
                    "More than one KCAS client owns this policy in the investment accounts or previous valuations.");
                continue;
            }
            if (owners.Length > 0 && owners.All(a => a.SurrenderDate <= request.Date))
            {
                Hold("The statement reports a policy marked surrendered in KCAS. Reconcile the status first.");
                continue;
            }
            if (before.Any(b => !Key.Equals(AimsMarketValueStatement.ClientNumberKey(b.Row.CompanyCode),
                    AimsMarketValueStatement.ClientNumberKey(reported.ClientNumber))))
            {
                Hold("The administrator client number changed from the previous KCAS valuation. Verify the owner before applying.");
                continue;
            }
            var client = before.FirstOrDefault()?.Entity.Client ?? owners[0].Client;
            if (client.LegacyClientId is not > 0 || !uniqueIds.Contains(client.LegacyClientId.Value) ||
                before.Any(b => b.Row.LegacyClientId != client.LegacyClientId) ||
                before.GroupBy(p => p.Row.Fund, Key).Any(g => g.Count() != 1))
            {
                Hold("The policy has a duplicate holding or no unique legacy client match.");
                continue;
            }
            reviewClients[number] = client;
            var fundMap = before.ToDictionary(b => b.Row.Fund, Key);
            var removals = before.Where(b => !reported.Holdings.Any(h => Key.Equals(h.Fund, b.Row.Fund))).ToArray();
            retire.AddRange(removals.Select(b => b.Entity));
            foreach (var holding in reported.Holdings)
            {
                var old = fundMap.GetValueOrDefault(holding.Fund);
                var account = owners.FirstOrDefault(a => a.ClientId == client.Id &&
                    (a.SurrenderDate is null || a.SurrenderDate > request.Date));
                var product = old?.Row.Product ?? before.FirstOrDefault()?.Row.Product ?? account?.ProductName ?? reported.Product;
                var productType = old?.Row.ProductType ?? before.FirstOrDefault()?.Row.ProductType ?? account?.ProductType ?? "";
                accepted.Add(new(new(client.Id, client.LegacyClientId, name, client.KanaanId, reported.ClientNumber, number,
                    old?.Row.Fund ?? holding.Fund, request.Date, holding.Amount, product, productType,
                    reported.Source, holding.SourceRows), old?.Entity, sourceHash[number].First()));
            }
            var notes = new List<string>();
            if (retainedOwner)
                notes.Add("Existing valuation owner retained: the policy number, Glacier investor number and named holder match. Other family account links are unchanged.");
            if (reported.BelowThreshold > 0)
                notes.Add($"{reported.BelowThreshold} fund total(s) excluded under the legacy balance thresholds ({reported.Excluded:N2} ZAR).");
            reviews.Add(new(number, name, reported.ClientNumber, reported.Holdings.Length == 0 ? "Below thresholds" : "Reconciled",
                string.Join(" ", notes), original, reported.Reported, reported.Holdings.Sum(h => h.Amount),
                reported.Holdings.Count(h => !fundMap.ContainsKey(h.Fund)), removals.Length, RetainedFamilyOwner: retainedOwner));
        }

        var appliedChoices = reviews.Where(p => p.Status == RecordedAbsent).Select(p => p.Policy).ToHashSet(Key);
        if (choices.Keys.Any(p => !appliedChoices.Contains(p) &&
            !(savedAbsences.ContainsKey(p) && !profiles.Contains(p) && reviews.Any(r => Key.Equals(r.Policy, p) && r.Status == "Confirmed surrender"))))
            blockers.Add("An absence selection no longer qualifies. It must be missing from every report, with a verified existing AIMS owner and open policy.");
        if (accepted.All(change => change.Absence is not null))
            blockers.Add("No eligible AIMS statement holdings were reconciled. A replacement cannot contain only absent policies.");
        var writes = accepted.ToArray();
        var deletions = retire.ToArray();
        var snapshotRows = accepted.Select(c => c.Row).Concat(held).ToArray();
        var snapshotReviews = reviews.ToArray();
        if (sameDate && prior is not null)
        {
            var formerlyHeld = prior.Policies.Where(p => p.Held).Select(p => p.Policy).ToHashSet(Key);
            var stillHeld = reviews.Where(p => p.Held).Select(p => p.Policy).ToHashSet(Key);
            var resolvedZeros = reviews.Where(p => savedAbsences.ContainsKey(p.Policy) &&
                p.Status is "Reconciled" or "Confirmed surrender" or "Below thresholds").Select(p => p.Policy).ToHashSet(Key);
            var eligibleChanges = formerlyHeld.Concat(resolvedZeros).ToHashSet(Key);
            var previouslyAccepted = prior.Rows.Where(r => !eligibleChanges.Contains(r.Policy)).ToDictionary(r => (r.Policy.ToUpperInvariant(), r.Fund.ToUpperInvariant()));
            var currentAccepted = accepted.Where(r => !eligibleChanges.Contains(r.Row.Policy)).Select(r => r.Row)
                .ToDictionary(r => (r.Policy.ToUpperInvariant(), r.Fund.ToUpperInvariant()));
            var improved = stillHeld.IsSubsetOf(formerlyHeld) && (stillHeld.Count < formerlyHeld.Count || resolvedZeros.Count > 0);
            if (!improved || !previouslyAccepted.Keys.ToHashSet().SetEquals(currentAccepted.Keys) ||
                previouslyAccepted.Any(p => !currentAccepted.TryGetValue(p.Key, out var row) ||
                    row.ClientId != p.Value.ClientId || row.LegacyClientId != p.Value.LegacyClientId || row.Amount != p.Value.Amount))
            {
                if (!sameInputs || improved)
                    blockers.Add("A follow-up must resolve a held policy or a dated zero without changing other applied balances or introducing new gaps.");
            }
            if (improved) existing = null;
            var changedPolicies = eligibleChanges.Where(p => !stillHeld.Contains(p)).ToHashSet(Key);
            var untouched = prior.Rows.Where(r => !changedPolicies.Contains(r.Policy)).ToArray();
            var untouchedCurrent = previous.Select(p => p.Row).Where(r => !changedPolicies.Contains(r.Policy)).ToArray();
            if (improved && !BalancesUnchanged(untouched, untouchedCurrent))
                blockers.Add("Balances outside the follow-up changed since the saved batch. No balances will be changed by this follow-up.");
            writes = writes.Where(c => changedPolicies.Contains(c.Row.Policy)).ToArray();
            deletions = deletions.Where(v => changedPolicies.Contains(v.InvestmentUniqueNumber?.Trim() ?? "")).ToArray();
            snapshotRows = untouched.Concat(writes.Select(c => c.Row)).ToArray();
            var priorReviews = prior.Policies.ToDictionary(p => p.Policy, Key);
            snapshotReviews = reviews.Select(p => changedPolicies.Contains(p.Policy) ? p : priorReviews.GetValueOrDefault(p.Policy, p)).ToArray();
        }
        var stamp = FundModelService.Hash(FundModelJson.Write(new { request.Date, sources, exclusions, Latest = latest?.Id,
            previous = previous.Select(p => new { p.Entity.Id, p.Row }), reviews, accepted = accepted.Select(c => c.Row) }));
        var presentedReviews = snapshotReviews.Select(p => reviewClients.TryGetValue(p.Policy, out var client)
            ? p with { FullClientName = ClientNameFormatter.FullNameAndSurname(client),
                ShortClientName = ClientNameFormatter.ShortName(client), MatchedClientId = client.Id }
            : p with { FullClientName = profiles[p.Policy].FirstOrDefault()?.ReportedName, MatchedClientId = null }).ToArray();
        return new(new(request.Date, stamp, sources, presentedReviews, statements.Sum(s => s.ExcludedRows),
            statements.Sum(s => s.Policies.Sum(p => p.BelowThreshold)), blockers.ToArray(), existing),
            latest, previous, writes, snapshotRows, deletions);
    }

    private static bool CanRetainFamilyOwner(AimsReportedPolicy reported, Previous[] before,
        ClientInvestmentAccount[] accounts, DateOnly date)
    {
        var client = before.FirstOrDefault()?.Entity.Client;
        if (client is null || client.ClientCategory != ClientCategories.NaturalPerson || !client.IsActive ||
            client.DuplicateOfClientId is not null || reported.NamedHolder is null ||
            before.All(r => IsAbsence(r.Row)) || before.Any(r => r.Row.ClientId != client.Id ||
                !Key.Equals(AimsMarketValueStatement.ClientNumberKey(r.Row.CompanyCode),
                    AimsMarketValueStatement.ClientNumberKey(reported.ClientNumber))))
            return false;
        var family = client.KanaanId?.Trim();
        return !string.IsNullOrEmpty(family) && !family.All(c => c == '0') && NamedHolderMatches(client, reported.NamedHolder) &&
            accounts.Count(a => a.ClientId == client.Id && a.IsFinal && (a.SurrenderDate is null || a.SurrenderDate > date)) == 1 &&
            accounts.Where(a => a.ClientId != client.Id).All(a =>
                Key.Equals(a.Client.KanaanId?.Trim(), family) && !NamedHolderMatches(a.Client, reported.NamedHolder));
    }

    private static bool NamedHolderMatches(Client client, string reported)
    {
        var given = AimsMarketValueStatement.NameKey(client.FullName ?? "");
        var surname = AimsMarketValueStatement.NameKey(client.SurnameOrEntityName);
        if (given == "" || surname == "") return false;
        if (given.EndsWith(" " + surname, StringComparison.OrdinalIgnoreCase))
            given = given[..^(surname.Length + 1)];
        // The saved full name may end with a parenthetical nickname such as "(Bill)".
        var alias = given.LastIndexOf(" (", StringComparison.Ordinal);
        if (alias > 0 && given.EndsWith(')'))
            given = given[..alias];
        return Key.Equals($"{given} {surname}", reported);
    }

    private static bool BalancesUnchanged(AimsBalanceRow[] before, AimsBalanceRow[] current)
    {
        if (before.Length != current.Length) return false;
        static (int, int?, string, string, string, DateOnly?, decimal) KeyOf(AimsBalanceRow r) =>
            (r.ClientId, r.LegacyClientId, r.Policy.ToUpperInvariant(), r.Fund.ToUpperInvariant(),
                AimsMarketValueStatement.ClientNumberKey(r.CompanyCode), r.ValuationDate, r.Amount);
        var counts = before.GroupBy(KeyOf).ToDictionary(g => g.Key, g => g.Count());
        return current.GroupBy(KeyOf).All(g => counts.GetValueOrDefault(g.Key) == g.Count());
    }

    private static async Task<Dictionary<int, IalSurrenderEvidence>> ConfirmedSurrendersAsync(ApplicationDbContext db,
        DateOnly date, IEnumerable<ClientInvestmentAccount> accounts)
    {
        var candidates = accounts.Where(a => a.IsFinal && a.SurrenderDate <= date).ToDictionary(a => a.Id);
        if (candidates.Count == 0) return [];
        var first = candidates.Values.Min(a => a.SurrenderDate!.Value);
        var ids = candidates.Keys.ToArray();
        var transactions = await db.ClientInvestmentTransactions.AsNoTracking().Where(t => ids.Contains(t.ClientInvestmentAccountId) &&
            !t.IsDeleted && t.TransactionDate >= first && t.TransactionDate <= date).ToArrayAsync();
        return transactions.Where(t => t.TransactionDate >= candidates[t.ClientInvestmentAccountId].SurrenderDate)
            .GroupBy(t => t.ClientInvestmentAccountId)
            .Where(g => g.Count() == 1).Select(g => g.Single()).Where(t => t.IsFinal &&
                t.TransactionDate == candidates[t.ClientInvestmentAccountId].SurrenderDate && t.BalanceZar == 0 &&
                t.BalanceForeign is null or 0 && t.InvestmentAmountZar is null or 0 && t.InvestmentAmountForeign is null or 0 &&
                t.WithdrawalAmountZar > 0 && Key.Equals(t.InvestmentFrequency?.Trim(), "Once Off") &&
                IalPolicyReconciliation.IsFullRepurchase(t.Description))
            .ToDictionary(t => t.ClientInvestmentAccountId, t => new IalSurrenderEvidence(t.ClientInvestmentAccountId, t.Id, t.TransactionDate!.Value));
    }

    private static AimsBalanceRow AsRow(ClientFundValuation v) => new(v.ClientId, v.LegacyClientId, v.Client.DisplayName,
        v.KanaanId, v.CompanyClientNumber?.Trim() ?? "", v.InvestmentUniqueNumber?.Trim() ?? "", v.FundName,
        v.ValuationDate, v.AmountZar ?? 0, v.ProductName ?? "", v.ProductType ?? "", "Previous KCAS balance", []);

    private static bool IsAbsence(AimsBalanceRow row) => row.Amount == 0 && row.Fund == AbsenceLabel;

    private static ModelEvent Event(string action, string actor, DateTime at, Receipt receipt) =>
        new() { Action = action, Actor = actor, AtUtc = at, DetailJson = FundModelJson.Write(receipt) };

    private static AimsBalanceBatch Summary(long id, Receipt receipt, int rows) => new(id, receipt.Date,
        receipt.Sources.FirstOrDefault()?.Name ?? "Opening KCAS balances", receipt.LegacyReady, rows,
        receipt.Policies.Count(p => p.Held), receipt.Policies.Count(p => p.Status == RecordedAbsent));

    private static async Task<Stored?> LatestAsync(ApplicationDbContext db)
    {
        var recent = await db.ModelEvents.AsNoTracking().Where(e => e.Action == Category).OrderByDescending(e => e.Id)
            .Select(e => new { e.Id, e.DetailJson }).FirstOrDefaultAsync();
        return recent is null ? null : new(recent.Id, FundModelJson.Read<Receipt>(recent.DetailJson));
    }

    private sealed record Receipt(DateOnly Date, AimsStatementSource[] Sources, string[] ExcludedClientNumbers,
        AimsPolicyReview[] Policies, AimsBalanceRow[] Rows, string Reason, bool LegacyReady);
    private sealed record Stored(long Id, Receipt Receipt);
    private sealed record Previous(ClientFundValuation Entity, AimsBalanceRow Row);
    private sealed record Change(AimsBalanceRow Row, ClientFundValuation? Existing, string SourceHash, string? Absence = null);
    private sealed record Plan(AimsBalancePreview Preview, Stored? Latest, Previous[] Previous, Change[] Accepted,
        AimsBalanceRow[] SnapshotRows, ClientFundValuation[] Retired);
}
