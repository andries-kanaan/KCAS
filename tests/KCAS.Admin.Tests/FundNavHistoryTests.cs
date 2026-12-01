using System.ComponentModel.DataAnnotations;
using KCAS.Admin.Data;
using Xunit;

namespace KCAS.Admin.Tests;

public sealed class FundNavHistoryTests
{
    [Fact]
    public void UsesLatestDatedCloseAndDoesNotBridgeAGapOrRebase()
    {
        var rows = FundNavHistoryService.Calculate(new("USD",
        [
            new(new(2021, 1, 29), 90, "Unit", "Earlier January"),
            new(new(2021, 1, 31), 100, "Unit", "January close"),
            new(new(2021, 2, 26), 110, "Unit", "February close"),
            new(new(2021, 4, 30), 120, "Unit", "April close"),
            new(new(2021, 5, 31), 1, "Index", "Different base")
        ]));

        Assert.False(rows[0].MonthlyClose);
        Assert.Null(rows[0].Return);
        Assert.Equal(0.1m, rows[2].Return);
        Assert.Null(rows[3].Return);
        Assert.Null(rows[4].Return);
    }

    [Fact]
    public void CarRequiresTwelveConsecutiveMonthlyIntervals()
    {
        var points = Enumerable.Range(0, 13).Select(i => new FundNavPoint(new DateOnly(2021, 1, 1).AddMonths(i),
            100 + i, "Unit", "Source")).ToArray();
        var rows = FundNavHistoryService.Calculate(new("USD", points));
        Assert.Null(rows[^2].Car);
        Assert.Equal(0.12m, rows[^1].Car!.Value, 8);
        Assert.Throws<ValidationException>(() => FundNavHistoryService.Calculate(new("USD", [.. points, points[0]])));
    }
}
