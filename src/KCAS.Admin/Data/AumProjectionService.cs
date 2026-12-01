using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using System.Text.Json;
using KCAS.Admin.Security;
using Microsoft.EntityFrameworkCore;

namespace KCAS.Admin.Data;

public sealed record AumSnapshotInfo(long Id, string Source, DateOnly AsOf, int Holdings, double Opening, AumFund[] Funds, AumRunAssumptions Assumptions);
public sealed record AumSavedRunInfo(long Id, DateTime At, string Actor, string Name);
public sealed record AumRateReviewRow(string Fund, double PreviousCar, double ProposedCar, DateOnly AsOf, long ValuationId, string Source);
public sealed record AumBaselineCoverage(string Fund, int Holdings, double Opening);
public sealed record AumBaselineReview(string Stamp, DateOnly OpeningAsOf, DateOnly RatesThrough, AumRateReviewRow[] Rates,
    AumBaselineCoverage[] Coverage, string[] Blockers);
public sealed record AumSavedProjection(int EngineVersion, long SnapshotId, string SourceHash, DateOnly AsOf, string Name,
    string Source, AumFund[] DefaultRates, Dictionary<string, double> Overrides, AumProjectionResult Defaults, AumProjectionResult Active)
{
    public AumRunAssumptions? Assumptions { get; init; }
}

public sealed record AumRunAssumptions(double MonthlyFeeIncome, double FeeBaseAum, double BrokerShare, double BrokerCost, double PdfIncomeShare,
    double OffshorePdfEnabled, double SaHurdle, double SaEffectiveRate, double UsCpi2025, double FutureUsCpi,
    double SupportThreshold, double SupportRate, double RetirementRate, int RecoveryMonth, double RecoveryShare, double RecoveryCar,
    AumBusinessBaseline? BusinessBaseline, AumMortalityBasis? MortalityBasis, AumFeeTerms[] FeeTerms)
{
    public static AumRunAssumptions From(AumSnapshot s) => new(s.MonthlyFeeIncome, s.FeeBaseAum, s.BrokerShare, s.BrokerWrapperCost,
        s.PdfIncomeShare, s.OffshorePdfEnabled, s.SaHurdle, s.SaPdfRate, s.UsCpi2025, s.FutureUsCpi, s.SupportThreshold, s.SupportRate,
        s.RetirementRate, s.RecoveryMonth, s.RecoveryShare, s.RecoveryCar, s.BusinessBaseline, s.MortalityBasis, s.FeeTerms);
}

public sealed class AumProjectionService(IDbContextFactory<ApplicationDbContext> factory)
{
    public const int MaxSnapshotBytes = 12 * 1024 * 1024;
    private const string SnapshotEvent = "AumProjectionSnapshot";
    private const string RunEvent = "AumProjectionRun";
    private const string RunNameEvent = "AumProjectionRunName";

    public async Task<AumSnapshotInfo?> LatestAsync(ClaimsPrincipal user)
    {
        await using var db = await factory.CreateDbContextAsync();
        await RequireViewerAsync(db, user);
        var row = await db.ModelEvents.AsNoTracking().Where(e => e.Action == SnapshotEvent).OrderByDescending(e => e.Id).FirstOrDefaultAsync();
        return row is null ? null : Info(row.Id, Parse(row.DetailJson));
    }

    public async Task<AumSnapshotInfo> ImportAsync(string json, ClaimsPrincipal user)
    {
        await using var db = await factory.CreateDbContextAsync();
        var actor = await RequireAdministratorAsync(db, user);
        if (System.Text.Encoding.UTF8.GetByteCount(json) > MaxSnapshotBytes) throw new ValidationException("Snapshot exceeds 12 MB.");
        var snapshot = Parse(json);
        AumProjectionEngine.Run(snapshot);
        var entry = new ModelEvent { Action = SnapshotEvent, Actor = actor, AtUtc = DateTime.UtcNow, DetailJson = FundModelJson.Write(snapshot) };
        db.ModelEvents.Add(entry);
        await db.SaveChangesAsync();
        return Info(entry.Id, snapshot);
    }

    public async Task<AumBaselineReview> ReviewFundRatesAsync(long snapshotId, DateOnly through, ClaimsPrincipal user)
    {
        await using var db = await factory.CreateDbContextAsync();
        await RequireAdministratorAsync(db, user);
        return (await ReviewFundRatesAsync(db, snapshotId, through)).Review;
    }

