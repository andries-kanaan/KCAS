using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using KCAS.Admin.Data;
using KCAS.Admin.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace KCAS.Admin.Tests;

[Collection(KcasTestCollection.Name)]
public sealed class ClientInactivityServiceTests(KcasWebApplicationFactory factory)
{
    private static readonly ClaimsPrincipal Reviewer = new(new ClaimsIdentity(
        [new(ClaimTypes.Name, "inactivity-reviewer@example.test"),
            new(KcasClaimTypes.Permission, KcasPermissions.ComplianceManage)], "Test"));

    [Fact]
    public async Task Legacy_records_stay_unchanged_until_selected_and_stale_selection_applies_nothing()
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var service = scope.ServiceProvider.GetRequiredService<ClientInactivityService>();
        var now = DateTime.UtcNow;
        var today = ClientInactivityService.LocalDate(now);
        var ready = AddClient(db, today.AddMonths(-28), ClientLifecycleStatuses.Unreviewed);
        var changed = AddClient(db, today.AddMonths(-18));
        var zeroOnly = AddClient(db, null);
        var positive = AddClient(db, today.AddMonths(-14));
        var excluded = AddClient(db, today.AddMonths(-14));
        excluded.ExcludeFromComplianceLists = true;
        db.ClientFundValuations.Add(new() { Client = positive, LegacyFundId = 100000 + Random.Shared.Next(1000000),
            InvestmentUniqueNumber = positive.InvestmentAccounts.Single().AccountNumber, AmountZar = 1m, ValuationDate = today });
        await db.SaveChangesAsync();

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.PreviewAsync(new(new ClaimsIdentity())));
        var preview = await service.PreviewAsync(Reviewer);
        Assert.DoesNotContain(preview, x => x.ClientId == zeroOnly.Id || x.ClientId == excluded.Id);
        Assert.False(preview.Single(x => x.ClientId == positive.Id).CanConfirm);
        var selections = preview.Where(x => x.ClientId == ready.Id || x.ClientId == changed.Id)
            .ToDictionary(x => x.ClientId, x => x.Version);
        await service.RunAsync(now);
        Assert.Equal(ClientLifecycleStatuses.Unreviewed, await Status(db, ready.Id));
        db.ClientNotes.Add(new() { ClientId = changed.Id, NoteDate = today, Details = "Client contacted us." });
        await db.SaveChangesAsync();
        await Assert.ThrowsAsync<ValidationException>(() => service.ConfirmAsync(Reviewer, selections, "File reviewed."));
        Assert.Equal(ClientLifecycleStatuses.Unreviewed, await Status(db, ready.Id));
        var current = (await service.PreviewAsync(Reviewer)).Single(x => x.ClientId == ready.Id);
        var applied = await service.ConfirmAsync(Reviewer, new Dictionary<int, string> { [ready.Id] = current.Version },
            "Surrender and continuing appointment checked.");
        Assert.Equal(new ClientInactivityResult(1, 0), applied);
        var saved = await db.Clients.AsNoTracking().SingleAsync(x => x.Id == ready.Id);
        Assert.Equal(ClientLifecycleStatuses.Inactive, saved.LifecycleStatus);
        Assert.True(saved.IsActive);
        Assert.Equal(Reviewer.Identity!.Name, saved.LifecycleReviewedBy);

        await service.RunAsync(DateTime.UtcNow);
        await service.RunAsync(DateTime.UtcNow);
        Assert.Single(await db.ComplianceTasks.AsNoTracking().Where(x =>
            x.ClientId == ready.Id && x.TaskType == ComplianceTaskTypes.InactivityReview).ToListAsync());
        Assert.Equal(ClientLifecycleStatuses.Inactive, await Status(db, ready.Id));
    }

    [Fact]
    public async Task Future_change_requires_confirmed_scope_and_rechecks_recorded_activity()
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var service = scope.ServiceProvider.GetRequiredService<ClientInactivityService>();
        var now = DateTime.UtcNow;
        var today = ClientInactivityService.LocalDate(now);
        var clean = AddClient(db, today.AddMonths(-11));
        var changed = AddClient(db, today.AddMonths(-11));
        var unconfirmed = AddClient(db, today.AddMonths(-11));
        db.ClientAdviceCases.Add(new() { Client = clean, Status = ClientAdviceStatuses.Complete, AdviceDate = today.AddMonths(-10) });
        await db.SaveChangesAsync();
        var preview = await service.PreviewAsync(Reviewer);
        var cleanPreview = preview.Single(x => x.ClientId == clean.Id);
        Assert.Equal(today.AddMonths(-10).AddMonths(12), cleanPreview.InactiveOn);
        var ids = preview.Where(x => x.ClientId == clean.Id || x.ClientId == changed.Id)
            .ToDictionary(x => x.ClientId, x => x.Version);
        Assert.Equal(new ClientInactivityResult(0, 2), await service.ConfirmAsync(Reviewer, ids, "Continuing scope checked."));

        db.ClientNotes.Add(new() { ClientId = changed.Id, NoteDate = today, Details = "New activity after confirmation." });
        await db.SaveChangesAsync();
        await service.RunAsync(now.AddDays(10));
        Assert.Equal(ClientLifecycleStatuses.Current, await Status(db, clean.Id));
        await service.RunAsync(now.AddMonths(3));
        Assert.Equal(ClientLifecycleStatuses.Current, await Status(db, changed.Id));
        Assert.Equal(ClientLifecycleStatuses.Current, await Status(db, unconfirmed.Id));
        Assert.Equal(ClientLifecycleStatuses.Inactive, await Status(db, clean.Id));
        var audit = await db.ComplianceAuditEvents.AsNoTracking().SingleAsync(x =>
            x.EntityType == nameof(Client) && x.EntityId == clean.Id && x.Action == "LifecycleClassified");
        Assert.Equal(ClientInactivityService.SystemActor, audit.UserName);
        Assert.Contains("audit #", audit.Reason);
    }

    private static Client AddClient(ApplicationDbContext db, DateOnly? surrender, string status = ClientLifecycleStatuses.Current)
    {
        var marker = Guid.NewGuid().ToString("N");
        var client = new Client { DisplayName = $"Inactivity test {marker}", SurnameOrEntityName = marker, LifecycleStatus = status };
        db.ClientInvestmentAccounts.Add(new() { Client = client, Administrator = "Test", AccountNumber = marker, SurrenderDate = surrender });
        return client;
    }

    private static Task<string> Status(ApplicationDbContext db, int clientId) =>
        db.Clients.AsNoTracking().Where(x => x.Id == clientId).Select(x => x.LifecycleStatus).SingleAsync();
}
