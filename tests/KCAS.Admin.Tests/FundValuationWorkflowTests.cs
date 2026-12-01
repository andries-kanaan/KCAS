using System.ComponentModel.DataAnnotations;
using KCAS.Admin.Data;
using KCAS.Admin.Security;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace KCAS.Admin.Tests;

[Collection(KcasTestCollection.Name)]
public sealed class FundValuationWorkflowTests(KcasWebApplicationFactory factory)
{
    [Fact]
    public async Task PublishedValuationsFeedFrozenRunsAndReviewedAumWithoutOverwritingResearchOrEarlierRuns()
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var users = sp.GetRequiredService<UserManager<ApplicationUser>>();
        var db = sp.GetRequiredService<ApplicationDbContext>();
        var models = sp.GetRequiredService<FundModelService>();
        var valuations = sp.GetRequiredService<FundValuationService>();
        var aum = sp.GetRequiredService<AumProjectionService>();
        var key = $"pilot-{Guid.NewGuid():N}";
        var email = $"{key}@example.test";
        var user = new ApplicationUser { UserName = email, Email = email, IsApproved = true };
        Assert.True((await users.CreateAsync(user)).Succeeded);
        List<int> ids = [];
        try
        {
            Assert.True((await users.AddToRoleAsync(user, KcasRoles.Administrator)).Succeeded);
            var actor = await sp.GetRequiredService<IUserClaimsPrincipalFactory<ApplicationUser>>().CreateAsync(user);
            var original = AumProjectionTests.Fixture();
            original = original with { AsOf = new(2024, 10, 8), Funds = [.. original.Funds, new("Global SA", .12, "Net", true)] };
            var baseline = await aum.ImportAsync(FundModelJson.Write(original), actor);
            var oldRun = await aum.SaveAsync(baseline.Id, "Before pilot", [], actor);

            await models.SaveSecurityAsync(new() { Key = key, Name = "Test security USD", Currency = "USD" }, actor);
            await models.SaveSecurityAsync(new() { Key = key + "-ZAR", Name = "Test security ZAR", Currency = "ZAR" }, actor);
            await models.ImportPricesAsync(key, [new() { Month = "2024-09", Price = 100, Source = "test" }], false, actor);
            ids.Add(await models.SaveAsync(new() { Name = AumProjectionEngine.Equity, Currency = "USD", CashValue = 7 }, actor));
            ids.Add(await models.SaveAsync(new() { Name = "Global SA", Currency = "ZAR" }, actor));

            var date = new DateOnly(2024, 9, 30);
            var eo = new FundValuationInput(date, "Test EO statement", 20, 0, 100, 1.5m, .08, FundValuationService.EquityLegacyNet,
                "Fee evidence", [new(key, "USD", 80, 1)]);
            var sa = eo with { Source = "Test SA statement", ForecastCar = .1144, CarBasis = FundValuationService.HistoricalNet,
                Positions = [new(key + "-ZAR", "ZAR", 80, 1)] };
            var read = await valuations.ReviewAsync(ids[0], eo, actor);
            Assert.Empty(read.Blockers);
            await Assert.ThrowsAsync<ValidationException>(() => valuations.PublishAsync(ids[0], eo with { Source = "Changed" }, read.Stamp, actor));
            var eoId = await valuations.PublishAsync(ids[0], eo, read.Stamp, actor);
            Assert.NotEmpty((await aum.ReviewFundRatesAsync(baseline.Id, date, actor)).Blockers);
            await valuations.PublishAsync(ids[1], sa, (await valuations.ReviewAsync(ids[1], sa, actor)).Stamp, actor);

            var scenario = new ModelScenario { End = "2024-09" };
            var runId = await models.QueuePublishedAsync(ids[0], scenario, eoId, actor);
            var frozen = await models.RunAsync(runId, actor);
            using var input = System.Text.Json.JsonDocument.Parse(frozen.InputJson);
            Assert.Equal(eoId, input.RootElement.GetProperty("publishedValuation").GetProperty("id").GetInt64());
            Assert.Equal(20, input.RootElement.GetProperty("cashValue").GetDouble());
            Assert.Equal(7, (await models.LoadAsync(ids[0], actor)).CashValue);

            var rateReview = await aum.ReviewFundRatesAsync(baseline.Id, date, actor);
            Assert.Empty(rateReview.Blockers);
            var updated = await aum.PublishFundRatesAsync(baseline.Id, date, rateReview.Stamp, actor);
            Assert.Equal(baseline.Opening, updated.Opening);
            Assert.Equal(baseline.AsOf, updated.AsOf);
            Assert.Equal(.08, updated.Funds.Single(f => f.Name == AumProjectionEngine.Equity).Car);
            Assert.Equal(0, (await aum.LoadAsync(oldRun, actor))!.DefaultRates.Single(f => f.Name == AumProjectionEngine.Equity).Car);
            Assert.Equal("[]", (await models.LoadAsync(ids[0], actor)).HoldingsJson);
            await Assert.ThrowsAsync<ValidationException>(() => aum.PublishFundRatesAsync(baseline.Id, date, rateReview.Stamp, actor));
        }
        finally
        {
            db.ModelRuns.RemoveRange(await db.ModelRuns.Where(r => r.Actor == email).ToListAsync());
            db.ModelEvents.RemoveRange(await db.ModelEvents.Where(e => e.Actor == email).ToListAsync());
            foreach (var id in ids) db.ModelFunds.Remove(await db.ModelFunds.SingleAsync(f => f.Id == id));
            db.ModelSecurities.RemoveRange(await db.ModelSecurities.Where(s => s.Key == key || s.Key == key + "-ZAR").ToListAsync());
            await db.SaveChangesAsync();
            await users.DeleteAsync(user);
        }
    }
}
