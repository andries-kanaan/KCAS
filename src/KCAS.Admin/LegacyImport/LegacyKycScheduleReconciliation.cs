using System.Data;
using System.Globalization;
using System.Text.Json;
using KCAS.Admin.Data;
using Microsoft.EntityFrameworkCore;

namespace KCAS.Admin.LegacyImport;

public sealed record LegacyKycScheduleLine(
    long SourceId, string? Administrator, string? Product, string? PolicyNumber, string? Fund,
    string? Description, decimal? Value, long? MatchedSourceId);

public sealed record LegacyKycSchedulePreview(
    int LegacyClientId, int ClientId, string Name, string KanaanId,
    IReadOnlyList<LegacyKycScheduleLine> Current, IReadOnlyList<LegacyKycScheduleLine> Incoming,
    IReadOnlyList<string> Blockers, string Stamp, bool Applied, string? ApprovedBy, DateTime? ApprovedAtUtc, string? ReviewReason);

internal sealed record LegacyKycScheduleApproval(LegacyKycSchedulePreview Schedule, int AppliedCount, string RunStatus);
internal sealed record LegacyKycScheduleSelection(int LegacyClientId, string Stamp, string Reason);
internal sealed record LegacyKycScheduleOutcome(int LegacyClientId, bool Applied);

internal static class LegacyKycScheduleReconciliation
{
    internal const string Table = "tbl_kyc";

    internal static IQueryable<LegacyImportRowState> Candidates(ApplicationDbContext db, long runId) =>
        db.LegacyImportRowStates.Where(row => row.LegacyImportRunId == runId && row.SourceTable == Table &&
            (row.Classification == LegacyImportClassifications.New || row.Classification == LegacyImportClassifications.MissingFromSource));

    internal static IReadOnlyList<ScheduleGroup> FindGroups(IEnumerable<LegacyImportRowState> rows) =>
        rows.Where(row => row.SourceTable == Table &&
                row.Classification is LegacyImportClassifications.New or LegacyImportClassifications.MissingFromSource)
            .Select(row => new ScheduleRow(row, ReadPayload(row.Classification == LegacyImportClassifications.New
                ? row.IncomingPayloadJson : row.BaselinePayloadJson)))
            .Where(row => ReadId(row.Values, "client_id") is > 0)
            .GroupBy(row => ReadId(row.Values, "client_id")!.Value)
            .Select(group => new ScheduleGroup(group.Key,
                group.Where(row => row.Row.Classification == LegacyImportClassifications.MissingFromSource).OrderBy(row => row.Row.SourceId).ToArray(),
                group.Where(row => row.Row.Classification == LegacyImportClassifications.New).OrderBy(row => row.Row.SourceId).ToArray()))
            .Where(group => group.Before.Length > 0 && group.After.Length > 0)
            .OrderBy(group => group.LegacyClientId)
            .ToArray();

    internal static IReadOnlySet<long> GroupedNewSourceIds(IEnumerable<LegacyImportRowState> rows) =>
        FindGroups(rows).SelectMany(group => group.After).Select(row => row.Row.SourceId).ToHashSet();

    internal static async Task<IReadOnlyList<LegacyKycSchedulePreview>> PreviewAsync(
        ApplicationDbContext db, LegacyImportRun run, IReadOnlyList<ScheduleGroup> groups, CancellationToken cancellationToken)
    {
        if (run.Mode != LegacyImportModes.Scan || groups.Count == 0)
            return [];

        var data = await LoadDataAsync(db, groups, cancellationToken);
        return groups.Select(group => BuildPlan(run, group, data).Preview).ToArray();
    }

    internal static async Task<IReadOnlyList<LegacyKycScheduleOutcome>> ApplyBatchAsync(
        IReadOnlyList<LegacyKycScheduleSelection> selections, Func<Task> backup,
        Func<LegacyKycScheduleSelection, Task> apply, Action<LegacyKycScheduleSelection, Exception> onFailure)
    {
        await backup();
        var results = new List<LegacyKycScheduleOutcome>(selections.Count);
        foreach (var selection in selections)
        {
            try
            {
                await apply(selection);
                results.Add(new(selection.LegacyClientId, true));
            }
            catch (Exception ex)
            {
                onFailure(selection, ex);
                results.Add(new(selection.LegacyClientId, false));
            }
        }
        return results;
    }

