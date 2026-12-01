using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Security.Claims;
using Microsoft.EntityFrameworkCore;

namespace KCAS.Admin.Data;

public sealed record FundValuationPosition(string Security, string Currency, decimal Amount, decimal Fx);
public sealed record FundValuationInput(DateOnly AsOf, string Source, decimal Cash, decimal OtherNetAssets, decimal StatementTotal,
    decimal? Nav, double? ForecastCar, string CarBasis, string FeeReference, FundValuationPosition[] Positions);
public sealed record FundValuationRecord(long Id, string Actor, DateTime PublishedUtc, string Currency, FundValuationInput Input);
public sealed record FundValuationReview(string Stamp, decimal Holdings, decimal Difference, string[] Notes, string[] Blockers);
public sealed record FundValuationPerformance(FundValuationRecord Record, double? MonthlyReturn, double? NavCar);

public sealed class FundValuationService(IDbContextFactory<ApplicationDbContext> factory)
{
    internal const string Published = "FundValuationPublished";
    internal sealed record PublishedInput(string Currency, FundValuationInput Input);
    public const string HistoricalNet = "Historical net NAV";
    public const string EquityLegacyNet = "Historical net NAV (legacy EO fee basis)";

    // Only the pilot funds have a reviewed mapping to the AUM engine's fee conventions.
    internal static (string Fund, string Basis, string Currency)? AumMapping(string name)
        => name.Trim().ToUpperInvariant() switch
        {
            "EQUITY OFFSHORE" or "EQUITIES OFFSHORE" => (AumProjectionEngine.Equity, EquityLegacyNet, "USD"),
            "GLOBAL SA" => ("Global SA", HistoricalNet, "ZAR"),
            _ => null
        };

    public static FundValuationPerformance[] Performance(IEnumerable<FundValuationRecord> records)
    {
        var chronological = records.Where(r => r.Input.Nav > 0)
            .GroupBy(r => (r.Input.AsOf.Year, r.Input.AsOf.Month))
            .Select(g => g.OrderByDescending(r => r.Input.AsOf).ThenByDescending(r => r.Id).First())
            .OrderBy(r => r.Input.AsOf).ToArray();
        var result = new List<FundValuationPerformance>();
        FundValuationRecord? first = null, last = null;
        foreach (var row in chronological)
        {
            int Month(DateOnly d) => d.Year * 12 + d.Month;
            if (last is null || last.Currency != row.Currency || Month(row.Input.AsOf) - Month(last.Input.AsOf) != 1)
            {
                first = row;
                result.Add(new(row, null, null));
            }
            else
            {
                var months = Month(row.Input.AsOf) - Month(first!.Input.AsOf);
                var ratio = (double)(row.Input.Nav!.Value / first.Input.Nav!.Value);
                result.Add(new(row, (double)(row.Input.Nav.Value / last.Input.Nav!.Value) - 1,
                    months >= 12 ? Math.Pow(ratio, 12d / months) - 1 : null));
            }
            last = row;
        }
        return result.ToArray();
    }

    public async Task<FundValuationRecord[]> HistoryAsync(int fundId, ClaimsPrincipal user)
    {
        await using var db = await factory.CreateDbContextAsync();
        await FundModelService.Authorize(db, user, false);
        return (await db.ModelEvents.AsNoTracking().Where(x => x.FundId == fundId && x.Action == Published)
            .OrderByDescending(x => x.Id).Take(100).ToListAsync()).Select(Read).ToArray();
    }

    public async Task<FundValuationReview> ReviewAsync(int fundId, FundValuationInput input, ClaimsPrincipal user)
    {
        await using var db = await factory.CreateDbContextAsync();
        await FundModelService.Authorize(db, user, true);
        var fund = await db.ModelFunds.AsNoTracking().SingleAsync(x => x.Id == fundId);
        return await ReviewAsync(db, fund, input);
    }

