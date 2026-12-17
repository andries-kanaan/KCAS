using System.Text.Json;
using KCAS.Admin.Data;
using Microsoft.EntityFrameworkCore;

namespace KCAS.Admin.LegacyImport;

internal static class LegacyFundValuationOwnership
{
    // KCAS allocates negative IDs. A provider statement can also replace a previously imported row.
    internal static bool IsLocal(long id, string? payload)
    {
        if (id < 0) return true;
        if (payload is null || !payload.Contains("ManualProviderStatement", StringComparison.Ordinal)) return false;
        try
        {
            using var document = JsonDocument.Parse(payload);
            return document.RootElement.ValueKind == JsonValueKind.Object &&
                   document.RootElement.TryGetProperty("source", out var source) &&
                   source.ValueKind == JsonValueKind.String && source.ValueEquals("ManualProviderStatement");
        }
        catch (JsonException)
        {
            // Do not discard a potentially manual valuation with damaged provenance.
            return true;
        }
    }

    internal static bool IsProtectedRow(LegacyImportRowState row) =>
        row.SourceTable == "tbl_fund" &&
        row.Classification is LegacyImportClassifications.MissingFromSource or LegacyImportClassifications.Changed &&
        IsLocal(row.SourceId, row.BaselinePayloadJson);

    internal static async Task<int[]> ManualIdsAsync(ApplicationDbContext db, CancellationToken cancellationToken)
    {
        var candidates = await db.ClientFundValuations.AsNoTracking()
            .Where(v => v.LegacyFundId < 0 || v.PayloadJson.Contains("ManualProviderStatement"))
            .Select(v => new { v.LegacyFundId, v.PayloadJson }).ToListAsync(cancellationToken);
        return candidates.Where(v => IsLocal(v.LegacyFundId, v.PayloadJson)).Select(v => v.LegacyFundId).ToArray();
    }

    // Older scans may have counted a local valuation as missing. Keep their audit records intact.
    internal static async Task<int> RefreshCountAsync(ApplicationDbContext db, long runId,
        CancellationToken cancellationToken = default)
    {
        var candidates = await db.LegacyImportRowStates.AsNoTracking()
            .Where(row => row.LegacyImportRunId == runId && row.SourceTable == "tbl_fund")
            .Where(row => row.Classification == LegacyImportClassifications.New ||
                          row.Classification == LegacyImportClassifications.Changed ||
                          row.Classification == LegacyImportClassifications.MissingFromSource)
            .Select(row => new { row.SourceId, row.BaselinePayloadJson }).ToListAsync(cancellationToken);
        return candidates.Count(row => !IsLocal(row.SourceId, row.BaselinePayloadJson));
    }
}