    internal static async Task<LegacyKycScheduleApproval> ApplyAsync(ApplicationDbContext db, long runId, int legacyClientId, string stamp,
        string actor, string reason, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
        var run = await db.LegacyImportRuns.SingleOrDefaultAsync(row => row.Id == runId, cancellationToken);
        if (run is null || !CanApplyRun(run))
            throw new InvalidOperationException("This SQL scan is no longer active. Run a new scan before approving the schedule.");

        var groups = FindGroups(await Candidates(db, runId).Include(row => row.Differences).ToListAsync(cancellationToken));
        var group = groups.SingleOrDefault(candidate => candidate.LegacyClientId == legacyClientId)
            ?? throw new InvalidOperationException("The selected KYC asset schedule is no longer available.");
        var data = await LoadDataAsync(db, [group], cancellationToken, trackPolicies: true);
        var plan = BuildPlan(run, group, data);
        if (plan.Preview.Applied || plan.Preview.Blockers.Count > 0 || !string.Equals(stamp, plan.Preview.Stamp, StringComparison.Ordinal))
            throw new InvalidOperationException("The schedule changed or is blocked. Refresh the preview and review it again.");

        var now = DateTime.UtcNow;
        var sourceIds = group.Before.Concat(group.After).Select(item => item.Row.SourceId).ToArray();
        var snapshots = await db.LegacySourceSnapshots.Where(snapshot => snapshot.SourceTable == Table &&
                sourceIds.Contains(snapshot.SourceId)).ToDictionaryAsync(snapshot => snapshot.SourceId, cancellationToken);
        var targets = new Dictionary<long, ClientKycPolicy>();

        foreach (var item in group.Before)
        {
            var policy = plan.Current[item.Row.SourceId];
            var incoming = plan.Matches.SingleOrDefault(match => match.Value == item.Row.SourceId);
            // The reviewed scan retains the before-image, even when the old line leaves the current schedule.
            if (!snapshots.ContainsKey(item.Row.SourceId))
            {
                db.LegacySourceSnapshots.Add(new LegacySourceSnapshot
                {
                    SourceTable = Table, SourceId = item.Row.SourceId, PayloadJson = item.Row.BaselinePayloadJson!,
                    Fingerprint = item.Row.BaselineFingerprint!, AcceptedFromRunId = runId,
                    AcceptedAtUtc = now, LastSeenAtUtc = now
                });
            }
            RecordDecision(item.Row, actor, reason, now, item.Row.BaselinePayloadJson, null,
                incoming.Key == 0 ? "Archived from current KYC schedule" : $"Replaced by legacy row {incoming.Key}");
            item.Row.ApplyStatus = LegacyImportApplyStatuses.NotApplicable;
            if (incoming.Key == 0)
                db.ClientKycPolicies.Remove(policy);
            else
                targets.Add(incoming.Key, policy);
        }

        foreach (var item in group.After)
        {
            var row = item.Row;
            var mapped = plan.Incoming[row.SourceId];
            if (targets.TryGetValue(row.SourceId, out var current))
            {
                LegacyKycImportMapper.ApplyUpdatedValues(current, mapped);
                current.LegacyKycId = mapped.LegacyKycId;
            }
            else
            {
                current = mapped;
                db.ClientKycPolicies.Add(current);
                targets.Add(row.SourceId, current);
            }

            if (!snapshots.TryGetValue(row.SourceId, out var snapshot))
            {
                snapshot = new LegacySourceSnapshot { SourceTable = Table, SourceId = row.SourceId };
                db.LegacySourceSnapshots.Add(snapshot);
            }
            snapshot.PayloadJson = row.IncomingPayloadJson;
            snapshot.Fingerprint = row.IncomingFingerprint;
            snapshot.AcceptedFromRunId = runId;
            snapshot.AcceptedAtUtc = now;
            snapshot.LastSeenAtUtc = now;
            RecordDecision(row, actor, reason, now, null, row.IncomingPayloadJson,
                plan.Matches.TryGetValue(row.SourceId, out var oldId) ? $"Updated legacy row {oldId} in place" : "Added to approved KYC schedule");
            row.ApplyStatus = LegacyImportApplyStatuses.Applied;
            run.AppliedCount++;
        }

        await db.SaveChangesAsync(cancellationToken);
        foreach (var item in group.After)
            item.Row.TargetEntityId = targets[item.Row.SourceId].Id;
        if (!await db.LegacyImportRowStates.AnyAsync(row => row.LegacyImportRunId == runId &&
                (row.ApplyStatus == LegacyImportApplyStatuses.PendingReview || row.ApplyStatus == LegacyImportApplyStatuses.ReadyToApply), cancellationToken))
            run.Status = LegacyImportRunStatuses.Completed;
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new(plan.Preview with { Applied = true, ApprovedBy = actor, ApprovedAtUtc = now, ReviewReason = reason },
            run.AppliedCount, run.Status);
    }

