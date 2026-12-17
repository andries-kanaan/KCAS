using KCAS.Admin.Data;
using Microsoft.EntityFrameworkCore;

namespace KCAS.Admin.LegacyImport;

internal static class LegacyClientFolderResolver
{
    internal static Task<string?> LoadRootAsync(ApplicationDbContext db, CancellationToken cancellationToken = default) =>
        db.ClientEvidenceScanRoots.AsNoTracking().Where(root => root.IsActive)
            .OrderByDescending(root => root.Id).Select(root => root.RootPath)
            .FirstOrDefaultAsync(cancellationToken);

    internal static async Task<string?> ResolveAsync(ApplicationDbContext db, Client? current,
        string? incoming, string? root, CancellationToken cancellationToken = default)
    {
        var existing = current?.ClientFolder;
        if (string.IsNullOrWhiteSpace(root) || IsProtected(existing, root))
            return existing;

        var paths = current is null ? Array.Empty<string?>() : await db.ClientEvidenceItems.AsNoTracking()
            .Where(item => item.ClientId == current.Id && item.SupersededByClientEvidenceItemId == null &&
                           item.Status == ClientEvidenceStatuses.Verified &&
                           item.OwnershipStatus == ClientEvidenceOwnershipStatuses.Confirmed &&
                           item.SourcePath != null)
            .Select(item => item.SourcePath).Distinct().ToArrayAsync(cancellationToken);
        return Resolve(existing, incoming, root, paths, Directory.Exists);
    }

    private static bool IsProtected(string? existing, string root)
    {
        if (string.IsNullOrWhiteSpace(existing)) return false;
        // Keep KCAS selections, including custom folders outside the known legacy roots.
        var mapped = ClientReviewTransferService.MapClientFolderToLiveRoot(existing, root);
        return mapped is null || mapped.Equals(existing.Trim().Replace('/', '\\').TrimEnd('\\'),
            StringComparison.OrdinalIgnoreCase);
    }

    internal static string? Resolve(string? existing, string? incoming, string root,
        IEnumerable<string?> verifiedPaths, Func<string, bool> directoryExists)
    {
        if (IsProtected(existing, root)) return existing;
        var normalizedRoot = root.Trim().Replace('/', '\\').TrimEnd('\\');
        var evidenceFolder = ClientReviewTransferService.InferClientFolderFromEvidence(verifiedPaths, root);
        var candidate = evidenceFolder ?? ClientReviewTransferService.MapClientFolderToLiveRoot(
            string.IsNullOrWhiteSpace(existing) ? incoming : existing, root);
        if (candidate is null || candidate.Equals(normalizedRoot, StringComparison.OrdinalIgnoreCase) ||
            candidate[(normalizedRoot.Length + 1)..].IndexOfAny([':', '*', '?', '"', '<', '>', '|']) >= 0)
            return existing;

        // Only probe the mapped server directory, never a path supplied directly by the SQL file.
        return directoryExists(candidate) ? candidate : existing;
    }
}
