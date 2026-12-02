using System.Net;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using KCAS.Admin.Data;
using KCAS.Admin.LegacyImport;
using KCAS.Admin.Security;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace KCAS.Admin.Tests;

public sealed class LegacyKycScheduleMatcherTests
{
    [Theory]
    [InlineData("Jane Marie", "Example", "Jane Marie Example")]
    [InlineData("Jane Marie Example", "Example", "Jane Marie Example")]
    public void Uses_surname_in_review_labels_without_repeating_it(string displayName, string surname, string expected)
        => Assert.Equal(expected, LegacyKycScheduleReconciliation.ScheduleClientName(displayName, surname));

    [Fact]
    public void Groups_by_legacy_client_and_only_matches_unique_holding_lines()
    {
        var rows = new[]
        {
            Missing(1, 11, 91, "Equity", 50), Missing(2, 11, 92, "Cash", 6), Missing(3, 11, 93, "Cash", 8),
            New(4, 11, "Equity", 55), New(5, 11, "Cash", 7), New(6, 11, "Cash", 9),
            New(7, 12, "Equity", 100)
        };

        var group = Assert.Single(LegacyKycScheduleReconciliation.FindGroups(rows));
        Assert.Equal(11, group.LegacyClientId);
        Assert.Equal(new KeyValuePair<long, long>(4, 1), Assert.Single(LegacyKycScheduleReconciliation.MatchLines(group)));
        Assert.Equal(new long[] { 4, 5, 6 }, LegacyKycScheduleReconciliation.GroupedNewSourceIds(rows).Order());
    }

    [Fact]
    public void Excludes_group_from_bulk_and_individual_legacy_row_approval()
    {
        var run = Scan();
        run.Rows.Add(Missing(1, 11, 91, "Equity", 50));
        run.Rows.Add(New(2, 11, "Equity", 55));
        run.Rows.Add(New(3, 12, "Equity", 100));
        var approved = LegacyImportApprovalValidator.GetApprovedRows(run, run.SourceLabel, run.SourceSnapshotSha256);
        Assert.Equal(("tbl_kyc", 3L), Assert.Single(approved).Key);
        Assert.Throws<InvalidOperationException>(() => LegacyImportApprovalValidator.GetApprovedRows(
            run, run.SourceLabel, run.SourceSnapshotSha256, new HashSet<(string, long)> { ("tbl_kyc", 2) }));
    }

    internal static LegacyImportRun Scan() => new()
    {
        SourceLabel = "kcas_legacy_stage_0123456789ab", SourceSnapshotSha256 = new string('a', 64),
        CompletedAtUtc = DateTime.UtcNow, Status = LegacyImportRunStatuses.AwaitingReview
    };

    internal static LegacyImportRowState Missing(int id, int legacyClient, int target, string fund, decimal value) =>
        LegacyImportReconciler.Missing(0, "tbl_kyc", id, JsonSerializer.Serialize(Payload(id, legacyClient, fund, value)),
            nameof(ClientKycPolicy), target);

    internal static LegacyImportRowState New(int id, int legacyClient, string fund, decimal value) =>
        LegacyImportReconciler.Compare(0, "tbl_kyc", id, JsonSerializer.Serialize(Payload(id, legacyClient, fund, value)), null);

    internal static Dictionary<string, string?> Payload(int id, int legacyClient, string fund, decimal value) => new()
    {
        ["id"] = id.ToString(System.Globalization.CultureInfo.InvariantCulture),
        ["client_id"] = legacyClient.ToString(System.Globalization.CultureInfo.InvariantCulture),
        ["administrator"] = "Test Administrator", ["product"] = "Test Product",
        ["policy_no"] = "TEST-ACCOUNT", ["fund"] = fund,
        ["value"] = value.ToString(System.Globalization.CultureInfo.InvariantCulture),
        ["date_opened"] = "2026-09-22 10:00:00"
    };
}

[Collection(KcasTestCollection.Name)]
public sealed class LegacyKycScheduleReconciliationTests(KcasWebApplicationFactory factory)
{
    [Fact]
    public async Task Approval_preserves_matches_and_audit_history_and_rejects_local_changes()
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var legacyClient = Random.Shared.Next(20_000_000, 25_000_000);
        var first = legacyClient * 10;
        var client = new Client { LegacyClientId = legacyClient, DisplayName = "Synthetic KYC schedule" };
        db.Clients.Add(client);
        await db.SaveChangesAsync();

