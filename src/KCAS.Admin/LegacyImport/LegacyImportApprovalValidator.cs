using KCAS.Admin.Data;

namespace KCAS.Admin.LegacyImport;

public static class LegacyImportApprovalValidator
{
    public static readonly IReadOnlySet<string> ReviewOnlySourceTables = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "tbl_fund"
    };

    public static Dictionary<(string Table, long Id), string> GetApprovedRows(
        LegacyImportRun approvedScan,
        string sourceLabel,
        string sourceSnapshotSha256,
        IReadOnlySet<(string Table, long Id)>? approvedRows = null,
        bool includeReviewOnlyRows = false)
    {
        if (approvedScan.Mode != LegacyImportModes.Scan || approvedScan.CompletedAtUtc is null ||
            approvedScan.Status is not (LegacyImportRunStatuses.Completed or LegacyImportRunStatuses.AwaitingReview))
        {
            throw new InvalidOperationException($"Approved scan run '{approvedScan.Id}' is not a completed scan.");
        }
        if (!string.Equals(approvedScan.SourceSnapshotSha256, sourceSnapshotSha256, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(approvedScan.SourceLabel, sourceLabel, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Approved scan provenance does not match the staged source database and snapshot SHA-256.");
        }

        var groupedKycIds = LegacyKycScheduleReconciliation.GroupedNewSourceIds(approvedScan.Rows);
        var eligibleRows = approvedScan.Rows
            .Where(row =>
                row.ApplyStatus is LegacyImportApplyStatuses.PendingReview or LegacyImportApplyStatuses.ReadyToApply &&
                (row.Classification == LegacyImportClassifications.New ||
                 row.Classification == LegacyImportClassifications.Changed && row.ApplyStatus == LegacyImportApplyStatuses.ReadyToApply) &&
                (row.SourceTable != LegacyKycScheduleReconciliation.Table || !groupedKycIds.Contains(row.SourceId)) &&
                (includeReviewOnlyRows || !ReviewOnlySourceTables.Contains(row.SourceTable)))
            .ToDictionary(row => (row.SourceTable, row.SourceId), row => row.IncomingFingerprint);

        if (approvedRows is null)
        {
            return eligibleRows;
        }

        var rejectedRows = approvedRows
            .Where(row => !eligibleRows.ContainsKey(row))
            .ToArray();
        if (rejectedRows.Length > 0)
        {
            throw new InvalidOperationException("One or more selected rows are not eligible new rows from the approved scan.");
        }

        return eligibleRows
            .Where(row => approvedRows.Contains(row.Key))
            .ToDictionary(row => row.Key, row => row.Value);
    }

    public static Dictionary<(string Table, long Id), string> GetApprovedNewRows(
        LegacyImportRun approvedScan,
        string sourceLabel,
        string sourceSnapshotSha256,
        IReadOnlySet<(string Table, long Id)>? approvedRows = null,
        bool includeReviewOnlyRows = false)
        => GetApprovedRows(approvedScan, sourceLabel, sourceSnapshotSha256, approvedRows, includeReviewOnlyRows);
}
