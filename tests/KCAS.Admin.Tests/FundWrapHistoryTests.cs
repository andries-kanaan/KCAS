using System.ComponentModel.DataAnnotations;
using KCAS.Admin.Data;

namespace KCAS.Admin.Tests;

public sealed class FundWrapHistoryTests
{
    private static readonly WrapHistoryImport Example = new("Workbook", new(2024, 2, 29), 100, new(2024, 3, 31),
        new(0, [new("A", 30), new("B", 45), new("C", 25)]), 1.8m,
        [new(new(2024, 3, 31), .0151815m, "Global SA!B264", []),
         new(new(2024, 4, 30), -.032825m, "Global SA!B265",
             [new("A", -.0292m, "AllFunds!Z261"), new("B", -.0282m, "AllFunds!R261"), new("C", -.0395m, "AllFunds!BN261")])]);

    [Fact]
    public void KeepsRecordedMonthAndRebuildsLaterMonthOnWorkbookFeeBasis()
    {
        var rows = FundWrapHistoryService.Calculate(Example);
        Assert.False(rows[0].Calculated);
        Assert.Equal(.0151815m, rows[0].Return);
        Assert.True(rows[1].Calculated);
        Assert.Equal(-.032825m, rows[1].Return);
        Assert.Equal(100m * (1 + .0151815m) * (1 - .032825m), rows[1].Index);

        var edited = Example.Months[1] with { Inputs = [.. Example.Months[1].Inputs.Take(2), new("C", -.02m, "Verified replacement")] };
        rows = FundWrapHistoryService.Calculate(Example with { Months = [Example.Months[0], edited] });
        Assert.Equal(-.02795m, rows[1].Return);
        Assert.Equal(-.032825m, rows[1].Source.WorkbookReturn);
    }

    [Fact]
    public void Reconstructs_unallocated_workbook_weight_without_renormalising_or_recording_cash()
    {
        var weights = new WrapWeights(0, [new("A", 20), new("B", 45), new("C", 25)]);
        var input = Example with { ModelWeights = weights, UnallocatedPercent = 10 };
        var row = FundWrapHistoryService.Calculate(input)[1];
        Assert.Equal(-.029905m, row.Return);
        Assert.Equal(0, input.ModelWeights.CashPercent);
        Assert.Throws<ValidationException>(() => FundWrapHistoryService.Calculate(input with { UnallocatedPercent = 0 }));
    }

    [Fact]
    public void RejectsMissingMonthMissingEvidenceAndUnexpectedCash()
    {
        var m = Example.Months[1];
        Assert.Throws<ValidationException>(() => FundWrapHistoryService.Calculate(Example with { ModelWeights = Example.ModelWeights with { CashPercent = 4 } }));
        Assert.Throws<ValidationException>(() => FundWrapHistoryService.Calculate(Example with { Months = [Example.Months[0], m with { MonthEnd = new(2024, 5, 31) }] }));
        Assert.Throws<ValidationException>(() => FundWrapHistoryService.Calculate(Example with { Months = [Example.Months[0], m with { Inputs = [m.Inputs[0]] }] }));
    }
}