    private static void RecordDecision(LegacyImportRowState row, string actor, string reason, DateTime now,
        string? previous, string? incoming, string action)
        => row.Differences.Add(new LegacyImportDifference
        {
            FieldName = "__kyc_schedule__",
            BaselineValue = previous,
            IncomingValue = incoming,
            Decision = LegacyImportDecisionStatuses.AcceptLegacy,
            ResolvedValue = action,
            ReviewedBy = actor,
            ReviewedAtUtc = now,
            ReviewReason = reason
        });

    private static bool CanApplyRun(LegacyImportRun run) => run.Mode == LegacyImportModes.Scan &&
        run.CompletedAtUtc.HasValue && run.Status is LegacyImportRunStatuses.Completed or LegacyImportRunStatuses.AwaitingReview;

    private static async Task<ScheduleData> LoadDataAsync(ApplicationDbContext db, IReadOnlyList<ScheduleGroup> groups,
        CancellationToken cancellationToken, bool trackPolicies = false)
    {
        var ids = groups.Select(group => group.LegacyClientId).ToArray();
        var clients = await db.Clients.AsNoTracking().Where(client => client.LegacyClientId.HasValue && ids.Contains(client.LegacyClientId.Value))
            .ToListAsync(cancellationToken);
        var clientIds = clients.Select(client => client.Id).ToArray();
        var oldTargetIds = groups.SelectMany(group => group.Before).Where(item => item.Row.TargetEntityId is > 0 and <= int.MaxValue)
            .Select(item => (int)item.Row.TargetEntityId!.Value).ToArray();
        var incomingIds = groups.SelectMany(group => group.After).Select(item => ReadId(item.Values, "id") ?? 0)
            .Where(id => id > 0).ToArray();
        var policyQuery = trackPolicies ? db.ClientKycPolicies.AsTracking() : db.ClientKycPolicies.AsNoTracking();
        var policies = await policyQuery.Where(policy => clientIds.Contains(policy.ClientId) ||
                (policy.LegacyKycId.HasValue && incomingIds.Contains(policy.LegacyKycId.Value)))
            .ToListAsync(cancellationToken);
        var linked = await db.ClientKycRecommendations.AsNoTracking()
            .Where(item => item.ClientKycPolicyId.HasValue && oldTargetIds.Contains(item.ClientKycPolicyId.Value))
            .Select(item => item.ClientKycPolicyId!.Value).Distinct().ToListAsync(cancellationToken);
        var classes = await db.KycMainClassReferences.AsNoTracking().Where(item => item.LegacyMainClassId.HasValue)
            .ToDictionaryAsync(item => item.LegacyMainClassId!.Value, item => item.Name, cancellationToken);
        var subclasses = await db.KycSubClassReferences.AsNoTracking().Where(item => item.LegacySubClassId.HasValue)
            .ToDictionaryAsync(item => item.LegacySubClassId!.Value, item => item.Name, cancellationToken);
        return new(clients, policies, linked.ToHashSet(), classes, subclasses);
    }

