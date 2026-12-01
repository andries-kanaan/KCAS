using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using KCAS.Admin.Data;
using KCAS.Admin.Security;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace KCAS.Admin.Tests;

[Collection(KcasTestCollection.Name)]
public sealed class FundWrapWorkflowTests(KcasWebApplicationFactory factory)
{
    [Fact]
    public async Task ScenariosAndCorrectionsAreAuditedWithoutChangingEffectiveWeightsOrResearch()
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var users = sp.GetRequiredService<UserManager<ApplicationUser>>();
        var models = sp.GetRequiredService<FundModelService>();
        var wraps = sp.GetRequiredService<FundWrapAllocationService>();
        var db = sp.GetRequiredService<ApplicationDbContext>();
        var key = $"wrap-{Guid.NewGuid():N}";
        var email = $"{key}@example.test";
        var user = new ApplicationUser { UserName = email, Email = email, IsApproved = true };
        Assert.True((await users.CreateAsync(user)).Succeeded);
        var fundId = 0;
        try
        {
            Assert.True((await users.AddToRoleAsync(user, KcasRoles.Administrator)).Succeeded);
            var actor = await sp.GetRequiredService<IUserClaimsPrincipalFactory<ApplicationUser>>().CreateAsync(user);
            await models.SaveSecurityAsync(new() { Key = key, Name = "Wrap asset", Currency = "ZAR" }, actor);
            await models.ImportPricesAsync(key, [
                new() { Month = "2024-05", Price = 100, Source = "May statement" },
                new() { Month = "2024-06", Price = 110, Source = "June statement" }
            ], false, actor);
            fundId = await models.SaveAsync(new() { Name = key, Currency = "ZAR", CashValue = 42 }, actor);
            var initial = await wraps.LoadAsync(fundId, actor);
            var may = new DateOnly(2024, 5, 31);
            var june = new DateOnly(2024, 6, 14);
            var active = new WrapAllocation(may, "Approved May allocation", new(0, [new(key, 100)]));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => wraps.RecordAllocationAsync(fundId, initial.Revision, active, new ClaimsPrincipal()));
            var recorded = await wraps.RecordAllocationAsync(fundId, initial.Revision, active, actor);
            await Assert.ThrowsAsync<ValidationException>(() => wraps.SaveScenarioAsync(fundId, initial.Revision, new("Stale", active.Weights), actor));

            var book = await wraps.LoadAsync(fundId, actor);
            var scenario = await wraps.SaveScenarioAsync(fundId, book.Revision, new("Four percent cash", new(4, [new(key, 96)])), actor);
            book = await wraps.LoadAsync(fundId, actor);
            Assert.Equal(recorded, Assert.Single(book.Allocations).Id);
            var correction = await wraps.RecordAllocationAsync(fundId, book.Revision,
                active with { Reference = "Corrected allocation instruction", Weights = new(50, [new(key, 50)]) }, actor);
            book = await wraps.LoadAsync(fundId, actor);
            await wraps.RecordAllocationAsync(fundId, book.Revision, new(june, "New allocation at close", new(100, [])), actor);
            book = await wraps.LoadAsync(fundId, actor);
            await wraps.RecordCloseAsync(fundId, book.Revision, new(june, "Confirmed rebalance close", [new(key, 104, null)]), actor);
            book = await wraps.LoadAsync(fundId, actor);
            await wraps.RecordCloseAsync(fundId, book.Revision, new(june, "Return index from same statement", [new(key, null, 120)]), actor);
            book = await wraps.LoadAsync(fundId, actor);

            var report = await wraps.CalculateAsync(fundId, new(new(2024, 6, 1), new(2024, 6, 1), false, false, 0, null, "", scenario), actor);
            Assert.Equal(.02, Assert.Single(report.Effective).Gross!.Value, 10);
            Assert.Equal(.096, Assert.Single(report.Scenario).Gross!.Value, 10);
            Assert.Equal("Four percent cash", report.ScenarioName);
            Assert.Equal(3, book.Allocations.Length);
            Assert.Contains(book.Allocations, r => r.Id == recorded && r.Input.Weights.CashPercent == 0);
            Assert.Contains(book.Allocations, r => r.Id == correction && r.Input.Weights.CashPercent == 50);
            Assert.Equal(2, book.Closes.Length);
            Assert.Equal(42, (await models.LoadAsync(fundId, actor)).CashValue);

            var historical = sp.GetRequiredService<FundWrapHistoryService>();
            var workbook = new WrapHistoryImport("Workbook example", new(2024, 4, 30), 100, may, new(0, [new(key, 100)]), 0,
                [new(may, .02m, "B1", []), new(new(2024, 6, 30), .19m, "B2", [new(key, .1m, "Original source")])]);
            var historyId = await historical.SaveAsync(fundId, book.Revision, workbook, actor);
            var snapshot = (await historical.LoadAsync(fundId, actor))!;
            Assert.Equal(historyId, snapshot.Id);
            Assert.Equal(.1m, snapshot.Rows[^1].Return);
            Assert.Equal(.19m, snapshot.Rows[^1].Source.WorkbookReturn);
            Assert.Equal(book.Allocations.Select(r => r.Id), (await wraps.LoadAsync(fundId, actor)).Allocations.Select(r => r.Id));
            Assert.Equal(book.Scenarios.Select(r => r.Id), (await wraps.LoadAsync(fundId, actor)).Scenarios.Select(r => r.Id));
        }
        finally
        {
            db.ModelEvents.RemoveRange(await db.ModelEvents.Where(e => e.Actor == email).ToListAsync());
            if (fundId != 0) db.ModelFunds.Remove(await db.ModelFunds.SingleAsync(f => f.Id == fundId));
            db.ModelSecurities.RemoveRange(await db.ModelSecurities.Where(s => s.Key == key).ToListAsync());
            await db.SaveChangesAsync();
            await users.DeleteAsync(user);
        }
    }
}
