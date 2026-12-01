using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using Microsoft.EntityFrameworkCore;

namespace KCAS.Admin.Data;

public sealed record FundNavPoint(DateOnly AsOf, decimal Nav, string Basis, string Source);
public sealed record FundNavHistoryInput(string Currency, FundNavPoint[] Points);
public sealed record FundNavHistoryRow(FundNavPoint Point, bool MonthlyClose, decimal? Return, decimal? Car);
public sealed record FundNavHistoryRecord(long Id, FundNavHistoryRow[] Rows);

public sealed class FundNavHistoryService(IDbContextFactory<ApplicationDbContext> factory)
{
    internal const string Saved = "FundNavHistorySaved";

    public async Task<FundNavHistoryRecord?> LoadAsync(int fundId, ClaimsPrincipal principal)
    {
        await using var db = await factory.CreateDbContextAsync();
        await FundModelService.Authorize(db, principal, false);
        var row = await db.ModelEvents.AsNoTracking().Where(e => e.FundId == fundId && e.Action == Saved)
            .OrderByDescending(e => e.Id).FirstOrDefaultAsync();
        return row is null ? null : new(row.Id, Calculate(FundModelJson.Read<FundNavHistoryInput>(row.DetailJson)));
    }

    public async Task<long> SaveAsync(int fundId, string revision, FundNavHistoryInput input, ClaimsPrincipal principal)
    {
        await using var db = await factory.CreateDbContextAsync();
        var actor = await FundModelService.Authorize(db, principal, true);
        var fund = await db.ModelFunds.SingleAsync(f => f.Id == fundId);
        if (fund.Archived || fund.Revision != revision || input.Currency != fund.Currency)
            throw new ValidationException("The fund or its currency changed, or the fund is archived.");
        _ = Calculate(input);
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

    public static FundNavHistoryRow[] Calculate(FundNavHistoryInput input)
    {
        if (input.Points.Length is < 1 or > 1500 || input.Points.Any(p => p.AsOf.Year < 1990 ||
                p.AsOf > DateOnly.FromDateTime(DateTime.UtcNow) || p.Nav is <= 0 or > 1_000_000 ||
                string.IsNullOrWhiteSpace(p.Basis) || p.Basis.Length > 100 ||
                string.IsNullOrWhiteSpace(p.Source) || p.Source.Length > 400) ||
            input.Points.Select(p => (p.Basis, p.AsOf)).Distinct().Count() != input.Points.Length)
            throw new ValidationException("Use unique, dated, positive NAV observations with a basis and source.");

        var rows = new List<FundNavHistoryRow>();
        foreach (var basis in input.Points.GroupBy(p => p.Basis))
        {
            FundNavPoint? previous = null, start = null;
            foreach (var month in basis.OrderBy(p => p.AsOf).GroupBy(p => Month(p.AsOf)))
            {
                var close = month.Last();
                foreach (var additional in month.SkipLast(1)) rows.Add(new(additional, false, null, null));
                if (previous is null || Month(previous.AsOf) + 1 != month.Key)
                {
                    start = close;
                    previous = null;
                }
                var months = month.Key - Month(start!.AsOf);
                decimal? car = months >= 12 ? (decimal)(Math.Pow((double)(close.Nav / start.Nav), 12d / months) - 1) : null;
                rows.Add(new(close, true, previous is null ? null : close.Nav / previous.Nav - 1, car));
                previous = close;
            }
        }
        return rows.OrderBy(r => r.Point.AsOf).ThenBy(r => r.Point.Basis, StringComparer.Ordinal).ToArray();
    }

    private static int Month(DateOnly date) => date.Year * 12 + date.Month;
}