    public async Task<AumSnapshotInfo> PublishFundRatesAsync(long snapshotId, DateOnly through, string stamp, ClaimsPrincipal user)
    {
        await using var db = await factory.CreateDbContextAsync();
        var actor = await RequireAdministratorAsync(db, user);
        await using var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
        var (review, s) = await ReviewFundRatesAsync(db, snapshotId, through);
        if (review.Blockers.Length != 0 || review.Stamp != stamp)
            throw new ValidationException("The baseline or its source valuations changed. Review again before publishing.");
        s = ApplyPilotRates(s, review.Rates);
        s = s with { Source = $"KCAS fund rates through {through:yyyy-MM-dd}; opening portfolio {s.AsOf:yyyy-MM-dd}",
            SourceHash = FundModelService.Hash(FundModelJson.Write(new { s.SourceHash, snapshotId, review.Rates })) };
        AumProjectionEngine.Run(s);
        var entry = new ModelEvent { Action = SnapshotEvent, Actor = actor, AtUtc = DateTime.UtcNow, DetailJson = FundModelJson.Write(s) };
        db.ModelEvents.Add(entry);
        await db.SaveChangesAsync();
        FundModelService.Audit(db, null, "AumBaselinePublished", actor, new { entry.Id, PreviousSnapshot = snapshotId, review.OpeningAsOf, review.RatesThrough, review.Rates });
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        return Info(entry.Id, s);
    }

    private static async Task<(AumBaselineReview Review, AumSnapshot Snapshot)> ReviewFundRatesAsync(ApplicationDbContext db, long snapshotId, DateOnly through)
    {
        var current = await db.ModelEvents.AsNoTracking().Where(x => x.Action == SnapshotEvent).OrderByDescending(x => x.Id).FirstOrDefaultAsync()
            ?? throw new ValidationException("Import the initial opening portfolio and schedules first.");
        if (current.Id != snapshotId) throw new ValidationException("A different AUM baseline has been published. Reload it before reviewing rates.");
        var s = Parse(current.DetailJson);
        if (through.Year < 2000 || through > DateOnly.FromDateTime(DateTime.UtcNow))
            throw new ValidationException("Select a completed rate reference date.");
        var available = await FundValuationService.PilotRatesAsync(db, through);
        var rates = new List<AumRateReviewRow>();
        var blockers = new List<string>();
        foreach (var name in new[] { AumProjectionEngine.Equity, "Global SA" })
        {
            var fund = s.Funds.SingleOrDefault(f => f.Name == name);
            var record = available.FirstOrDefault(x => FundValuationService.AumMapping(x.Fund.Name)?.Fund == name).Record;
            if (fund is null || record?.Input.ForecastCar is not double rate || through.DayNumber - record.Input.AsOf.DayNumber > 45)
            {
                blockers.Add($"{name}: no compatible published NAV and CAR dated within 45 days of the rate reference date.");
                continue;
            }
            rates.Add(new(name, fund.Car, rate, record.Input.AsOf, record.Id, record.Input.Source));
        }
        if (rates.Count == 2 && rates.All(x => x.PreviousCar == x.ProposedCar)) blockers.Add("The two pilot rates already match the active defaults.");
        var coverage = s.Holdings.GroupBy(x => x.Fund).Select(g => new AumBaselineCoverage(s.Funds[g.Key].Name, g.Count(), g.Sum(x => x.Opening)))
            .OrderByDescending(x => x.Opening).ToArray();
        return (new(FundModelService.Hash(FundModelJson.Write(new { snapshotId, through, rates })), s.AsOf, through,
            rates.ToArray(), coverage, blockers.ToArray()), s);
    }

    internal static AumSnapshot ApplyPilotRates(AumSnapshot s, AumRateReviewRow[] rates)
    {
        if (rates.Length != 2 || rates.Count(r => r.Fund == AumProjectionEngine.Equity) != 1 || rates.Count(r => r.Fund == "Global SA") != 1 ||
            rates.Any(r => !double.IsFinite(r.ProposedCar) || r.ProposedCar is < -.8 or > 2 || !s.Funds.Any(f => f.Name == r.Fund)))
            throw new ValidationException("Supply one reviewed rate for each pilot fund.");
        var lookup = rates.ToDictionary(r => r.Fund, StringComparer.Ordinal);
        return s with { Funds = s.Funds.Select(f => lookup.TryGetValue(f.Name, out var rate) ? f with { Car = rate.ProposedCar } : f).ToArray() };
    }

    public async Task<AumSavedProjection> PreviewAsync(long snapshotId, string name, Dictionary<string, double> overrides, ClaimsPrincipal user)
    {
        await using var db = await factory.CreateDbContextAsync();
        await RequireViewerAsync(db, user);
        return await CalculateAsync(db, snapshotId, name, overrides);
    }