        var equity = Policy(first, "Equity", 50);
        var obsolete = Policy(first + 1, "Obsolete", 10);
        var untouched = Policy(first + 3, "Manual line", 100);
        db.AddRange(equity, obsolete, untouched);
        var run = LegacyKycScheduleMatcherTests.Scan();
        db.Add(run);
        await db.SaveChangesAsync();

        run.Rows.Add(LegacyKycScheduleMatcherTests.Missing(first, legacyClient, equity.Id, "Equity", 50));
        run.Rows.Add(LegacyKycScheduleMatcherTests.Missing(first + 1, legacyClient, obsolete.Id, "Obsolete", 10));
        run.Rows.Add(LegacyKycScheduleMatcherTests.New(first + 4, legacyClient, "Equity", 65));
        run.Rows.Add(LegacyKycScheduleMatcherTests.New(first + 5, legacyClient, "Cash", 20));
        var recommendation = new ClientKycRecommendation { ClientId = client.Id, ClientKycPolicyId = equity.Id };
        db.Add(recommendation);
        await db.SaveChangesAsync();

        try
        {
            var preview = await Preview();
            Assert.Empty(preview.Blockers);
            Assert.Equal((long)first, Assert.Single(preview.Incoming, item => item.MatchedSourceId.HasValue).MatchedSourceId);

            equity.Value = 51;
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
            Assert.Contains((await Preview()).Blockers, item => item.Contains("edited", StringComparison.Ordinal));
            await Assert.ThrowsAsync<InvalidOperationException>(() => Apply(preview.Stamp));
            Assert.Equal(3, await db.ClientKycPolicies.CountAsync(item => item.ClientId == client.Id));

            var restored = await db.ClientKycPolicies.SingleAsync(item => item.Id == equity.Id);
            restored.Value = 50;
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();

            var unmatchedRecommendation = new ClientKycRecommendation { ClientId = client.Id, ClientKycPolicyId = obsolete.Id };
            db.Add(unmatchedRecommendation);
            await db.SaveChangesAsync();
            Assert.Contains((await Preview()).Blockers, item => item.Contains("linked recommendation", StringComparison.Ordinal));
            await Assert.ThrowsAsync<InvalidOperationException>(() => Apply(preview.Stamp));
            db.Remove(unmatchedRecommendation);
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();

            await Apply(preview.Stamp);
            db.ChangeTracker.Clear();
            var appliedPolicies = await db.ClientKycPolicies.AsNoTracking().Where(item => item.ClientId == client.Id).ToListAsync();
            Assert.Equal(3, appliedPolicies.Count);
            Assert.Equal(65m, Assert.Single(appliedPolicies, item => item.Id == equity.Id && item.LegacyKycId == first + 4).Value);
            Assert.Contains(appliedPolicies, item => item.LegacyKycId == first + 5 && item.Value == 20);
            Assert.Contains(appliedPolicies, item => item.Id == untouched.Id && item.Value == 100);
            Assert.DoesNotContain(appliedPolicies, item => item.Id == obsolete.Id);
            Assert.Equal(equity.Id, await db.ClientKycRecommendations.Where(item => item.Id == recommendation.Id)
                .Select(item => item.ClientKycPolicyId).SingleAsync());
            var archive = await db.LegacyImportDifferences.AsNoTracking().SingleAsync(item =>
                item.LegacyImportRowState.LegacyImportRunId == run.Id && item.LegacyImportRowState.SourceId == first + 1);
            Assert.Equal("Archived from current KYC schedule", archive.ResolvedValue);
            Assert.Equal("Test reviewer", archive.ReviewedBy);
            Assert.Contains("Obsolete", archive.BaselineValue);
            var approved = await Preview();
            Assert.True(approved.Applied);
            Assert.Equal("Test reviewer", approved.ApprovedBy);
            await Assert.ThrowsAsync<InvalidOperationException>(() => Apply(preview.Stamp));
        }
        finally
        {
            db.ChangeTracker.Clear();
            await db.LegacySourceSnapshots.Where(item => item.SourceTable == "tbl_kyc" && item.SourceId >= first && item.SourceId <= first + 5)
                .ExecuteDeleteAsync();
            await db.LegacyImportRuns.Where(item => item.Id == run.Id).ExecuteDeleteAsync();
            await db.Clients.Where(item => item.Id == client.Id).ExecuteDeleteAsync();
        }

