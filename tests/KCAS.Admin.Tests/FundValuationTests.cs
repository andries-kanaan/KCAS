using System.ComponentModel.DataAnnotations;
using KCAS.Admin.Data;

namespace KCAS.Admin.Tests;

public sealed class FundValuationTests
{
    private static readonly ModelFund Equity = new() { Name = "Equities Offshore", Currency = "USD" };
    private static readonly Dictionary<string, string> Securities = new(StringComparer.Ordinal) { ["USD-A"] = "USD", ["GBP-B"] = "GBP" };
    private static readonly FundValuationInput Valuation = new(new(2026, 9, 30), "IAL September statement", 10, -2, 122, 1.57m,
        .0817, FundValuationService.EquityLegacyNet, "September review", [new("USD-A", "USD", 50, 1), new("GBP-B", "GBP", 50, 1.28m)]);

    [Fact]
    public void StatementReconcilesSourceCurrencyCashAndLiabilitiesWithoutTreatingThemAsHoldings()
    {
        var reviewed = FundValuationService.Validate(Equity, Valuation, Securities);
        Assert.Empty(reviewed.Blockers);
        Assert.Equal(114, reviewed.Holdings);
        Assert.Equal(0, reviewed.Difference);
        Assert.Single(reviewed.Notes);
        var revised = FundValuationService.Validate(Equity, Valuation with { Source = "Superseding source" }, Securities);
        Assert.NotEqual(reviewed.Stamp, revised.Stamp);
    }

    [Fact]
    public void RejectsUnbalancedStatementsDuplicateAssetsWrongCurrencyAndHypotheticalCar()
    {
        Assert.NotEmpty(FundValuationService.Validate(Equity, Valuation with { StatementTotal = 123 }, Securities).Blockers);
        Assert.NotEmpty(FundValuationService.Validate(Equity, Valuation with { Positions = [Valuation.Positions[0], Valuation.Positions[0]] }, Securities).Blockers);
        Assert.NotEmpty(FundValuationService.Validate(Equity, Valuation with { Positions = [new("USD-A", "GBP", 114, 1)] }, Securities).Blockers);
        Assert.NotEmpty(FundValuationService.Validate(Equity, Valuation with { CarBasis = "Hypothetical allocation", Nav = null }, Securities).Blockers);
        Assert.NotEmpty(FundValuationService.Validate(Equity, Valuation with { ForecastCar = double.NaN }, Securities).Blockers);
    }

    [Fact]
    public void DatedRatesReplaceOnlyTwoDefaultsAndLeaveOpeningPortfolioAndBrokerUnchanged()
    {
        var s = AumProjectionTests.Fixture();
        s = s with { Funds = [.. s.Funds, new("Global SA", .12, "Historical net NAV", true)] };
        AumRateReviewRow[] changes = [
            new(AumProjectionEngine.Equity, 0, .0817, new(2026, 9, 30), 1, "IAL"),
            new("Global SA", .12, .1144, new(2026, 9, 30), 2, "Glacier")];
        var updated = AumProjectionService.ApplyPilotRates(s, changes);
        Assert.Same(s.Holdings, updated.Holdings);
        Assert.Same(s.Periods, updated.Periods);
        Assert.Same(s.Accounts, updated.Accounts);
        Assert.Equal(s.AsOf, updated.AsOf);
        Assert.Equal(.0817, updated.Funds[0].Car);
        Assert.Equal(.1144, updated.Funds[^1].Car);
        Assert.Equal(0, s.Funds[0].Car);
        Assert.Equal(s.Funds[1], updated.Funds[1]);
        Assert.Throws<ValidationException>(() => AumProjectionService.ApplyPilotRates(s, [changes[0], changes[0]]));
        Assert.Throws<ValidationException>(() => AumProjectionService.ApplyPilotRates(s, [changes[0], changes[1] with { Fund = AumProjectionEngine.Broker }]));
    }

    [Fact]
    public void CsvUsesExplicitCurrencyAndInvariantFx()
    {
        Assert.Equal(Valuation.Positions, FundValuationService.ParsePositions("\uFEFFSecurity,Currency,Amount,Fx\r\nUSD-A,USD,50,1\r\nGBP-B,GBP,50,1.28"));
        Assert.Throws<ValidationException>(() => FundValuationService.ParsePositions("Security,Currency,Amount,Fx\nUSD-A,USD,50,1,00"));
    }
}
