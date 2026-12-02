using System.ComponentModel.DataAnnotations;
using System.IO.Compression;
using KCAS.Admin.Data;
using KCAS.Admin.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace KCAS.Admin.Tests;

[Collection(KcasTestCollection.Name)]
public class IalLegacyExportTests(KcasWebApplicationFactory factory)
{
    [Fact]
    public async Task LatestAppliedBatchCanBePreparedLaterWithoutChangingItsReceipt()
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var service = scope.ServiceProvider.GetRequiredService<IalLegacyExportService>();
        var imports = scope.ServiceProvider.GetRequiredService<IalMonthlyBalanceService>();
        var actor = await ClientOnboardingServiceTests.ActorAsync(scope, KcasRoles.Administrator);
        var adviser = await ClientOnboardingServiceTests.ActorAsync(scope, KcasRoles.Advisor);
        var tag = Guid.NewGuid().ToString("N");
        var current = tag + "-current";
        var absent = tag + "-absent";
        var date = new DateOnly(2026, 10, 31);
        var position = new IalPosition(2, current, "1", "MG", "Moriah Global", "Policy", "USD", 100, 125m);
        var receipt = new IalImportReceipt("synthetic.csv", tag, date, "Test",
            [new(IalExchangeRates.Usd, date.AddDays(-1), 16.7m), new(IalExchangeRates.Gbp, date.AddDays(-1), 22.3m)],
            [new(Map(current), position)], [], [], [], false, Retired: [Map(absent)],
            Policies: [new(absent, IalPolicyReconciliation.RecordedAbsent, "Follow up with administrator.", ClientName: "Synthetic client",
                AbsenceDecision: new(absent, "Use dated statement zero."), StatementZero: new(4321, "GBP"))]);
        var prior = new ModelEvent
        {
            Action = IalMonthlyBalanceService.Category, Actor = tag, AtUtc = DateTime.UtcNow,
            DetailJson = FundModelJson.Write(receipt with { Date = date.AddMonths(-1) })
        };
        var batch = new ModelEvent
        {
            Action = IalMonthlyBalanceService.Category, Actor = tag, AtUtc = DateTime.UtcNow,
            DetailJson = FundModelJson.Write(receipt)
        };
        db.ModelEvents.Add(prior);
        await db.SaveChangesAsync();
        db.ModelEvents.Add(batch);
        await db.SaveChangesAsync();

        try
        {
            var initial = (await service.ReviewAsync(null, null, null, actor))!;
            Assert.Equal(batch.Id, initial.BatchId);
            Assert.Contains(initial.Blockers, message => message.Contains("Missing fund prices"));
            Assert.Contains(initial.Blockers, message => message.Contains("Confirm each"));
            Assert.Equal(absent, Assert.Single(initial.Absences).Policy);
            Assert.Null(await imports.LegacyBundleAsync(batch.Id, actor));
            Assert.Contains((await service.ReviewAsync(prior.Id, null, null, actor))!.Blockers,
                message => message.Contains("Only the latest"));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.ReviewAsync(batch.Id, null, null, adviser));

            IalReference[] prices = [new("MG Price", date, 1.23m), new("EO Price", date, 1.45m), new("SO Price", date, 1.56m)];
            Assert.Contains((await service.ReviewAsync(batch.Id, [prices[0] with { Date = date.AddDays(-1) }, prices[1],
                prices[2]], [absent], actor))!.Blockers, message => message.Contains("dated on the saved statement date"));
            Assert.Contains((await service.ReviewAsync(batch.Id, [..prices, new(IalExchangeRates.Usd, date, 18m)], [absent], actor))!
                .Blockers, message => message.Contains("approved exchange rates cannot be replaced"));
            var review = (await service.ReviewAsync(batch.Id, prices, [absent], actor))!;
            Assert.Empty(review.Blockers);
            Assert.False(review.CanDownload);
            await Assert.ThrowsAsync<ValidationException>(() =>
                service.PrepareAsync(batch.Id, prices, [], review.Stamp, "Test stale review", actor));

            var prepared = await service.PrepareAsync(batch.Id, prices, [absent], review.Stamp, "Approved replacement", actor);
            Assert.True(prepared.CanDownload);
            Assert.NotNull(prepared.PreparedBy);
            Assert.True((await service.PrepareAsync(batch.Id, prices, [absent], review.Stamp, "Retry", actor)).CanDownload);
            var exportEvent = await db.ModelEvents.Where(e => e.Action == IalLegacyExportService.Category &&
                e.DetailJson.Contains(tag)).Select(e => e.DetailJson).SingleAsync();
            Assert.Contains("Approved replacement", exportEvent);
            Assert.Equal(batch.DetailJson, await db.ModelEvents.Where(e => e.Id == batch.Id).Select(e => e.DetailJson).SingleAsync());
            Assert.Null(await imports.LegacyBundleAsync(prior.Id, actor));

            var bundle = (await imports.LegacyBundleAsync(batch.Id, actor))!.Value;
            using var zip = new ZipArchive(new MemoryStream(bundle.Bytes));
            var balanceRows = (await Read(zip, "moriah global.csv")).Split('\n', StringSplitOptions.RemoveEmptyEntries);
            Assert.Equal(2, balanceRows.Length);
            Assert.Contains(balanceRows, row => row.Contains(current) && row.Contains("\"125.00\",\"31-Oct-26\""));
            Assert.Contains(balanceRows, row => row.Contains(absent) &&
                row.Contains("\"Not listed on IAL statement (GBP)\",\"0.00\",\"31-Oct-26\"") && row.Contains("not a surrender"));
            Assert.Equal("30-Oct-2026,16.7", (await Read(zip, "miscDollar Exchange Rate.csv")).Trim());
            Assert.Equal("30-Oct-2026,22.3", (await Read(zip, "miscSterling Exchange Rate.csv")).Trim());
            Assert.Equal("31-Oct-2026,1.56", (await Read(zip, "miscSO Price.csv")).Trim());
        }
        finally
        {
            await db.ModelEvents.Where(e => e.Id == batch.Id || e.Id == prior.Id ||
                (e.Action == IalLegacyExportService.Category && e.DetailJson.Contains(tag))).ExecuteDeleteAsync();
        }
    }

    private static IalBalanceMap Map(string account) =>
        new(1, account, account, 4321, "Synthetic client", "Moriah Global", 100m, new(2026, 9, 30), "",
            "Policy", "Offshore", IalMonthlyStatement.Administrator);

    private static async Task<string> Read(ZipArchive zip, string name)
    {
        using var reader = new StreamReader(zip.GetEntry(name)!.Open());
        return await reader.ReadToEndAsync();
    }
}
