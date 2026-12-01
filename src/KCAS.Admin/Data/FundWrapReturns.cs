using System.ComponentModel.DataAnnotations;
using System.Globalization;

namespace KCAS.Admin.Data;

public sealed record WrapWeight(string Security, decimal Percent);
public sealed record WrapWeights(decimal CashPercent, WrapWeight[] Holdings);
public sealed record WrapAllocation(DateOnly EffectiveOn, string Reference, WrapWeights Weights);
public sealed record WrapScenario(string Name, WrapWeights Weights);
public sealed record WrapQuote(string Security, decimal? Price, decimal? TotalReturnIndex);
public sealed record WrapClose(DateOnly Date, string Reference, WrapQuote[] Quotes);
public sealed record WrapReturnRequest(DateOnly FirstMonth, DateOnly LastMonth, bool TotalReturn, bool AllowEstimates,
    decimal AnnualCashPercent, decimal? AnnualWrapFeePercent, string FeeReference, long? ScenarioId);
public sealed record WrapMonthReturn(DateOnly MonthEnd, double? Gross, double? FeeDrag, double? Net,
    bool Estimated, DateOnly[] Changes, string Detail);

internal sealed class FundWrapReturns(
    IReadOnlyDictionary<string, Dictionary<string, ModelObservation>> monthly,
    IReadOnlyDictionary<DateOnly, WrapClose> closes,
    WrapReturnRequest request)
{
    private readonly double cashRate = (double)request.AnnualCashPercent / 100;
    private readonly double? fee = (double?)request.AnnualWrapFeePercent / 100;

    public WrapMonthReturn[] Calculate(IReadOnlyList<WrapAllocation> allocations)
    {
        var result = new List<WrapMonthReturn>();
        var ordered = allocations.OrderBy(a => a.EffectiveOn).ToArray();
        for (var month = request.FirstMonth; month <= request.LastMonth; month = month.AddMonths(1))
        {
            var opening = month.AddDays(-1);
            var end = month.AddMonths(1).AddDays(-1);
            var active = ordered.LastOrDefault(a => a.EffectiveOn <= opening);
            var changes = ordered.Where(a => a.EffectiveOn > opening && a.EffectiveOn <= end).ToArray();
            var changeDates = changes.Select(a => a.EffectiveOn).ToArray();
            var estimates = new SortedSet<DateOnly>();
            try
            {
                if (active is null) throw new MissingEvidence("No effective allocation at the opening close.");
                var start = opening;
                var growth = 1d;
                foreach (var next in changes)
                {
                    growth *= Index(active, next.EffectiveOn, estimates) / Index(active, start, estimates);
                    start = next.EffectiveOn;
                    active = next;
                }
                if (start < end) growth *= Index(active, end, estimates) / Index(active, start, estimates);
                var net = fee is double annualFee ? growth * Accrual(-annualFee, opening, end) - 1 : (double?)null;
                var detail = estimates.Count == 0 ? "" : "Interpolated close: " + string.Join(", ", estimates.Select(DateText));
                result.Add(new(end, growth - 1, net is null ? null : growth - 1 - net, net, estimates.Count > 0, changeDates, detail));
            }
            catch (MissingEvidence ex)
            {
                result.Add(new(end, null, null, null, false, changeDates, ex.Message));
            }
        }
        return result.ToArray();
    }

    // Units are set at the effective close. Later month boundaries value those same units rather than resetting the weights.
    private double Index(WrapAllocation allocation, DateOnly date, SortedSet<DateOnly> estimates)
    {
        var origin = allocation.EffectiveOn;
        if (date == origin) return 1;
        var value = (double)allocation.Weights.CashPercent / 100 * Accrual(cashRate, origin, date);
        foreach (var weight in allocation.Weights.Holdings)
            value += (double)weight.Percent / 100 * Quote(weight.Security, date, estimates) / Quote(weight.Security, origin, estimates);
        if (!double.IsFinite(value) || value <= 0) throw new MissingEvidence("The allocation could not be valued.");
        return value;
    }

    private double Quote(string security, DateOnly date, SortedSet<DateOnly> estimates)
    {
        if (closes.TryGetValue(date, out var close) && close.Quotes.FirstOrDefault(q => q.Security == security) is { } row)
        {
            var exact = request.TotalReturn ? row.TotalReturnIndex : row.Price;
            if (exact > 0) return (double)exact.Value;
        }
        var first = new DateOnly(date.Year, date.Month, 1);
        var end = first.AddMonths(1).AddDays(-1);
        if (date == end) return Monthly(security, date);
        if (!request.AllowEstimates)
            throw new MissingEvidence($"{security}: missing {Basis} at the {DateText(date)} rebalance close.");

        var previous = first.AddDays(-1);
        var startValue = Monthly(security, previous);
        var endValue = Monthly(security, end);
        estimates.Add(date);
        return startValue * Math.Pow(endValue / startValue, (date.DayNumber - previous.DayNumber) / (double)(end.DayNumber - previous.DayNumber));
    }

    private double Monthly(string security, DateOnly date)
    {
        if (monthly.TryGetValue(security, out var series) && series.TryGetValue(date.ToString("yyyy-MM", CultureInfo.InvariantCulture), out var row))
        {
            var value = request.TotalReturn ? row.TotalReturnIndex : row.Price;
            if (value is > 0 && double.IsFinite(value.Value)) return value.Value;
        }
        throw new MissingEvidence($"{security}: missing month-end {Basis} for {date:yyyy-MM}.");
    }

    private string Basis => request.TotalReturn ? "total-return index" : "price";
    private static string DateText(DateOnly d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    private static double Accrual(double annual, DateOnly from, DateOnly to) => Math.Pow(1 + annual, (to.DayNumber - from.DayNumber) / 365d);
    private sealed class MissingEvidence(string message) : Exception(message);

    public static void Validate(WrapReturnRequest request)
    {
        if (request.FirstMonth.Year < 1990 || request.FirstMonth.Day != 1 || request.LastMonth.Day != 1 ||
            request.LastMonth < request.FirstMonth || request.LastMonth > new DateOnly(DateTime.UtcNow.Year, DateTime.UtcNow.Month, 1).AddMonths(-1) ||
            request.LastMonth >= request.FirstMonth.AddMonths(240))
            throw new ValidationException("Select up to 240 completed calendar months.");
        if (request.AnnualCashPercent is < -50 or > 100 || request.AnnualWrapFeePercent is < 0 or > 25)
            throw new ValidationException("Check the annual cash return and wrap fee percentages.");
        if ((request.AnnualWrapFeePercent.HasValue && string.IsNullOrWhiteSpace(request.FeeReference)) || request.FeeReference.Length > 400)
            throw new ValidationException("Enter the fee basis or assumption (up to 400 characters).");
    }
}
