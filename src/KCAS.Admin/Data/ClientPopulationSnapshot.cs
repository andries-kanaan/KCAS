using System.Data;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using Microsoft.EntityFrameworkCore;

namespace KCAS.Admin.Data;

public sealed class ClientPopulationSnapshot(ApplicationDbContext db, TimeProvider clock)
{
    public async Task<(byte[] Contents, string FileName)> ExportAsync(string host, CancellationToken token)
    {
        var capturedAt = clock.GetUtcNow();
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
        var rows = await db.Clients.AsNoTracking().OrderBy(c => c.Id)
            .Select(c => new Row(c.Id, c.KanaanId, c.ClientCategory, c.LifecycleStatus,
                c.ExcludeFromComplianceLists, c.RequiresClientAcceptance, c.DuplicateOfClientId,
                c.LifecycleReviewedAtUtc, c.LifecycleReviewedBy,
                c.RiskAssessments.Any(a => a.Status == ClientRiskAssessmentStatuses.Finalised ||
                    a.Status == ClientRiskAssessmentStatuses.Approved),
                c.FundValuations.Any(v => v.AmountZar != null)
                    ? c.FundValuations.Sum(v => v.AmountZar) : null,
                db.ClientCodexReviewRequests.Any(r => r.ClientId == c.Id && r.Status == "AwaitingCodex"),
                db.ClientOnboardingProfiles.Any(p => p.ClientId == c.Id)))
            .ToListAsync(token);
        var decisions = await db.ClientAcceptanceDecisions.AsNoTracking()
            .OrderByDescending(d => d.DecidedAtUtc).ThenByDescending(d => d.Id)
            .Select(d => new Decision(d.ClientId, d.Id, d.Decision, d.DecidedAtUtc, d.ImportSourceReference != null))
            .ToListAsync(token);
        var dates = await db.ClientFundValuations.AsNoTracking()
            .Where(v => v.AmountZar != null && v.ValuationDate != null)
            .GroupBy(_ => 1).Select(g => new { First = g.Min(v => v.ValuationDate), Last = g.Max(v => v.ValuationDate) })
            .SingleOrDefaultAsync(token);
        await transaction.CommitAsync(token);

        return (BuildArchive(rows, decisions, capturedAt, host, dates?.First, dates?.Last),
            $"KCAS-client-population-{capturedAt:yyyyMMdd-HHmmss}-UTC.zip");
    }

