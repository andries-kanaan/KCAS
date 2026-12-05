using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;

namespace KCAS.Admin.Data;

public sealed record FeeMandateDocument(string Wrap, string Key, string FileName);

internal static partial class PerformanceFeeMandateDocuments
{
    private static readonly StringComparison PathComparison = OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    internal static IEnumerable<(FeeMandateDocument Document, string Path)> Resolve(
        FeePreparation input, string? clientFolder, string? activeRoot)
    {
        if (string.IsNullOrWhiteSpace(clientFolder) || string.IsNullOrWhiteSpace(activeRoot) ||
            !Path.IsPathFullyQualified(activeRoot)) yield break;
        var folder = OperatingSystem.IsWindows()
            ? ClientReviewTransferService.MapClientFolderToLiveRoot(clientFolder, activeRoot)
            : clientFolder;
        if (folder is null || !Path.IsPathFullyQualified(folder)) yield break;

        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(activeRoot));
        folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        if (!Below(folder, root)) yield break;

        var scopes = input.Wraps.Count == 0 ? [new FeeWrapPreparation { Code = "", Input = input }] : input.Wraps;
        foreach (var scope in scopes)
        {
            var seen = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            foreach (var reference in scope.Input.MandateReference.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            {
                var match = PdfReference().Match(reference);
                if (!match.Success) continue;
                var relative = match.Value.Replace('\\', '/');
                foreach (var prefix in new[] { clientFolder, folder }.Select(x => x.Replace('\\', '/').TrimEnd('/') + "/"))
                    if (relative.StartsWith(prefix, PathComparison)) { relative = relative[prefix.Length..]; break; }
                var parts = relative.Split('/');
                if (parts.Any(x => x.Length == 0 || x.EndsWith('.') || char.IsWhiteSpace(x[^1]) ||
                    x.Any(c => char.IsControl(c) || ":<>|".Contains(c) || Path.GetInvalidFileNameChars().Contains(c)))) continue;
                var path = Path.GetFullPath(Path.Combine(folder, string.Join(Path.DirectorySeparatorChar, parts)));
                if (!Below(path, folder) || !seen.Add(path) || !File.Exists(path) || HasRedirect(path, root)) continue;
                var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(relative)));
                yield return (new(scope.Code, key, parts[^1]), path);
            }
        }
    }

    private static bool Below(string path, string folder) =>
        path.StartsWith(Path.EndsInDirectorySeparator(folder) ? folder : folder + Path.DirectorySeparatorChar, PathComparison)
        && !path.Equals(folder, PathComparison);

    private static bool HasRedirect(string path, string root)
    {
        try
        {
            for (FileSystemInfo? item = new FileInfo(path); item is not null; item = item is FileInfo file ? file.Directory : ((DirectoryInfo)item).Parent)
            {
                if ((item.Attributes & FileAttributes.ReparsePoint) != 0) return true;
                if (item.FullName.Equals(root, PathComparison)) return false;
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return true;
    }

    [GeneratedRegex(@"^.+?\.pdf(?=\s*(?:[,;(]|$))", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PdfReference();
}

public sealed partial class PerformanceFeeService
{
    public async Task<IReadOnlyList<FeeMandateDocument>> MandateDocumentsAsync(int id, ClaimsPrincipal principal) =>
        (await ResolveMandateDocumentsAsync(id, principal)).Select(x => x.Document).ToList();

    public async Task<Stream?> OpenMandateDocumentAsync(int id, string key, ClaimsPrincipal principal)
    {
        var match = (await ResolveMandateDocumentsAsync(id, principal))
            .FirstOrDefault(x => string.Equals(x.Document.Key, key, StringComparison.Ordinal));
        if (match.Path is null) return null;
        try { return File.OpenRead(match.Path); }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    private async Task<List<(FeeMandateDocument Document, string Path)>> ResolveMandateDocumentsAsync(int id, ClaimsPrincipal principal)
    {
        await using var db = await factory.CreateDbContextAsync();
        var actor = await Actor(db, principal, false);
        if (!await CanReviewFeeChecks(db, actor))
            throw new UnauthorizedAccessException("An authorised KI or Compliance officer can open the signed mandate.");
        var row = await Row(db, id, actor);
        var root = await db.ClientEvidenceScanRoots.AsNoTracking().Where(x => x.IsActive)
            .OrderByDescending(x => x.Id).Select(x => x.RootPath).FirstOrDefaultAsync();
        return PerformanceFeeMandateDocuments.Resolve(FeeJson.Read<FeePreparation>(row.PreparationJson),
            row.Account.Client.ClientFolder, root).ToList();
    }
}
