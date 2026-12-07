using System.ComponentModel.DataAnnotations;
using System.Data;
using System.Security.Claims;
using System.Text.Json;
using KCAS.Admin.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;

namespace KCAS.Admin.Data;

public sealed class ClientInactivityService(
    IDbContextFactory<ApplicationDbContext> contexts, IAuthorizationService authorization)
{
    internal const string Confirmation = "InactivityScopeConfirmed";
    internal const string SystemActor = "KCAS inactivity review";
    private static readonly TimeZoneInfo LocalZone = TimeZoneInfo.FindSystemTimeZoneById("Africa/Johannesburg");
    internal static DateOnly LocalDate(DateTime utc) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(utc, LocalZone));

    public async Task<IReadOnlyList<ClientInactivityRow>> PreviewAsync(ClaimsPrincipal user)
    {
        await RequireReviewerAsync(user);
        await using var db = await contexts.CreateDbContextAsync();
        return (await LoadAsync(db, LocalDate(DateTime.UtcNow))).Select(x => x.Row)
            .OrderBy(x => x.InactiveOn).ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public async Task<ClientInactivityResult> ConfirmAsync(ClaimsPrincipal user,
        IReadOnlyDictionary<int, string> selection, string reason)
    {
        var actor = await RequireReviewerAsync(user);
        if (selection.Count is < 1 or > 500 || string.IsNullOrWhiteSpace(reason) || reason.Trim().Length > 700)
            throw new ValidationException("Select up to 500 clients and enter a review reason (up to 700 characters).");

        var now = DateTime.UtcNow;
        var today = LocalDate(now);
        await using var db = await contexts.CreateDbContextAsync();
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
        var rows = (await LoadAsync(db, today)).ToDictionary(x => x.Row.ClientId);
        if (selection.Any(x => !rows.TryGetValue(x.Key, out var state) || !state.Row.CanConfirm ||
            state.Row.Version != x.Value))
            throw new ValidationException("A selected record changed or is no longer eligible. Reload the preview and review it again. Nothing was applied.");

        var selectedIds = selection.Keys.ToArray();
        var clients = await db.Clients.Where(x => EF.Constant(selectedIds).Contains(x.Id)).ToDictionaryAsync(x => x.Id);
        var applied = 0;
        foreach (var id in selection.Keys)
        {
            var state = rows[id];
            var client = clients[id];
            var row = state.Row;
            db.ComplianceAuditEvents.Add(new()
            {
                EntityType = nameof(Client), EntityId = id, Action = Confirmation, UserName = actor,
                TimestampUtc = now, Reason = reason.Trim(),
                NewValueJson = JsonSerializer.Serialize(new InactivityConfirmation(state.Scope, row.Basis,
                    row.Status, row.InactiveOn, row.ReviewOn, state.AccountIds))
            });
            if (row.InactiveOn <= today)
            {
                if (client.LifecycleStatus == ClientLifecycleStatuses.Historical)
                {
                    client.RequiresClientAcceptance = true;
                    var profile = await db.ClientOnboardingProfiles.FindAsync(id);
                    if (profile is not null) profile.Version = Guid.NewGuid().ToString("N");
                }
                Classify(db, client, row, actor, now, reason.Trim());
                applied++;
            }
        }
        await db.SaveChangesAsync();
        await transaction.CommitAsync();
        return new(applied, selection.Count - applied);
    }

    internal async Task<int> RunAsync(DateTime utcNow, CancellationToken cancellationToken = default)
    {
        var today = LocalDate(utcNow);
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
        var rows = (await LoadAsync(db, today, cancellationToken)).Where(x =>
            x.Row.Status == ClientLifecycleStatuses.Inactive && x.Row.ReviewOn <= today ||
            x.Row.Status == ClientLifecycleStatuses.Current && x.Row.Confirmed && x.Row.CanConfirm &&
            !x.HasRelatedInvestments && x.Row.InactiveOn <= today).ToList();
        var ids = rows.Select(x => x.Row.ClientId).ToArray();
        if (ids.Length == 0) return 0;
        var clients = await db.Clients.Where(x => EF.Constant(ids).Contains(x.Id)).ToDictionaryAsync(x => x.Id, cancellationToken);
        var tasks = await db.ComplianceTasks.AsNoTracking().Where(x => x.TaskType == ComplianceTaskTypes.InactivityReview &&
            x.ClientId.HasValue && EF.Constant(ids).Contains(x.ClientId.Value)).ToListAsync(cancellationToken);
        var changes = 0;
        foreach (var state in rows)
        {
            var row = state.Row;
            var client = clients[row.ClientId];
            if (client.LifecycleStatus == ClientLifecycleStatuses.Current)
            {
                Classify(db, client, row, SystemActor, utcNow,
                    $"Continuing relationship confirmed in client audit #{state.ConfirmationId}.");
                changes++;
            }
            if (row.ReviewOn > today || !row.CanReview ||
                tasks.Any(x => x.ClientId == client.Id &&
                    (x.DueDate == row.ReviewOn || x.Status is ComplianceWorkStatuses.Open
                        or ComplianceWorkStatuses.InProgress or ComplianceWorkStatuses.PendingClosure)))
                continue;

            db.ComplianceTasks.Add(new()
            {
                ClientId = client.Id, LinkedEntityType = nameof(Client), LinkedEntityId = client.Id,
                TaskType = ComplianceTaskTypes.InactivityReview, Title = "Review the inactive client relationship",
                Description = "Review the existing appointment and servicing scope. Record whether to retain Inactive or classify the file as Historical. " +
                    "Use Closed only if there is evidence of the relationship's actual end.",
                EvidenceSummary = row.Basis, Owner = ComplianceWorkService.ComplianceReviewAudience,
                DueDate = row.ReviewOn, Status = ComplianceWorkStatuses.Open, CreatedAtUtc = utcNow,
                UpdatedAtUtc = utcNow, UpdatedBy = SystemActor
            });
            changes++;
        }
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return changes;
    }

    private async Task<string> RequireReviewerAsync(ClaimsPrincipal user) =>
        user.Identity?.Name is { Length: > 0 } actor &&
        (await authorization.AuthorizeAsync(user, KcasPermissions.ComplianceManage)).Succeeded
            ? actor : throw new UnauthorizedAccessException("Compliance management access is required.");

    private static void Classify(ApplicationDbContext db, Client client, ClientInactivityRow row, string actor,
        DateTime at, string reason) =>
        ClientOperationalVerificationService.ApplyLifecycle(db, client,
            new(ClientLifecycleStatuses.Inactive, null, $"Inactivity review: {reason} {row.Basis}"), actor, at);

    private static async Task<List<InactivityState>> LoadAsync(ApplicationDbContext db, DateOnly today,
        CancellationToken cancellationToken = default)
    {
        var dates = db.ClientInvestmentAccounts.AsNoTracking();
        var clients = await db.Clients.AsNoTracking().Where(x => !x.ExcludeFromComplianceLists &&
            x.DuplicateOfClientId == null &&
            (x.LifecycleStatus == ClientLifecycleStatuses.Current || x.LifecycleStatus == ClientLifecycleStatuses.Unreviewed ||
             x.LifecycleStatus == ClientLifecycleStatuses.Historical || x.LifecycleStatus == ClientLifecycleStatuses.Inactive) &&
            dates.Any(a => a.ClientId == x.Id) && !dates.Any(a => a.ClientId == x.Id &&
                (a.SurrenderDate == null || a.SurrenderDate > today)))
            .Select(x => new { x.Id, x.DisplayName, x.KanaanId, x.LifecycleStatus, x.LifecycleReviewedAtUtc, x.RequiresClientAcceptance })
            .ToListAsync(cancellationToken);
        if (clients.Count == 0) return [];
        var ids = clients.Select(x => x.Id).ToArray();
        var familiesWithOpenAccounts = (await db.Clients.AsNoTracking().Where(x => x.KanaanId != null && x.KanaanId != "" &&
            dates.Any(a => a.ClientId == x.Id && (a.SurrenderDate == null || a.SurrenderDate > today)))
            .Select(x => x.KanaanId).Distinct().ToListAsync(cancellationToken)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var accounts = (await dates.Where(x => EF.Constant(ids).Contains(x.ClientId))
            .Select(x => new { x.Id, x.ClientId, x.AccountNumber, x.Administrator, x.SurrenderDate, x.InvestmentDate })
            .ToListAsync(cancellationToken)).ToLookup(x => x.ClientId);
        var values = (await db.ClientFundValuations.AsNoTracking().Where(x => EF.Constant(ids).Contains(x.ClientId) &&
            (x.AmountZar > 0 || x.AmountForeign > 0)).Select(x => new ClientFundValuation
            {
                ClientId = x.ClientId, InvestmentUniqueNumber = x.InvestmentUniqueNumber,
                Administrator = x.Administrator, ValuationDate = x.ValuationDate
            }).ToListAsync(cancellationToken)).ToLookup(x => x.ClientId);
        var notes = (await db.ClientNotes.AsNoTracking().Where(x => EF.Constant(ids).Contains(x.ClientId) && !x.IsDeleted)
            .Select(x => new { x.ClientId, x.Id, x.NoteDate, x.IsFinal, x.Title, x.Details })
            .ToListAsync(cancellationToken)).ToLookup(x => x.ClientId);
        var liveAdvice = db.ClientAdviceCases.AsNoTracking().Where(x =>
            x.Status != ClientAdviceStatuses.Cancelled && x.Status != ClientAdviceStatuses.Superseded);
        var advice = (await liveAdvice.Where(x => EF.Constant(ids).Contains(x.ClientId))
            .Select(x => new { x.ClientId, x.Id, x.AdviceDate, x.Status, x.CompletedAtUtc })
            .Union(liveAdvice.SelectMany(x => x.Participants.Where(p => EF.Constant(ids).Contains(p.ClientId)),
                (x, p) => new { p.ClientId, x.Id, x.AdviceDate, x.Status, x.CompletedAtUtc }))
            .ToListAsync(cancellationToken)).ToLookup(x => x.ClientId);
        var movements = (await db.ClientInvestmentTransactions.AsNoTracking()
            .Where(x => EF.Constant(ids).Contains(x.InvestmentAccount.ClientId) && !x.IsDeleted &&
                (x.InvestmentAmountForeign != 0 && x.InvestmentAmountForeign != null ||
                 x.InvestmentAmountZar != 0 && x.InvestmentAmountZar != null ||
                 x.WithdrawalAmountForeign != 0 && x.WithdrawalAmountForeign != null ||
                 x.WithdrawalAmountZar != 0 && x.WithdrawalAmountZar != null))
            .Select(x => new { x.InvestmentAccount.ClientId, x.Id, x.TransactionDate })
            .ToListAsync(cancellationToken)).ToLookup(x => x.ClientId);
        var openHandoffs = (await db.ClientCodexReviewRequests.AsNoTracking().Where(x =>
            EF.Constant(ids).Contains(x.ClientId) && x.Status == "AwaitingCodex").Select(x => x.ClientId)
            .ToListAsync(cancellationToken)).ToHashSet();
        var decisions = (await db.ClientAcceptanceDecisions.AsNoTracking().Where(x => EF.Constant(ids).Contains(x.ClientId))
            .OrderByDescending(x => x.Id).Select(x => new { x.ClientId, x.Decision }).ToListAsync(cancellationToken))
            .DistinctBy(x => x.ClientId).ToDictionary(x => x.ClientId, x => x.Decision);
        var confirmations = (await db.ComplianceAuditEvents.AsNoTracking().Where(x =>
            x.EntityType == nameof(Client) && x.Action == Confirmation && EF.Constant(ids).Contains(x.EntityId))
            .OrderByDescending(x => x.Id).ToListAsync(cancellationToken)).DistinctBy(x => x.EntityId).ToDictionary(x => x.EntityId);

        var result = new List<InactivityState>();
        foreach (var c in clients)
        {
            var holdings = accounts[c.Id].OrderBy(x => x.Id).ToArray();
            var latestSurrender = holdings.Max(x => x.SurrenderDate!.Value);
            // A pre-surrender matched value is historical. Unmatched, undated or later positive values need review.
            var valuationConflict = values[c.Id].Any(v => !holdings.Any(h =>
                v.ValuationDate < h.SurrenderDate &&
                ClientInvestmentStatusClassifier.NormalizeAccountNumber(h.AccountNumber) is { Length: > 0 } number &&
                number == ClientInvestmentStatusClassifier.NormalizeAccountNumber(v.InvestmentUniqueNumber) &&
                (string.IsNullOrWhiteSpace(v.Administrator) || string.IsNullOrWhiteSpace(h.Administrator) ||
                    v.Administrator.Contains(h.Administrator, StringComparison.OrdinalIgnoreCase) ||
                    h.Administrator.Contains(v.Administrator, StringComparison.OrdinalIgnoreCase))));

            var clientNotes = notes[c.Id].OrderBy(x => x.Id).ToArray();
            var cases = advice[c.Id].OrderBy(x => x.Id).ToArray();
            var cash = movements[c.Id].OrderBy(x => x.Id).ToArray();
            var lastActivity = new DateOnly?[] { latestSurrender }
                .Concat(holdings.Select(x => x.InvestmentDate)).Concat(clientNotes.Select(x => x.NoteDate))
                .Concat(cases.Select(x => (DateOnly?)x.AdviceDate)).Concat(cases.Select(x => x.CompletedAtUtc is { } at ? LocalDate(at) : (DateOnly?)null))
                .Concat(cash.Select(x => x.TransactionDate)).Max()!.Value;
            var related = c.KanaanId is not null && familiesWithOpenAccounts.Contains(c.KanaanId);
            var acceptanceOpen = c.LifecycleStatus == ClientLifecycleStatuses.Current && c.RequiresClientAcceptance &&
                decisions.GetValueOrDefault(c.Id) != "Accepted";
            var openService = cases.Any(x => x.Status != ClientAdviceStatuses.Complete) || openHandoffs.Contains(c.Id) || acceptanceOpen;
            var blocked = valuationConflict || openService;
            var undated = clientNotes.Any(x => x.NoteDate == null) || cash.Any(x => x.TransactionDate == null);
            var scope = UserActionItem.Fingerprint(JsonSerializer.Serialize(new
            {
                c.KanaanId, Accounts = holdings, Notes = clientNotes, Cases = cases, Cash = cash, Related = related,
                Blocked = blocked
            }));
            var version = UserActionItem.Fingerprint(JsonSerializer.Serialize(new { Scope = scope, c.LifecycleStatus, c.LifecycleReviewedAtUtc, c.RequiresClientAcceptance }));
            var confirmed = confirmations.TryGetValue(c.Id, out var audit) &&
                (c.LifecycleReviewedAtUtc == null || c.LifecycleReviewedAtUtc <= audit.TimestampUtc) &&
                audit.NewValueJson is { } payload &&
                JsonSerializer.Deserialize<InactivityConfirmation>(payload)?.Scope == scope;
            var inactiveOn = Due(lastActivity, 12);
            var reviewOn = Due(lastActivity, 24);
            var basis = FormattableString.Invariant(
                $"Last surrender {latestSurrender:yyyy-MM-dd}; latest dated KCAS activity or surrender {lastActivity:yyyy-MM-dd}; review due {reviewOn:yyyy-MM-dd}.");
            var warning = valuationConflict ? "Positive valuation conflicts with recorded surrender" :
                openService ? "Open advice, acceptance or Codex preparation" :
                undated ? "Undated activity: check dates and classify individually" :
                related ? "Related records have open accounts: confirm no ongoing service for this client" : null;
            var canConfirm = !blocked && !undated && lastActivity <= today &&
                (c.LifecycleStatus == ClientLifecycleStatuses.Current && (!related || inactiveOn <= today) ||
                    inactiveOn <= today && c.LifecycleStatus is ClientLifecycleStatuses.Unreviewed or ClientLifecycleStatuses.Historical);
            result.Add(new(new(c.Id, c.DisplayName, c.KanaanId, c.LifecycleStatus, latestSurrender, lastActivity,
                inactiveOn, reviewOn, version, basis, warning, canConfirm, confirmed, !blocked && !undated), scope, related,
                holdings.Select(x => x.Id).ToArray(), confirmed ? audit!.Id : null));
        }
        return result;

        static DateOnly Due(DateOnly date, int months) =>
            date.Year <= 9997 ? date.AddMonths(months) : DateOnly.MaxValue;
    }

    private sealed record InactivityConfirmation(string Scope, string Basis, string OriginalStatus, DateOnly InactiveOn,
        DateOnly ReviewOn, int[] SurrenderedAccountIds);
    private sealed record InactivityState(ClientInactivityRow Row, string Scope, bool HasRelatedInvestments,
        int[] AccountIds, long? ConfirmationId);
}

public sealed record ClientInactivityRow(int ClientId, string Name, string? KanaanId, string Status,
    DateOnly LastSurrender, DateOnly LastActivity, DateOnly InactiveOn, DateOnly ReviewOn, string Version,
    string Basis, string? Warning, bool CanConfirm, bool Confirmed, bool CanReview);
public sealed record ClientInactivityResult(int Classified, int ConfirmedForLater);

public sealed class ClientInactivityJob(IServiceScopeFactory scopes, ILogger<ClientInactivityJob> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromHours(1));
        do
        {
            try
            {
                using var scope = scopes.CreateScope();
                var count = await scope.ServiceProvider.GetRequiredService<ClientInactivityService>()
                    .RunAsync(DateTime.UtcNow, stoppingToken);
                if (count > 0) logger.LogInformation("Recorded {Count} client inactivity actions.", count);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception exception) { logger.LogError(exception, "Client inactivity review could not run."); }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
