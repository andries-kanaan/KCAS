using System.ComponentModel.DataAnnotations;
using KCAS.Admin.Data;

namespace KCAS.Admin.Tests;

public sealed class FundWrapReturnsTests
{
    private static readonly DateOnly MayClose = new(2024, 5, 31);
    private static readonly DateOnly JuneChange = new(2024, 6, 15);
    private static readonly WrapReturnRequest June = new(new(2024, 6, 1), new(2024, 6, 1), false, false, 0, null, "", null);

    [Fact]
    public void RebalanceCompoundsBothPeriodsAndKeepsFeeDragSeparate()
    {
        var histories = Histories(("A", "2024-05", 100), ("B", "2024-06", 101));
        var quotes = new Dictionary<DateOnly, WrapClose> { [JuneChange] = new(JuneChange, "Trade-date prices", [new("A", 103, null), new("B", 100, null)]) };
        var calculator = new FundWrapReturns(histories, quotes, June with { AnnualWrapFeePercent = .6m, FeeReference = "Example" });
        var result = Assert.Single(calculator.Calculate([Allocation(MayClose, "A"), Allocation(JuneChange, "B")]));

        Assert.Equal(.0403, result.Gross!.Value, 10);
        Assert.Equal(1.0403 * Math.Pow(1 - .006, 30d / 365) - 1, result.Net!.Value, 10);
        Assert.Equal(result.Gross.Value - result.Net.Value, result.FeeDrag!.Value, 10);
        Assert.Equal([JuneChange], result.Changes);
        Assert.False(result.Estimated);
    }

    [Fact]
    public void MonthlyReportingDoesNotResetWeightsAndCompoundCancelsDrift()
    {
        var histories = Histories(("A", "2024-05", 100), ("A", "2024-06", 200), ("A", "2024-07", 100),
            ("B", "2024-05", 100), ("B", "2024-06", 100), ("B", "2024-07", 100));
        var result = new FundWrapReturns(histories, new Dictionary<DateOnly, WrapClose>(), June with { LastMonth = new(2024, 7, 1) })
            .Calculate([new(MayClose, "May instruction", new(0, [new("A", 50), new("B", 50)]))]);

        Assert.Equal(.5, result[0].Gross!.Value, 10);
        Assert.Equal(-1d / 3, result[1].Gross!.Value, 10);
        Assert.Null(result[0].Net);
    }

    [Fact]
    public void MidMonthEvidenceIsRequiredUnlessEstimationIsExplicitAndPropagatesThroughDrift()
    {
        var histories = Histories(("A", "2024-05", 100), ("A", "2024-06", 121),
            ("B", "2024-05", 100), ("B", "2024-06", 144), ("B", "2024-07", 144));
        var closes = new Dictionary<DateOnly, WrapClose>();
        WrapAllocation[] allocations = [Allocation(MayClose, "A"), new(JuneChange, "Trade instruction", new(50, [new("B", 50)]))];
        var strict = Assert.Single(new FundWrapReturns(histories, closes, June).Calculate(allocations));
        Assert.Null(strict.Gross);
        Assert.Contains("2024-06-15", strict.Detail);

        var result = new FundWrapReturns(histories, closes, June with { AllowEstimates = true, LastMonth = new(2024, 7, 1) })
            .Calculate(allocations);
        Assert.Equal(.21, result[0].Gross!.Value, 10);
        Assert.Equal(0, result[1].Gross!.Value, 10);
        Assert.All(result, r => Assert.True(r.Estimated));
    }

    [Fact]
    public void MonthEndChangeTakesEffectAfterCloseAndNoOpeningAllocationDoesNotInventAFullMonth()
    {
        var histories = Histories(("A", "2024-05", 100), ("A", "2024-06", 103), ("B", "2024-06", 100), ("B", "2024-07", 101));
        var juneEnd = new DateOnly(2024, 6, 30);
        var calc = new FundWrapReturns(histories, new Dictionary<DateOnly, WrapClose>(), June with { LastMonth = new(2024, 7, 1) });
        var result = calc.Calculate([Allocation(MayClose, "A"), Allocation(juneEnd, "B")]);
        Assert.Equal(.03, result[0].Gross!.Value, 10);
        Assert.Equal(.01, result[1].Gross!.Value, 10);
        result = calc.Calculate([Allocation(juneEnd, "B")]);
        Assert.Null(result[0].Gross);
        Assert.Equal(.01, result[1].Gross!.Value, 10);
    }

    [Fact]
    public void RejectsUnsupportedWeightsAndDoesNotSubstitutePriceForReturnIndex()
    {
        var keys = new HashSet<string> { "A" };
        FundWrapAllocationService.ValidateWeights(new(4, [new("A", 96)]), keys);
        Assert.Throws<ValidationException>(() => FundWrapAllocationService.ValidateWeights(new(4, [new("A", 100)]), keys));
        Assert.Throws<ValidationException>(() => FundWrapAllocationService.ValidateWeights(new(0, [new("A", 50), new("A", 50)]), keys));
        Assert.Throws<ValidationException>(() => FundWrapAllocationService.ValidateWeights(new(0, [new("B", 100)]), keys));
        Assert.Throws<ValidationException>(() => FundWrapReturns.Validate(June with { AnnualWrapFeePercent = .6m }));
        var rows = Histories(("A", "2024-05", 100), ("A", "2024-06", 120));
        var result = Assert.Single(new FundWrapReturns(rows, new Dictionary<DateOnly, WrapClose>(), June with { TotalReturn = true })
            .Calculate([Allocation(MayClose, "A")]));
        Assert.Null(result.Gross);
        Assert.Contains("total-return index", result.Detail);
    }

    private static WrapAllocation Allocation(DateOnly date, string key) => new(date, "Allocation evidence", new(0, [new(key, 100)]));
    private static Dictionary<string, Dictionary<string, ModelObservation>> Histories(params (string Key, string Month, double Price)[] prices) =>
        prices.GroupBy(p => p.Key).ToDictionary(g => g.Key,
            g => g.ToDictionary(p => p.Month, p => new ModelObservation { Month = p.Month, Price = p.Price, Source = "Verified close" }));
}
