using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using Microsoft.EntityFrameworkCore;

namespace KCAS.Admin.Data;

public sealed record WrapHistoryInput(string Security, decimal Return, string Source);
public sealed record WrapHistoryMonth(DateOnly MonthEnd, decimal WorkbookReturn, string Cell, WrapHistoryInput[] Inputs);
public sealed record WrapHistoryImport(string Reference, DateOnly BaseDate, decimal BaseIndex, DateOnly RecordedThrough,
    WrapWeights ModelWeights, decimal AnnualFeePercent, WrapHistoryMonth[] Months, decimal UnallocatedPercent = 0);
public sealed record WrapHistoryRow(WrapHistoryMonth Source, decimal Index, decimal Return, bool Calculated);
public sealed record WrapHistoryRecord(long Id, string Actor, DateTime SavedUtc, WrapHistoryImport Input, WrapHistoryRow[] Rows);

public sealed class FundWrapHistoryService(IDbContextFactory<ApplicationDbContext> factory)
{
    internal const string Saved = "WrapWorkbookHistorySaved";

    public async Task<WrapHistoryRecord?> LoadAsync(int fundId, ClaimsPrincipal principal)
    {
        await using var db = await factory.CreateDbContextAsync();
        await FundModelService.Authorize(db, principal, false);
        var row = await db.ModelEvents.AsNoTracking().Where(e => e.FundId == fundId && e.Action == Saved)
            .OrderByDescending(e => e.Id).FirstOrDefaultAsync();
        if (row is null) return null;
        var input = FundModelJson.Read<WrapHistoryImport>(row.DetailJson);
        return new(row.Id, row.Actor, row.AtUtc, input, Calculate(input));
    }

    public async Task<long> SaveAsync(int fundId, string revision, WrapHistoryImport input, ClaimsPrincipal principal)
    {
        await using var db = await factory.CreateDbContextAsync();
        var actor = await FundModelService.Authorize(db, principal, true);
        var fund = await db.ModelFunds.SingleAsync(f => f.Id == fundId);
        if (fund.Archived || fund.Revision != revision)
            throw new ValidationException("The fund changed or is archived. Reload before importing its history.");
        var keys = (await db.ModelSecurities.Where(s => s.Currency == fund.Currency).Select(s => s.Key).ToArrayAsync()).ToHashSet(StringComparer.Ordinal);
        Validate(input, keys);
        var json = FundModelJson.Write(input);
        var prior = await db.ModelEvents.AsNoTracking().Where(e => e.FundId == fundId && e.Action == Saved)
            .OrderByDescending(e => e.Id).Select(e => new { e.Id, e.DetailJson }).FirstOrDefaultAsync();
        if (prior?.DetailJson == json) return prior.Id;
        var row = new ModelEvent { FundId = fundId, Action = Saved, Actor = actor, AtUtc = DateTime.UtcNow, DetailJson = json };
        db.ModelEvents.Add(row);
        fund.Revision = Guid.NewGuid().ToString("N");
        fund.UpdatedUtc = row.AtUtc;
        await db.SaveChangesAsync();
        return row.Id;
    }

    internal static void Validate(WrapHistoryImport input, IReadOnlySet<string> keys)
    {
        // Only the worksheet calculation can leave a zero-contribution portion unallocated.
        FundWrapAllocationService.ValidateWeights(input.ModelWeights with { CashPercent = input.UnallocatedPercent }, keys);
        _ = Calculate(input);
    }

    internal static WrapHistoryRow[] Calculate(WrapHistoryImport input)
    {
        if (string.IsNullOrWhiteSpace(input.Reference) || input.Reference.Length > 400 ||
            input.BaseDate.Year < 1990 || input.BaseDate.Day != DateTime.DaysInMonth(input.BaseDate.Year, input.BaseDate.Month) ||
            input.BaseIndex is <= 0 or > 1_000_000 || input.Months.Length is < 1 or > 480 ||
            input.ModelWeights.CashPercent != 0 || input.UnallocatedPercent is < 0 or >= 100 ||
            input.ModelWeights.Holdings.Sum(h => h.Percent) + input.UnallocatedPercent != 100m ||
            input.AnnualFeePercent is < 0 or > 25 ||
            !input.Months.Any(m => m.MonthEnd == input.RecordedThrough) || input.RecordedThrough >= input.Months[^1].MonthEnd)
            throw new ValidationException("Enter valid fixed weights, a source, base month-end and recorded cutoff. Holdings and explicitly unallocated weight must total 100%.");
        var weights = input.ModelWeights.Holdings.ToDictionary(x => x.Security, x => x.Percent / 100, StringComparer.Ordinal);
        var cutoff = new DateOnly(DateTime.UtcNow.Year, DateTime.UtcNow.Month, 1);
        var rows = new List<WrapHistoryRow>();
        var value = input.BaseIndex;
        var previous = input.BaseDate;
        foreach (var month in input.Months)
        {
            var expected = new DateOnly(previous.Year, previous.Month, 1).AddMonths(2).AddDays(-1);
            if (month.MonthEnd != expected || month.MonthEnd >= cutoff ||
                !ValidReturn(month.WorkbookReturn) || string.IsNullOrWhiteSpace(month.Cell) || month.Cell.Length > 120)
                throw new ValidationException("Use consecutive completed months with a valid workbook return and cell reference.");
            var calculated = month.MonthEnd > input.RecordedThrough;
            var rate = month.WorkbookReturn;
            if (calculated)
            {
                if (month.Inputs.Length != weights.Count ||
                    !month.Inputs.Select(m => m.Security).ToHashSet(StringComparer.Ordinal).SetEquals(weights.Keys) ||
                    month.Inputs.Any(m => !ValidReturn(m.Return) || string.IsNullOrWhiteSpace(m.Source) || m.Source.Length > 400))
                    throw new ValidationException("Every model month needs a sourced return for each weighted security.");
                rate = month.Inputs.Sum(m => m.Return * weights[m.Security]) - input.AnnualFeePercent / 1200m;
            }
            else if (month.Inputs.Length != 0) throw new ValidationException("Recorded months must not contain model inputs.");
            if (!ValidReturn(rate)) throw new ValidationException("Calculated return is outside the supported range.");
            value *= 1 + rate;
            if (value is <= 0 or > 1_000_000_000_000_000m) throw new ValidationException("The linked index is outside the supported range.");
            rows.Add(new(month, value, rate, calculated));
            previous = month.MonthEnd;
        }
        return rows.ToArray();
    }

    private static bool ValidReturn(decimal value) => value is > -1 and <= 10;
}
