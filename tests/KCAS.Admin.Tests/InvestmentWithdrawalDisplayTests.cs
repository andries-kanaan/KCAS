using KCAS.Admin.Components.Shared;
using KCAS.Admin.Data;

namespace KCAS.Admin.Tests;

public sealed class InvestmentWithdrawalDisplayTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(750)]
    public void PositiveAnnualRateTakesPrecedenceOnRecurringInstructions(int fixedAmount)
    {
        var row = new ClientInvestmentTransaction
        {
            InvestmentFrequency = "Monthly", AnnualIncreasePercent = 2.5m, WithdrawalAmountZar = fixedAmount
        };
        Assert.Equal($"Monthly at {2.5m:0.####}% p.a.", InvestmentWithdrawalDisplay.Label(row, null));
    }

    [Fact]
    public void FixedAmountUsesFrequencyWhenThereIsNoAnnualRate()
    {
        var row = new ClientInvestmentTransaction
        {
            InvestmentFrequency = "Quarterly", AnnualIncreasePercent = 0m,
            WithdrawalAmountForeign = 500m, WithdrawalAmountZar = 0m
        };
        Assert.Equal($"Quarterly: USD {500m:N2}", InvestmentWithdrawalDisplay.Label(row, "USD"));
    }

    [Fact]
    public void OnceOffKeepsTheActualAmountAndDoesNotFabricateAWithdrawalFromZero()
    {
        var row = new ClientInvestmentTransaction
        {
            InvestmentFrequency = "Once Off", AnnualIncreasePercent = 2.5m, WithdrawalAmountZar = 500m
        };
        Assert.Equal($"Once Off: R {500m:N2}", InvestmentWithdrawalDisplay.Label(row, null));
        row.WithdrawalAmountZar = 0m;
        Assert.Null(InvestmentWithdrawalDisplay.Label(row, null));
    }

    [Fact]
    public void AccountLabelUsesLatestDatedFinalInstructionNotADepositSwitchOrWithdrawalPayment()
    {
        var asOf = new DateOnly(2026, 12, 3);
        var latest = Row(-6, "Monthly", withdrawal: 500m);
        var deleted = Row(-3, "Monthly", withdrawal: 900m);
        deleted.IsDeleted = true;
        var draft = Row(-2, "Monthly", withdrawal: 1000m);
        draft.IsFinal = false;
        var undated = Row(0, "Monthly", withdrawal: 1000m);
        undated.TransactionDate = null;

        Assert.Same(latest, InvestmentWithdrawalDisplay.LatestInstruction([
            Row(-7, "Monthly", rate: 2.5m), latest, Row(-5, "Once Off", withdrawal: 500m),
            Row(-4, "Monthly Internal Switch", withdrawal: 600m), deleted, draft, Row(-1, "Monthly"),
            undated, Row(1, "Monthly", withdrawal: 1100m)
        ], asOf));

        ClientInvestmentTransaction Row(int days, string frequency, decimal withdrawal = 0m, decimal rate = 0m) => new()
        {
            IsFinal = true, TransactionDate = asOf.AddDays(days), InvestmentFrequency = frequency,
            WithdrawalAmountZar = withdrawal, AnnualIncreasePercent = rate
        };
    }
}
