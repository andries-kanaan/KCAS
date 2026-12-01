using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using Microsoft.EntityFrameworkCore;

namespace KCAS.Admin.Data;

public sealed record WrapRecord<T>(long Id, string Actor, DateTime RecordedUtc, T Input);
public sealed record WrapSecurity(string Key, string Name);
public sealed record WrapBook(string Revision, bool Archived, WrapSecurity[] Securities,
    WrapRecord<WrapAllocation>[] Allocations, WrapRecord<WrapScenario>[] Scenarios, WrapRecord<WrapClose>[] Closes);
public sealed record WrapReturnReport(WrapReturnRequest Request, WrapMonthReturn[] Effective, WrapMonthReturn[] Scenario, string? ScenarioName);

public sealed class FundWrapAllocationService(IDbContextFactory<ApplicationDbContext> factory)
{
    internal const string AllocationRecorded = "WrapAllocationRecorded";
    internal const string ScenarioSaved = "WrapScenarioSaved";
    internal const string CloseRecorded = "WrapCloseRecorded";

    public async Task<WrapBook> LoadAsync(int fundId, ClaimsPrincipal principal)
    {
        await using var db = await factory.CreateDbContextAsync();
        await FundModelService.Authorize(db, principal, false);
        var fund = await db.ModelFunds.AsNoTracking().SingleAsync(f => f.Id == fundId);
        var securities = await db.ModelSecurities.AsNoTracking().Where(s => s.Currency == fund.Currency)
            .OrderBy(s => s.Name).Select(s => new WrapSecurity(s.Key, s.Name)).ToArrayAsync();
        return await ReadBook(db, fund, securities);
    }

    public Task<long> RecordAllocationAsync(int fundId, string revision, WrapAllocation input, ClaimsPrincipal principal) =>
        AppendAsync(fundId, revision, AllocationRecorded, input with { Reference = input.Reference.Trim() }, principal);

    public Task<long> SaveScenarioAsync(int fundId, string revision, WrapScenario input, ClaimsPrincipal principal) =>
        AppendAsync(fundId, revision, ScenarioSaved, input with { Name = input.Name.Trim() }, principal);

    public Task<long> RecordCloseAsync(int fundId, string revision, WrapClose input, ClaimsPrincipal principal) =>
        AppendAsync(fundId, revision, CloseRecorded, input with { Reference = input.Reference.Trim() }, principal);

    private async Task<long> AppendAsync<T>(int fundId, string revision, string action, T input, ClaimsPrincipal principal)
    {
        await using var db = await factory.CreateDbContextAsync();
        var actor = await FundModelService.Authorize(db, principal, true);
        var fund = await db.ModelFunds.SingleAsync(f => f.Id == fundId);
        if (fund.Archived || fund.Revision != revision)
            throw new ValidationException("The fund changed or is archived. Reload the allocation register.");
        var securities = (await db.ModelSecurities.Where(s => s.Currency == fund.Currency).Select(s => s.Key).ToArrayAsync())
            .ToHashSet(StringComparer.Ordinal);
        var book = await ReadBook(db, fund, []);
        switch (input)
        {
            case WrapAllocation allocation:
                ValidateDateAndReference(allocation.EffectiveOn, allocation.Reference);
                ValidateWeights(allocation.Weights, securities);
                // A new same-day record is a correction. The original stays in the register.
                if (book.Allocations.FirstOrDefault(a => a.Input.EffectiveOn == allocation.EffectiveOn)?.Input is { } prior &&
                    prior.Reference == allocation.Reference)
                    throw new ValidationException("For a same-date correction, enter a new reference explaining the correction.");
                break;
            case WrapScenario scenario:
                if (scenario.Name.Length is < 1 or > 100) throw new ValidationException("Enter a scenario name (up to 100 characters).");
                ValidateWeights(scenario.Weights, securities);
                break;
            case WrapClose close:
                ValidateClose(close, securities);
                break;
            default:
                throw new InvalidOperationException("Unsupported fund allocation record.");
        }

        var row = new ModelEvent
        {
            FundId = fundId, Action = action, Actor = actor, AtUtc = DateTime.UtcNow,
            DetailJson = FundModelJson.Write(input)
        };
        db.ModelEvents.Add(row);
        fund.Revision = Guid.NewGuid().ToString("N");
        fund.UpdatedUtc = row.AtUtc;
        await db.SaveChangesAsync();
        return row.Id;
    }