        ClientKycPolicy Policy(int id, string fund, decimal value) =>
            LegacyKycImportMapper.Map(LegacyKycScheduleMatcherTests.Payload(id, legacyClient, fund, value), client.Id,
                new Dictionary<int, string>(), new Dictionary<int, string>(), DateTime.UtcNow);
        async Task<LegacyKycSchedulePreview> Preview()
        {
            var scanned = await db.LegacyImportRuns.AsNoTracking().SingleAsync(item => item.Id == run.Id);
            var grouped = LegacyKycScheduleReconciliation.FindGroups(
                await LegacyKycScheduleReconciliation.Candidates(db, run.Id).AsNoTracking().Include(row => row.Differences).ToListAsync());
            return Assert.Single(await LegacyKycScheduleReconciliation.PreviewAsync(db, scanned, grouped, CancellationToken.None));
        }
        Task Apply(string stamp) => LegacyKycScheduleReconciliation.ApplyAsync(db, run.Id, legacyClient, stamp,
            "Test reviewer", "Reviewed source schedule", CancellationToken.None);
    }

    [Fact]
    public async Task Batch_uses_one_backup_and_reports_selected_schedules_independently()
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var seed = Random.Shared.Next(26_000_000, 29_000_000);
        var clients = Enumerable.Range(0, 4)
            .Select(i => new Client { LegacyClientId = seed + i, DisplayName = $"Synthetic client {i + 1}" }).ToArray();
        var run = LegacyKycScheduleMatcherTests.Scan();
        db.AddRange(clients);
        db.Add(run);
        await db.SaveChangesAsync();

        var low = seed * 10;
        for (var i = 0; i < clients.Length; i++)
        {
            var client = clients[i];
            var sourceId = low + 2 * i;
            var old = LegacyKycImportMapper.Map(
                LegacyKycScheduleMatcherTests.Payload(sourceId, client.LegacyClientId!.Value, "Equity", 50), client.Id,
                new Dictionary<int, string>(), new Dictionary<int, string>(), DateTime.UtcNow);
            db.Add(old);
            await db.SaveChangesAsync();
            run.Rows.Add(LegacyKycScheduleMatcherTests.Missing(sourceId, client.LegacyClientId.Value, old.Id, "Equity", 50));
            run.Rows.Add(LegacyKycScheduleMatcherTests.New(sourceId + 1, client.LegacyClientId.Value, "Equity", 65));
        }
        await db.SaveChangesAsync();
        var groups = LegacyKycScheduleReconciliation.FindGroups(run.Rows);
        var previews = await LegacyKycScheduleReconciliation.PreviewAsync(db, run, groups, CancellationToken.None);

        try
        {
            Assert.Equal(4, previews.Count);
            using var app = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
                services.AddAuthentication(options =>
                {
                    options.DefaultAuthenticateScheme = "KycApprovalTest";
                    options.DefaultChallengeScheme = "KycApprovalTest";
                    options.DefaultForbidScheme = "KycApprovalTest";
                }).AddScheme<AuthenticationSchemeOptions, KycApprovalTestAuthentication>("KycApprovalTest", _ => { })));
            using var browser = app.CreateClient(new() { AllowAutoRedirect = false });
            var pageUrl = $"/imports/{run.Id}";
            var approveUrl = $"{pageUrl}/kyc-schedules/approve";
            var html = await browser.GetStringAsync(pageUrl);
            Assert.Contains($"action=\"{approveUrl}\"", html);
            Assert.Contains("Approve selected schedules", html);
            Assert.Equal(4, Regex.Matches(html, "name=\"selectedClientIds\"").Count);
            var token = Regex.Match(html, "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"");
            Assert.True(token.Success);
            browser.DefaultRequestHeaders.Add("X-Kyc-Test-ReadOnly", "true");
            using var forbidden = await browser.PostAsync(approveUrl, new FormUrlEncodedContent([]));
            Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
            browser.DefaultRequestHeaders.Remove("X-Kyc-Test-ReadOnly");
            using var csrf = await browser.PostAsync(approveUrl, new FormUrlEncodedContent([]));
            Assert.Equal(HttpStatusCode.BadRequest, csrf.StatusCode);
            Assert.Contains("Reload the import scan", await csrf.Content.ReadAsStringAsync());
            using var missingReason = await browser.PostAsync(approveUrl, new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["__RequestVerificationToken"] = WebUtility.HtmlDecode(token.Groups[1].Value),
                ["selectedClientIds"] = previews[0].LegacyClientId.ToString(),
                [$"stamp_{previews[0].LegacyClientId}"] = previews[0].Stamp
            }));
            Assert.Equal(HttpStatusCode.BadRequest, missingReason.StatusCode);
            Assert.Contains("Enter a review reason", await missingReason.Content.ReadAsStringAsync());
            using var unknownJob = await browser.GetAsync($"{pageUrl}/kyc-schedules/jobs/{Guid.NewGuid():D}");
            Assert.Equal(HttpStatusCode.Redirect, unknownJob.StatusCode);
            Assert.Equal($"{pageUrl}?kycApprovalError=1#kyc-schedules", unknownJob.Headers.Location?.OriginalString);

            var selected = new LegacyKycScheduleSelection[]
            {
                new(previews[0].LegacyClientId, previews[0].Stamp, "First review"),
                new(previews[1].LegacyClientId, new string('0', 64), "Stale review"),
                new(previews[2].LegacyClientId, previews[2].Stamp, "Third review")
            };
            var backups = 0;
            var failures = new List<int>();
            var outcomes = await LegacyKycScheduleReconciliation.ApplyBatchAsync(selected,
                () => { backups++; return Task.CompletedTask; },
                async selection =>
                {
                    db.ChangeTracker.Clear();
                    await LegacyKycScheduleReconciliation.ApplyAsync(db, run.Id, selection.LegacyClientId, selection.Stamp,
                        "Test reviewer", selection.Reason, CancellationToken.None);
                }, (selection, _) => failures.Add(selection.LegacyClientId));
            Assert.Equal(1, backups);
            Assert.Equal(new[] { true, false, true }, outcomes.Select(item => item.Applied));
            Assert.Equal(previews[1].LegacyClientId, Assert.Single(failures));
            Assert.Equal(2, await db.LegacyImportRuns.AsNoTracking().Where(item => item.Id == run.Id).Select(item => item.AppliedCount).SingleAsync());
            var reasons = await db.LegacyImportDifferences.AsNoTracking()
                .Where(item => item.LegacyImportRowState.LegacyImportRunId == run.Id &&
                    item.LegacyImportRowState.Classification == LegacyImportClassifications.New)
                .OrderBy(item => item.LegacyImportRowState.SourceId).Select(item => item.ReviewReason).ToListAsync();
            Assert.Equal(new[] { "First review", "Third review" }, reasons);
            html = await browser.GetStringAsync(pageUrl);
            Assert.Equal(2, Regex.Matches(html, "name=\"selectedClientIds\"").Count);
            Assert.DoesNotContain($"name=\"reason_{previews[0].LegacyClientId}\"", html);
            Assert.Contains($"name=\"reason_{previews[3].LegacyClientId}\"", html);
        }
        finally
        {
            db.ChangeTracker.Clear();
            await db.LegacySourceSnapshots.Where(item => item.SourceTable == "tbl_kyc" && item.SourceId >= low && item.SourceId < low + 8)
                .ExecuteDeleteAsync();
            await db.LegacyImportRuns.Where(item => item.Id == run.Id).ExecuteDeleteAsync();
            var clientIds = clients.Select(client => client.Id).ToArray();
            await db.Clients.Where(item => clientIds.Contains(item.Id)).ExecuteDeleteAsync();
        }
    }
}

public sealed class KycApprovalTestAuthentication(IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger, UrlEncoder encoder) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    protected override Task HandleForbiddenAsync(AuthenticationProperties properties)
    {
        Response.StatusCode = StatusCodes.Status403Forbidden;
        return Response.WriteAsync("Permission denied.");
    }

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.Name, "kyc-approval-test@example.test"),
            new(ClaimTypes.Role, KcasRoles.Administrator)
        };
        if (!Request.Headers.ContainsKey("X-Kyc-Test-ReadOnly"))
            claims.Add(new(KcasClaimTypes.Permission, KcasPermissions.LegacyImportsApply));
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(claims, Scheme.Name)), Scheme.Name)));
    }
}