    private static SchedulePlan BuildPlan(LegacyImportRun run, ScheduleGroup group, ScheduleData data)
    {
        var client = data.Clients.FirstOrDefault(item => item.LegacyClientId == group.LegacyClientId);
        var clientId = client?.Id ?? 0;
        var blockers = new List<string>();
        var applied = group.After.All(row => row.Row.ApplyStatus == LegacyImportApplyStatuses.Applied) &&
            group.Before.All(row => row.Row.ApplyStatus == LegacyImportApplyStatuses.NotApplicable);
        var matches = MatchLines(group);
        var current = new Dictionary<long, ClientKycPolicy>();
        var incoming = new Dictionary<long, ClientKycPolicy>();

        if (!applied)
        {
            if (!CanApplyRun(run)) blockers.Add("This scan is no longer active.");
            if (client is null || data.Clients.Count(item => item.LegacyClientId == group.LegacyClientId) != 1)
                blockers.Add("The legacy client does not match one KCAS client.");
            if (group.Before.Concat(group.After).Any(item => item.Row.ApplyStatus != LegacyImportApplyStatuses.PendingReview))
                blockers.Add("Some rows were already handled individually. Scan the SQL export again.");
            if (matches.Count != group.Before.Length || matches.Count != group.After.Length)
            {
                var created = group.After.Select(item => Read(item.Values, "date_opened")).Distinct().ToArray();
                var policyOverlap = group.After.Any(after => Normalize(Read(after.Values, "policy_no")) != "" &&
                    group.Before.Any(before => PolicyKey(before) == PolicyKey(after)));
                if (created.Length != 1 || string.IsNullOrWhiteSpace(created[0]) || !policyOverlap)
                    blockers.Add("The source does not establish a rebuilt schedule. Review these rows against the legacy records.");
            }

            foreach (var item in group.Before)
            {
                var policy = data.Policies.SingleOrDefault(candidate => candidate.Id == item.Row.TargetEntityId);
                if (policy is null || policy.ClientId != clientId || policy.LegacyKycId != item.Row.SourceId ||
                    !ValidSourceRow(item) || !SameMappedValues(policy,
                        LegacyKycImportMapper.Map(item.Values, clientId, data.Classes, data.Subclasses, DateTime.UnixEpoch)) ||
                    LegacyImportReconciler.Fingerprint(LegacyImportReconciler.CanonicalizePayload(policy.PayloadJson)) != item.Row.BaselineFingerprint)
                {
                    blockers.Add($"KCAS line {item.Row.SourceId} was edited or no longer matches the scan.");
                    continue;
                }
                if (!matches.ContainsValue(item.Row.SourceId) && data.LinkedPolicyIds.Contains(policy.Id))
                    blockers.Add($"KCAS line {item.Row.SourceId} has a linked recommendation and cannot be archived automatically.");
                current.Add(item.Row.SourceId, policy);
            }

            var beforeTargetIds = group.Before.Select(item => item.Row.TargetEntityId).ToHashSet();
            foreach (var item in group.After)
            {
                if (!ValidSourceRow(item) ||
                    LegacyImportReconciler.Fingerprint(LegacyImportReconciler.CanonicalizePayload(item.Row.IncomingPayloadJson)) != item.Row.IncomingFingerprint)
                {
                    blockers.Add($"Incoming line {item.Row.SourceId} does not match its scanned source.");
                    continue;
                }
                var mapped = LegacyKycImportMapper.Map(item.Values, clientId, data.Classes, data.Subclasses, DateTime.UtcNow);
                if (data.Policies.Any(policy => policy.LegacyKycId == mapped.LegacyKycId ||
                        (policy.ClientId == clientId && !beforeTargetIds.Contains(policy.Id) &&
                         !string.IsNullOrWhiteSpace(mapped.PolicyNumber) && Identity(policy) == Identity(mapped))))
                    blockers.Add($"Incoming line {item.Row.SourceId} may duplicate a KCAS line outside this replacement.");
                incoming.Add(item.Row.SourceId, mapped);
            }
        }

        var stamp = LegacyImportReconciler.Fingerprint(JsonSerializer.Serialize(new
        {
            run.Id, run.SourceSnapshotSha256, group.LegacyClientId,
            Rows = group.Before.Concat(group.After).Select(item => new
                { item.Row.SourceId, item.Row.TargetEntityId, item.Row.BaselineFingerprint, item.Row.IncomingFingerprint, item.Row.ApplyStatus }),
            Matches = matches.OrderBy(pair => pair.Key)
        }));
        var approval = applied ? group.After[0].Row.Differences.FirstOrDefault(item => item.FieldName == "__kyc_schedule__") : null;
        var preview = new LegacyKycSchedulePreview(group.LegacyClientId, clientId,
            client is null ? $"Legacy client {group.LegacyClientId}" : ScheduleClientName(client.DisplayName, client.SurnameOrEntityName),
            client?.KanaanId ?? "",
            group.Before.Select(row => Line(row, matches.Where(pair => pair.Value == row.Row.SourceId).Select(pair => (long?)pair.Key).SingleOrDefault())).ToArray(),
            group.After.Select(row => Line(row, matches.TryGetValue(row.Row.SourceId, out var oldId) ? oldId : null)).ToArray(),
            blockers, stamp, applied, approval?.ReviewedBy, approval?.ReviewedAtUtc, approval?.ReviewReason);
        return new(preview, matches, current, incoming);
    }

    internal static string ScheduleClientName(string displayName, string surname)
    {
        var name = displayName.Trim();
        var family = surname.Trim();
        return family.Length == 0 || name.Equals(family, StringComparison.OrdinalIgnoreCase) ||
            name.EndsWith(" " + family, StringComparison.OrdinalIgnoreCase) ? name : $"{name} {family}".Trim();
    }