    public async Task<WrapReturnReport> CalculateAsync(int fundId, WrapReturnRequest request, ClaimsPrincipal principal)
    {
        FundWrapReturns.Validate(request);
        await using var db = await factory.CreateDbContextAsync();
        await FundModelService.Authorize(db, principal, false);
        var fund = await db.ModelFunds.AsNoTracking().SingleAsync(f => f.Id == fundId);
        var book = await ReadBook(db, fund, []);
        var opening = request.FirstMonth.AddDays(-1);
        var lastClose = request.LastMonth.AddMonths(1).AddDays(-1);
        var historical = book.Allocations.GroupBy(a => a.Input.EffectiveOn).Select(g => g.First().Input);
        var firstAllocation = historical.Where(a => a.EffectiveOn <= opening).MaxBy(a => a.EffectiveOn);
        var allocations = historical.Where(a => a == firstAllocation || a.EffectiveOn > opening && a.EffectiveOn <= lastClose).ToArray();
        var scenario = request.ScenarioId is long id
            ? book.Scenarios.SingleOrDefault(s => s.Id == id)?.Input
                ?? throw new ValidationException("The selected scenario is not available for this fund.")
            : null;
        var selected = allocations.SelectMany(a => a.Weights.Holdings).Select(h => h.Security)
            .Concat(scenario?.Weights.Holdings.Select(h => h.Security) ?? []).Distinct().ToArray();
        var wanted = selected.ToHashSet(StringComparer.Ordinal);
        var histories = wanted.Count == 0 ? [] : (await db.ModelSecurities.AsNoTracking()
            .Where(s => s.Currency == fund.Currency).ToListAsync()).Where(s => wanted.Contains(s.Key)).ToArray();
        if (histories.Length != selected.Length)
            throw new ValidationException("A recorded security is missing or no longer has the wrap's currency.");
        var monthly = histories.ToDictionary(s => s.Key, s => FundModelJson.Read<List<ModelObservation>>(s.SeriesJson).ToDictionary(p => p.Month));
        // Corrections replace only the basis explicitly supplied for a security/date, retaining other sourced closes.
        var closes = book.Closes.GroupBy(r => r.Input.Date).ToDictionary(g => g.Key, g =>
            new WrapClose(g.Key, "", g.SelectMany(r => r.Input.Quotes).GroupBy(q => q.Security).Select(s =>
                new WrapQuote(s.Key, s.FirstOrDefault(q => q.Price.HasValue)?.Price,
                    s.FirstOrDefault(q => q.TotalReturnIndex.HasValue)?.TotalReturnIndex)).ToArray()));
        var calc = new FundWrapReturns(monthly, closes, request);
        return new(request, calc.Calculate(allocations),
            scenario is null ? [] : calc.Calculate([new(opening, scenario.Name, scenario.Weights)]), scenario?.Name);
    }

    internal static void ValidateWeights(WrapWeights weights, IReadOnlySet<string> available)
    {
        if (weights.CashPercent is < 0 or > 100 || weights.Holdings.Length > 150 ||
            weights.Holdings.Select(h => h.Security).Distinct(StringComparer.Ordinal).Count() != weights.Holdings.Length ||
            weights.Holdings.Any(h => h.Percent is <= 0 or > 100 || !available.Contains(h.Security)) ||
            weights.Holdings.Sum(h => h.Percent) + weights.CashPercent != 100m)
            throw new ValidationException("Use distinct same-currency securities with positive weights; holdings plus cash must total exactly 100%.");
    }

    internal static void ValidateClose(WrapClose close, IReadOnlySet<string> securities)
    {
        ValidateDateAndReference(close.Date, close.Reference);
        if (close.Quotes.Length is < 1 or > 150 ||
            close.Quotes.Select(q => q.Security).Distinct(StringComparer.Ordinal).Count() != close.Quotes.Length ||
            close.Quotes.Any(q => !securities.Contains(q.Security) || q.Price is null && q.TotalReturnIndex is null ||
               q.Price is <= 0 or > 1_000_000_000_000m || q.TotalReturnIndex is <= 0 or > 1_000_000_000_000m))
            throw new ValidationException("Enter distinct same-currency securities with a positive price or total-return index.");
    }

    internal static void ValidateDateAndReference(DateOnly date, string reference)
    {
        if (date.Year < 1990 || date > DateOnly.FromDateTime(DateTime.UtcNow))
            throw new ValidationException("Enter an actual date, not a future date.");
        if (reference.Length is < 1 or > 400)
            throw new ValidationException("Enter the evidence reference (up to 400 characters).");
    }

    private static async Task<WrapBook> ReadBook(ApplicationDbContext db, ModelFund fund, WrapSecurity[] securities)
    {
        var records = await db.ModelEvents.AsNoTracking().Where(e => e.FundId == fund.Id &&
                (e.Action == AllocationRecorded || e.Action == ScenarioSaved || e.Action == CloseRecorded))
            .OrderByDescending(e => e.Id).ToArrayAsync();
        return new(fund.Revision, fund.Archived, securities, Read<WrapAllocation>(AllocationRecorded),
            Read<WrapScenario>(ScenarioSaved), Read<WrapClose>(CloseRecorded));

        WrapRecord<T>[] Read<T>(string action) => records.Where(r => r.Action == action)
            .Select(r => new WrapRecord<T>(r.Id, r.Actor, r.AtUtc, FundModelJson.Read<T>(r.DetailJson))).ToArray();
    }
}