    internal static byte[] BuildArchive(IReadOnlyList<Row> rows, IEnumerable<Decision> orderedDecisions,
        DateTimeOffset capturedAt, string host, DateOnly? oldestValuation, DateOnly? latestValuation)
    {
        var decisions = orderedDecisions.GroupBy(d => d.ClientId).ToDictionary(g => g.Key, g => g.First());
        using var output = new MemoryStream();
        using (var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            using (var summary = Open(archive, "01-population-summary.csv"))
            {
                Write(summary, "Captured at (UTC)", capturedAt.ToString("O", CultureInfo.InvariantCulture));
                Write(summary, "KCAS host", host);
                Write(summary, "Dated ZAR valuations from", IsoDate(oldestValuation), "to", IsoDate(latestValuation));
                summary.WriteLine();
                Write(summary, "Population", "Client records", "Natural-person records", "Natural persons (%)",
                    "Finalised or approved risk assessment", "Without finalised or approved risk assessment", "Hidden from non-admin lists");
                WriteGroup("All client records", rows);
                WriteGroup("Lifecycle: Current", rows.Where(r => r.Lifecycle == ClientLifecycleStatuses.Current));
                WriteGroup("Lifecycle: Prospect", rows.Where(r => r.Lifecycle == ClientLifecycleStatuses.Prospect));
                WriteGroup("Lifecycle: Inactive (continuing relationship)", rows.Where(r => r.Lifecycle == ClientLifecycleStatuses.Inactive));
                WriteGroup("Positive recorded ZAR value", rows.Where(r => r.RecordedZar > 0));
                WriteGroup("Positive value, visible to non-admins", rows.Where(r => r.RecordedZar > 0 && !r.Hidden));
                WriteGroup("Positive value, hidden from non-admins", rows.Where(r => r.RecordedZar > 0 && r.Hidden));
                WriteGroup("Acceptance required, no decision on file", rows.Where(r => r.RequiresAcceptance && !decisions.ContainsKey(r.Id)));
                summary.WriteLine();
                Write(summary, "Recorded lifecycle", "Client category", "Positive ZAR", "Zero ZAR", "Negative ZAR", "ZAR not recorded", "Total");
                foreach (var g in rows.GroupBy(r => (r.Lifecycle, r.Category))
                    .OrderBy(g => g.Key.Lifecycle, StringComparer.Ordinal).ThenBy(g => g.Key.Category, StringComparer.Ordinal))
                {
                    Write(summary, g.Key.Lifecycle, g.Key.Category, Count(g.Count(r => r.RecordedZar > 0)),
                        Count(g.Count(r => r.RecordedZar == 0)), Count(g.Count(r => r.RecordedZar < 0)),
                        Count(g.Count(r => !r.RecordedZar.HasValue)), Count(g.Count()));
                }

                void WriteGroup(string label, IEnumerable<Row> population)
                {
                    var items = population.ToArray();
                    var natural = items.Count(r => r.Category == ClientCategories.NaturalPerson);
                    var reviewed = items.Count(r => r.Finalised);
                    Write(summary, label, Count(items.Length), Count(natural),
                        items.Length == 0 ? null : (100m * natural / items.Length).ToString("0.0", CultureInfo.InvariantCulture),
                        Count(reviewed), Count(items.Length - reviewed), Count(items.Count(r => r.Hidden)));
                }
            }
            using (var register = Open(archive, "02-client-reference-register-restricted.csv"))
            {
                Write(register, "KCAS client ID", "Kanaan ID", "Client category", "Recorded lifecycle", "ZAR value band",
                    "Hidden from non-admins", "Canonical KCAS ID", "Finalised or approved assessment on file",
                    "Lifecycle review date (UTC)", "Lifecycle reviewer", "Acceptance required",
                    "Onboarding preparation on file", "Awaiting Codex review", "Latest recorded KI decision",
                    "Decision date (UTC)", "Decision record ID", "Decision provenance",
                    "Compliance review path", "Lifecycle verification path", "Client acceptance path");
                foreach (var r in rows)
                {
                    var d = decisions.GetValueOrDefault(r.Id);
                    Write(register, Count(r.Id), r.KanaanId, r.Category, r.Lifecycle,
                        r.RecordedZar switch { > 0 => "Positive", < 0 => "Negative", 0 => "Zero", _ => "Not recorded" },
                        YesNo(r.Hidden), r.CanonicalId?.ToString(CultureInfo.InvariantCulture), YesNo(r.Finalised),
                        Utc(r.ReviewedAt), r.ReviewedBy, YesNo(r.RequiresAcceptance), YesNo(r.HasPreparation), YesNo(r.AwaitingCodex),
                        d?.RecordedDecision, Utc(d?.DecidedAt), d?.Id.ToString(CultureInfo.InvariantCulture),
                        d is null ? null : d.Imported ? "Imported source history" : "This instance",
                        $"/clients/{r.Id}/compliance-review", $"/clients/{r.Id}/verification", $"/clients/{r.Id}/onboarding");
                }
            }
            using var guide = Open(archive, "03-scope-and-sampling.txt");
            guide.Write("""
                KCAS client population snapshot

                Scope: all stored client records in this instance, irrespective of list visibility. The summary uses record counts, not unique people or families. Run the download on the live KCAS instance for live evidence. Keep the original dated ZIP. The reference register is restricted; use the aggregate summary for wider circulation.

                BRA basis: Current is the recorded lifecycle classification. Positive value means the sum of stored AmountZar fund valuations per client is above zero, as in the BRA snapshot. This is not a fresh FX conversion, a deduplicated family total, or proof of an active mandate. Current and positive value overlap; do not add them. Zero, missing value and hidden records are not treated as terminated or excluded. A recorded Closed or Historical status is not itself evidence of termination.

                Acceptance: the reference register reports stored workflow flags and the latest recorded decision, including whether it was imported. It does not certify that a decision is still valid for the current scope. Confirm on Client acceptance before using a decision as evidence.

                Representative examples: use the reference register to find one genuine prospect awaiting acceptance, one current relationship, one inactive but continuing relationship, and one genuinely ended relationship, where available. Use the paths on the same KCAS instance. For a prospect, check Client acceptance. For the other examples, check Compliance review and Lifecycle classification on the verification page for the recorded reason, reviewer and date. Identify continuing or ended mandates from supporting records, not from a balance or a status alone. For an ended relationship, retain the actual termination or adviser-removal evidence. Keep underlying documents in their restricted locations and record only the references needed for the inspection.

                This is a read-only snapshot. It does not change lifecycle classifications, approve clients, or establish screening coverage.
                """);
        }
        return output.ToArray();
    }

    private static StreamWriter Open(ZipArchive archive, string name) =>
        new(archive.CreateEntry(name).Open(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true)) { NewLine = "\r\n" };

    private static void Write(StreamWriter output, params string?[] cells) => output.WriteLine(string.Join(",", cells.Select(Csv)));

    private static string Csv(string? value)
    {
        var text = value ?? "";
        // Quoting alone does not prevent spreadsheet formula execution.
        if (text.TrimStart().FirstOrDefault() is '=' or '+' or '-' or '@')
            text = "'" + text;
        return "\"" + text.Replace("\"", "\"\"") + "\"";
    }

    private static string Count(int count) => count.ToString(CultureInfo.InvariantCulture);
    private static string YesNo(bool value) => value ? "Yes" : "No";
    private static string? Utc(DateTime? date) => date?.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
    private static string? IsoDate(DateOnly? date) => date?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    internal sealed record Row(int Id, string? KanaanId, string Category, string Lifecycle, bool Hidden,
        bool RequiresAcceptance, int? CanonicalId, DateTime? ReviewedAt, string? ReviewedBy,
        bool Finalised, decimal? RecordedZar, bool AwaitingCodex, bool HasPreparation);
    internal sealed record Decision(int ClientId, int Id, string RecordedDecision, DateTime DecidedAt, bool Imported);
}