    public async Task<long> SaveAsync(long snapshotId, string name, Dictionary<string, double> overrides, ClaimsPrincipal user)
    {
        await using var db = await factory.CreateDbContextAsync();
        var actor = await RequireViewerActorAsync(db, user);
        var run = await CalculateAsync(db, snapshotId, name, overrides);
        await using var tx = await db.Database.BeginTransactionAsync();
        var entry = new ModelEvent { Action = RunEvent, Actor = actor, AtUtc = DateTime.UtcNow, DetailJson = FundModelJson.Write(run) };
        db.ModelEvents.Add(entry);
        await db.SaveChangesAsync();
        FundModelService.Audit(db, null, RunNameEvent, actor, new { id = entry.Id, run.Name });
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        return entry.Id;
    }

    public async Task<AumSavedRunInfo[]> RecentAsync(ClaimsPrincipal user)
    {
        await using var db = await factory.CreateDbContextAsync();
        await RequireViewerAsync(db, user);
        var entries = await db.ModelEvents.AsNoTracking().Where(e => e.Action == RunNameEvent)
            .OrderByDescending(e => e.Id).Take(30).ToListAsync();
        return entries.Select(e =>
        {
            using var json = JsonDocument.Parse(e.DetailJson);
            return new AumSavedRunInfo(json.RootElement.GetProperty("id").GetInt64(), e.AtUtc, e.Actor, json.RootElement.GetProperty("name").GetString()!);
        }).ToArray();
    }

    public async Task<AumSavedProjection?> LoadAsync(long id, ClaimsPrincipal user)
    {
        await using var db = await factory.CreateDbContextAsync();
        await RequireViewerAsync(db, user);
        var entry = await db.ModelEvents.AsNoTracking().SingleOrDefaultAsync(e => e.Id == id && e.Action == RunEvent);
        return entry is null ? null : FundModelJson.Read<AumSavedProjection>(entry.DetailJson);
    }

    private static async Task RequireViewerAsync(ApplicationDbContext db, ClaimsPrincipal principal)
    {
        if (!await ApprovedAccountAuthorizationHandler.IsApprovedAsync(db, principal))
            throw new UnauthorizedAccessException("An approved KCAS account is required to view AUM projections.");
    }

    private static async Task<string> RequireViewerActorAsync(ApplicationDbContext db, ClaimsPrincipal principal)
    {
        var id = principal.FindFirstValue(ClaimTypes.NameIdentifier);
        if (principal.Identity?.IsAuthenticated == true && !string.IsNullOrEmpty(id))
        {
            var actor = await db.Users.Where(user => user.Id == id && user.IsApproved)
                .Select(user => user.Email ?? user.UserName ?? user.Id).SingleOrDefaultAsync();
            if (actor is not null) return actor;
        }
        throw new UnauthorizedAccessException("An approved KCAS account is required to save AUM projections.");
    }

    private static async Task<string> RequireAdministratorAsync(ApplicationDbContext db, ClaimsPrincipal principal)
    {
        var id = principal.FindFirstValue(ClaimTypes.NameIdentifier);
        if (principal.Identity?.IsAuthenticated == true && id is not null)
        {
            var actor = await (from user in db.Users
                               join link in db.UserRoles on user.Id equals link.UserId
                               join role in db.Roles on link.RoleId equals role.Id
                               where user.Id == id && user.IsApproved && role.Name == KcasRoles.Administrator
                               select user.Email ?? user.UserName ?? user.Id).SingleOrDefaultAsync();
            if (actor is not null) return actor;
        }
        throw new UnauthorizedAccessException("Only an approved administrator can import AUM snapshots.");
    }

    private static async Task<AumSavedProjection> CalculateAsync(ApplicationDbContext db, long id, string name, Dictionary<string, double> overrides)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 120) throw new ValidationException("Enter a scenario name (maximum 120 characters).");
        var entry = await db.ModelEvents.AsNoTracking().SingleOrDefaultAsync(e => e.Id == id && e.Action == SnapshotEvent)
            ?? throw new ValidationException("The input snapshot is not available.");
        var s = Parse(entry.DetailJson);
        var baseline = AumProjectionEngine.Run(s);
        return new(2, id, s.SourceHash, s.AsOf, name.Trim(), s.Source, s.Funds, new(overrides),
            baseline, overrides.Count == 0 ? baseline : AumProjectionEngine.Run(s, overrides))
            { Assumptions = AumRunAssumptions.From(s) };
    }

    private static AumSnapshotInfo Info(long id, AumSnapshot s)
        => new(id, s.Source, s.AsOf, s.Holdings.Length, s.Holdings.Sum(h => h.Opening), s.Funds, AumRunAssumptions.From(s));

    private static AumSnapshot Parse(string json)
    {
        AumSnapshot s;
        try { s = FundModelJson.Read<AumSnapshot>(json) ?? throw new ValidationException("Empty snapshot."); }
        catch (JsonException) { throw new ValidationException("This is not a supported AUM projection snapshot."); }
        AumProjectionEngine.Validate(s);
        return s;
    }
}