    public async Task<long> PublishAsync(int fundId, FundValuationInput input, string stamp, ClaimsPrincipal user)
    {
        await using var db = await factory.CreateDbContextAsync();
        var actor = await FundModelService.Authorize(db, user, true);
        var fund = await db.ModelFunds.SingleAsync(x => x.Id == fundId);
        var review = await ReviewAsync(db, fund, input);
        if (review.Blockers.Length != 0 || review.Stamp != stamp)
            throw new ValidationException("Preview the valuation again and resolve any blockers before publishing.");
        var row = new ModelEvent { Action = Published, FundId = fundId, Actor = actor, AtUtc = DateTime.UtcNow,
            DetailJson = FundModelJson.Write(new PublishedInput(fund.Currency, input)) };
        db.ModelEvents.Add(row);
        // An optimistic concurrency check also prevents two editors from publishing against the same review.
        fund.Revision = Guid.NewGuid().ToString("N");
        fund.UpdatedUtc = row.AtUtc;
        await db.SaveChangesAsync();
        return row.Id;
    }

    internal static async Task<FundValuationRecord> LoadAsync(ApplicationDbContext db, int fundId, long id)
    {
        var row = await db.ModelEvents.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id && x.FundId == fundId && x.Action == Published)
            ?? throw new ValidationException("This published valuation is not available for the selected fund.");
        return Read(row);
    }

    internal static async Task<(ModelFund Fund, FundValuationRecord Record)[]> PilotRatesAsync(ApplicationDbContext db, DateOnly through)
    {
        var funds = await db.ModelFunds.AsNoTracking().Where(x => !x.Archived).ToListAsync();
        var result = new List<(ModelFund, FundValuationRecord)>();
        foreach (var group in funds.Where(f => AumMapping(f.Name) is { } a && f.Currency == a.Currency).GroupBy(f => AumMapping(f.Name)!.Value.Fund))
        {
            var candidates = new List<(ModelFund Fund, FundValuationRecord Record)>();
            foreach (var f in group)
            {
                var records = await db.ModelEvents.AsNoTracking().Where(x => x.FundId == f.Id && x.Action == Published).ToListAsync();
                var latest = records.Select(Read).Where(r => r.Input.AsOf <= through).OrderByDescending(r => r.Input.AsOf)
                    .ThenByDescending(r => r.Id).FirstOrDefault();
                if (latest is not null && latest.Currency == f.Currency && latest.Input.ForecastCar.HasValue &&
                    latest.Input.CarBasis == AumMapping(f.Name)!.Value.Basis)
                    candidates.Add((f, latest));
            }
            if (candidates.Count > 1) throw new ValidationException($"More than one workspace has published {group.Key}. Resolve the fund mapping first.");
            result.AddRange(candidates);
        }
        return result.ToArray();
    }

    private static FundValuationRecord Read(ModelEvent row)
    {
        var data = FundModelJson.Read<PublishedInput>(row.DetailJson);
        return new(row.Id, row.Actor, row.AtUtc, data.Currency, data.Input);
    }

    private static async Task<FundValuationReview> ReviewAsync(ApplicationDbContext db, ModelFund fund, FundValuationInput input)
    {
        var registered = await db.ModelSecurities.AsNoTracking().Select(s => new { s.Key, s.Currency }).ToListAsync();
        var review = Validate(fund, input, registered.ToDictionary(x => x.Key, x => x.Currency, StringComparer.Ordinal));
        var history = await db.ModelEvents.AsNoTracking().Where(x => x.FundId == fund.Id && x.Action == Published)
            .OrderByDescending(x => x.Id).Take(100).ToListAsync();
        var predecessor = history.Select(Read).FirstOrDefault(x => x.Input.AsOf == input.AsOf);
        var notes = predecessor is null ? review.Notes : review.Notes.Append(
            $"Corrects valuation #{predecessor.Id}: statement total {predecessor.Input.StatementTotal:N2} to {input.StatementTotal:N2}.").ToArray();
        var blockers = predecessor?.Input is { } old && FundModelJson.Write(old) == FundModelJson.Write(input)
            ? review.Blockers.Append("This exact valuation has already been published.").ToArray() : review.Blockers;
        return review with { Notes = notes, Blockers = blockers };
    }

    internal static FundValuationReview Validate(ModelFund fund, FundValuationInput input, IReadOnlyDictionary<string, string> registered)
    {
        List<string> blockers = [];
        List<string> notes = [];
        if (fund.Archived) blockers.Add("The fund is archived.");
        if (input.AsOf.Year < 1990 || input.AsOf > DateOnly.FromDateTime(DateTime.UtcNow)) blockers.Add("Use an actual statement date.");
        if (string.IsNullOrWhiteSpace(input.Source) || input.Source.Length > 400) blockers.Add("Enter a statement reference (up to 400 characters).");
        if (input.Cash is < 0 or > 1_000_000_000_000m || input.StatementTotal is <= 0 or > 1_000_000_000_000m ||
            input.OtherNetAssets is < -1_000_000_000_000m or > 1_000_000_000_000m)
            blockers.Add("Check the cash, other assets/liabilities and statement total.");
        if (input.OtherNetAssets != 0) notes.Add("Other net assets are reconciled but are not eligible for optimisation.");
        if (input.Nav is <= 0 or > 1_000_000_000m) blockers.Add("Unit NAV must be positive.");
        if (input.FeeReference is null || input.FeeReference.Length > 400) blockers.Add("Fee reference is limited to 400 characters.");
        if (input.ForecastCar is double car &&
            (!double.IsFinite(car) || car is < -.8 or > 2 || input.Nav is null || string.IsNullOrWhiteSpace(input.FeeReference) ||
             AumMapping(fund.Name)?.Basis != input.CarBasis || AumMapping(fund.Name)?.Currency != fund.Currency))
            blockers.Add("A forecast default needs a pilot fund, its supported historical net fee basis, an evidenced NAV and a fee reference.");
        decimal holdings = 0;
        if (input.Positions is not { Length: > 0 and <= 150 })
            blockers.Add("Enter between 1 and 150 holdings.");
        else
        {
            var used = new HashSet<string>(StringComparer.Ordinal);
            foreach (var p in input.Positions)
            {
                if (p is null || string.IsNullOrWhiteSpace(p.Security) || !used.Add(p.Security) ||
                    !registered.TryGetValue(p.Security, out var currency) || currency != p.Currency)
                {
                    blockers.Add("Each holding needs a distinct registered security in its recorded currency.");
                    continue;
                }
                if (p.Amount is < 0 or > 1_000_000_000_000m || p.Fx is <= 0 or > 100_000m || (p.Currency == fund.Currency && p.Fx != 1))
                {
                    blockers.Add($"Invalid amount or FX for {p.Security}.");
                    continue;
                }
                holdings += decimal.Round(p.Amount * p.Fx, 2, MidpointRounding.AwayFromZero);
            }
        }
        var difference = input.Cash is >= 0 and <= 1_000_000_000_000m && input.StatementTotal is > 0 and <= 1_000_000_000_000m &&
            input.OtherNetAssets is >= -1_000_000_000_000m and <= 1_000_000_000_000m
            ? holdings + input.Cash + input.OtherNetAssets - input.StatementTotal : 0;
        if (difference is < -.01m or > .01m) blockers.Add($"Holdings, cash and other net assets differ from the statement by {difference:N2} {fund.Currency}.");
        return new(blockers.Count == 0 ? FundModelService.Hash(fund.Revision + FundModelJson.Write(input)) : "",
            holdings, difference, notes.ToArray(), blockers.Distinct().ToArray());
    }

    public static FundValuationPosition[] ParsePositions(string text)
    {
        if (text.Length > 50_000) throw new ValidationException("The holdings table exceeds 50 KB.");
        var rows = text.Replace("\r", "").Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (rows.Length < 2 || rows.Length > 151 || !rows[0].TrimStart('\uFEFF').Equals("Security,Currency,Amount,Fx", StringComparison.OrdinalIgnoreCase))
            throw new ValidationException("Use columns Security,Currency,Amount,Fx with decimal points (up to 150 holdings).");
        return rows.Skip(1).Select(row =>
        {
            var fields = row.Split(',', StringSplitOptions.TrimEntries);
            if (fields.Length != 4 || !decimal.TryParse(fields[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var amount) ||
                !decimal.TryParse(fields[3], NumberStyles.Float, CultureInfo.InvariantCulture, out var fx))
                throw new ValidationException("Invalid holdings row. Use an unformatted amount and FX.");
            return new FundValuationPosition(fields[0], fields[1], amount, fx);
        }).ToArray();
    }
}