    internal static Dictionary<long, long> MatchLines(ScheduleGroup group)
    {
        var before = group.Before.Where(HasNumber).ToLookup(Identity);
        var after = group.After.Where(HasNumber).ToLookup(Identity);
        return after.Where(lines => lines.Count() == 1 && before[lines.Key].Count() == 1)
            .ToDictionary(lines => lines.Single().Row.SourceId, lines => before[lines.Key].Single().Row.SourceId);
    }

    private static object MappedValues(ClientKycPolicy row) => new
    {
        row.LegacyClientId, row.KanaanId, row.LegacyMainClassId, row.MainClassName, row.LegacySubClassId, row.SubClassName,
        row.SubClassExtra, row.Administrator, row.Product, row.PolicyNumber, row.Description, row.Fund, row.Value, row.LifeCover,
        row.DisabilityCover, row.DreadDiseaseCover, row.CompulsoryContributionValue, row.VoluntaryContributionValue, row.Debt,
        row.MonthlyPremium, row.OnceOffPremium, row.MonthlyIncome, row.CapitalAdequacyRatioPercent, row.TaxPercent,
        row.IncludeInCalculations, row.SurrenderOrLiquidate, row.IsRetirementAnnuity, row.IsPreservationFund,
        row.IsRetrenchmentPackage, row.IsQuote, row.ValuationDate, row.OpenedBy, row.UpdatedBy
    };

    private static bool SameMappedValues(ClientKycPolicy current, ClientKycPolicy scanned) =>
        MappedValues(current).Equals(MappedValues(scanned));

    private static LegacyKycScheduleLine Line(ScheduleRow row, long? match) => new(row.Row.SourceId,
        Read(row.Values, "administrator"), Read(row.Values, "product"), Read(row.Values, "policy_no"),
        Read(row.Values, "fund"), Read(row.Values, "description"),
        decimal.TryParse(Read(row.Values, "value"), NumberStyles.Number, CultureInfo.InvariantCulture, out var value) ? value : null, match);

    private static bool HasNumber(ScheduleRow row) => Normalize(Read(row.Values, "policy_no")) != "";
    private static bool ValidSourceRow(ScheduleRow row) => ReadId(row.Values, "id") == row.Row.SourceId && row.Row.SourceId > 0;
    private static (string, string) PolicyKey(ScheduleRow row) =>
        (Normalize(Read(row.Values, "administrator")), Normalize(Read(row.Values, "policy_no")));
    private static LineIdentity Identity(ScheduleRow row) => new(
        Normalize(Read(row.Values, "administrator")), Normalize(Read(row.Values, "policy_no")), Normalize(Read(row.Values, "product")),
        ReadId(row.Values, "main_class"), ReadId(row.Values, "sub_class"), Normalize(Read(row.Values, "sc_extra")),
        Normalize(Read(row.Values, "fund")), Normalize(Read(row.Values, "description")));
    private static LineIdentity Identity(ClientKycPolicy row) => new(
        Normalize(row.Administrator), Normalize(row.PolicyNumber), Normalize(row.Product), row.LegacyMainClassId,
        row.LegacySubClassId, Normalize(row.SubClassExtra), Normalize(row.Fund), Normalize(row.Description));
    private static string Normalize(string? value) => value?.Trim().ToUpperInvariant() ?? "";
    private static string? Read(IReadOnlyDictionary<string, string?> values, string key) => values.GetValueOrDefault(key);
    private static int? ReadId(IReadOnlyDictionary<string, string?> values, string key) =>
        int.TryParse(Read(values, key), NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) ? id : null;
    private static Dictionary<string, string?> ReadPayload(string? json) =>
        JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json ?? "{}")?.ToDictionary(
            pair => pair.Key, pair => pair.Value.ValueKind == JsonValueKind.Null ? null : pair.Value.ToString(),
            StringComparer.OrdinalIgnoreCase) ?? [];

    internal sealed record ScheduleRow(LegacyImportRowState Row, IReadOnlyDictionary<string, string?> Values);
    internal sealed record ScheduleGroup(int LegacyClientId, ScheduleRow[] Before, ScheduleRow[] After);
    private sealed record LineIdentity(string Administrator, string PolicyNumber, string Product, int? MainClass, int? SubClass,
        string Extra, string Fund, string Description);
    private sealed record ScheduleData(List<Client> Clients, List<ClientKycPolicy> Policies, HashSet<int> LinkedPolicyIds,
        Dictionary<int, string> Classes, Dictionary<int, string> Subclasses);
    private sealed record SchedulePlan(LegacyKycSchedulePreview Preview, Dictionary<long, long> Matches,
        Dictionary<long, ClientKycPolicy> Current, Dictionary<long, ClientKycPolicy> Incoming);
}
