using System.ComponentModel.DataAnnotations;
using System.Security.Claims;

namespace KCAS.Admin.Data;

public sealed partial class PerformanceFeeService
{
    private const string AutomaticConventionNote = "KCAS matched the recorded mandate terms and coverage to the KI-adopted calculation convention and VAT treatment.";

    // Only statement preparation or a refresh checked against the preserved ledger may resolve scope-entry reviews automatically.
    internal static void ApplyAutomaticConvention(FeePreparation input, FeeSharedPolicy? policy)
    {
        if (policy?.ApprovedAtUtc is not null)
        {
            foreach (var scope in PolicyScopes(input).Where(x => !x.UseSharedPolicy && !x.MethodMatchesMandate && PolicyEligible(x) &&
                x.From < x.To && x.To <= Today &&
                (x.VatPercent is null || x.VatPercent == policy.VatPercent)))
                scope.UseSharedPolicy = scope.SharedPolicyAppliedAutomatically = true;
        }
        ApplySharedPolicy(input, policy);
        foreach (var scope in PolicyScopes(input))
        {
            scope.AutomationNotes.Remove(AutomaticConventionNote);
            if (scope.SharedPolicyAppliedAutomatically && scope.MethodMatchesMandate)
                scope.AutomationNotes.Add(AutomaticConventionNote);
        }
    }

    internal static void ApplyAutomaticScopeEntryReviews(FeePreparation input, FeeStatementLedger ledger, DateTime now)
    {
        var entries = ledger.History.FeeScopeEntries.ToDictionary(FeeStatementScopeEntries.ReviewKey, StringComparer.Ordinal);
        foreach (var point in input.ReviewPoints.Where(p => p.AutomaticSourceFingerprint is not null || !p.Resolved))
        {
            if (input.StatementHistory?.SourceFingerprint != ledger.History.SourceFingerprint ||
                !entries.TryGetValue(point.Key, out var entry) ||
                input.Wraps.SingleOrDefault(w => w.Code == entry.Wrap)?.Input is not { } child ||
                child.SharedPolicy is not { ApprovedAtUtc: not null } || !child.UseSharedPolicy ||
                !child.MethodMatchesMandate || !PolicyEligible(child) ||
                !FeeStatementScopeEntries.HasEvidencedSeparateBasis(ledger, entry, child))
            {
                if (point.AutomaticSourceFingerprint is not null) point.ClearResolution();
                continue;
            }

            if (point.AutomaticSourceFingerprint == ledger.History.SourceFingerprint && point.Resolved) continue;
            point.AutomaticSourceFingerprint = ledger.History.SourceFingerprint;
            point.ResolvedBy = "KCAS"; point.ResolvedAtUtc = now;
            point.ResolutionReference = FormattableString.Invariant(
                $"Verified separate {entry.Wrap} entry of R{entry.Amount:N2} on {entry.Date:yyyy-MM-dd} from zero units and an exactly matched exit outside this fee scope. The adopted convention applies to the receiving wrap only; this does not settle a prior fee or reset the source holding's high-water mark. {entry.Reference}");
        }
    }

    public async Task<bool> RefreshAutomaticFeeChecksAsync(int id, string version, ClaimsPrincipal principal)
    {
        await using var db = await factory.CreateDbContextAsync();
        var actor = await Actor(db, principal, true);
        var row = await Row(db, id, actor);
        var (claim, input) = ReviewDraft(row, version);
        if (input.StatementHistory is null)
            throw new ValidationException("Prepare this draft from preserved administrator statements before running automatic checks.");
        if (input.AccountDependencies.Count > 0)
            throw new ValidationException("Prepare the connected accounts together to refresh their automatic checks.");
        var ledger = await Ledger(db, row);
        if (input.StatementHistory.SourceFingerprint != ledger.History.SourceFingerprint)
            throw new ValidationException("Statement history changed. Prepare the account again before refreshing the checks.");

        var before = FeeJson.Write(input);
        ApplyStatementBackedChecks(input, ledger, await SharedPolicy(db));
        if (FeeJson.Write(input) == before) return false;
        SaveReviewDecision(row, claim, input, actor, "AutomaticFeeChecksRefreshed",
            "Checked recorded mandate terms against the adopted policy and separately reconciled receiving-wrap entries against preserved statement rows. Other approval requirements remain.", "", "KCAS");
        await db.SaveChangesAsync();
        return true;
    }

    private static void ApplyStatementBackedChecks(FeePreparation input, FeeStatementLedger ledger, FeeSharedPolicy? policy)
    {
        ApplyAutomaticConvention(input, policy);
        ApplyAutomaticScopeEntryReviews(input, ledger, DateTime.UtcNow);
    }
}
