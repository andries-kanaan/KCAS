using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using KCAS.Admin.Security;
using KCAS.Admin.Components.Shared;
using Microsoft.EntityFrameworkCore;

namespace KCAS.Admin.Data;

public sealed record RetirementClient(int Id, string Name, string? KanaanId);
public sealed record RetirementPlanIndexEntry(RetirementClient Client, int Versions, DateTime LatestUtc);
public sealed record RetirementBalance(string Account, string Product, DateOnly? Date, decimal Value, bool Check,
    string Kind, string? Instruction, decimal? Rate, DateOnly? InstructionDate);
public sealed record RetirementReference(string Product, string? Administrator, DateTime? Date, decimal Value, string Kind);
public sealed record RetirementContext(RetirementClient Client, object Person, object Partner, string Language,
    IReadOnlyList<RetirementBalance> Balances, IReadOnlyList<RetirementRevision> History,
    IReadOnlyList<RetirementReference> References, int? RetirementAge, decimal? OtherIncome);
public sealed record RetirementRevision(long Id, DateTime Created, string Actor, RetirementPlan Plan);
public sealed record RetirementPlan(Guid Key, string Engine, string Name, DateOnly AsOf, int? AdviceId, JsonElement Snapshot)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public bool Calculated => Snapshot.GetProperty("result").ValueKind == JsonValueKind.Object;
}

public sealed class RetirementPlanService(ApplicationDbContext db)
{
    public const int Limit = 256 * 1024;
    private sealed record Package(string Type, int LegacyId, string KanaanId, RetirementPlan Plan);
    private const string Prefix = "RetirementPlan:v1:";
    private static string Action(int id) => Prefix + id.ToString(CultureInfo.InvariantCulture);

    private async Task<ApplicationUser> Actor(ClaimsPrincipal user, bool admin = false)
    {
        var actor = await ComplianceWorkflowAccess.ActorAsync(db, user, KcasPermissions.AdvicePrepare);
        if (admin && !await ComplianceWorkflowAccess.IsAdminAsync(db, actor.Id))
            throw new UnauthorizedAccessException();
        return actor;
    }

    private async Task<(ApplicationUser, Client)> Access(ClaimsPrincipal user, int id, bool admin = false, bool details = false)
    {
        var actor = await Actor(user, admin);
        var query = db.Clients.AsNoTracking();
        if (details)
            query = query.AsSplitQuery().Include(x => x.PersonalProfile).Include(x => x.Relationships)
                .Include(x => x.KycPolicies).Include(x => x.FinancialProfile)
                .Include(x => x.InvestmentAccounts).ThenInclude(x => x.Transactions).Include(x => x.FundValuations);
        var client = await query.SingleOrDefaultAsync(x => x.Id == id) ?? throw new ValidationException("Client not found.");
        await ComplianceWorkflowAccess.VisibleAsync(db, client, actor.Id);
        return (actor, client);
    }

    private async Task<IQueryable<Client>> VisibleClients(ClaimsPrincipal user)
    {
        var actor = await Actor(user);
        var admin = await ComplianceWorkflowAccess.IsAdminAsync(db, actor.Id);
        return db.Clients.AsNoTracking().Where(x => admin || !x.ExcludeFromComplianceLists);
    }

    public async Task<List<RetirementPlanIndexEntry>> SavedClientsAsync(ClaimsPrincipal user)
    {
        var visible = await VisibleClients(user);
        // List only metadata. The individual plan payloads stay in the client workspace.
        var counts = await db.ModelEvents.AsNoTracking().Where(e => e.Action.StartsWith(Prefix))
            .GroupBy(e => e.Action)
            .Select(g => new { Key = g.Key, Versions = g.Count(), Latest = g.Max(e => e.AtUtc) })
            .ToListAsync();
        if (counts.Count == 0) return [];
        var clients = await ClientLabels(visible).ToListAsync();
        return clients.Join(counts, c => Action(c.Id), x => x.Key,
                (c, x) => new RetirementPlanIndexEntry(c, x.Versions, x.Latest))
            .OrderByDescending(x => x.LatestUtc).ThenBy(x => x.Client.Name).ToList();
    }

    private static IQueryable<RetirementClient> ClientLabels(IQueryable<Client> clients) =>
        clients.Select(c => new RetirementClient(c.Id, c.DisplayName.EndsWith(c.SurnameOrEntityName)
            ? c.DisplayName : c.DisplayName + " " + c.SurnameOrEntityName, c.KanaanId));

    public async Task<List<RetirementClient>> SearchAsync(ClaimsPrincipal user, string term)
    {
        var visible = await VisibleClients(user);
        term = term.Trim();
        if (term.Length == 0) return [];
        return await ClientLabels(visible
            .Where(x => x.DisplayName.Contains(term) || x.SurnameOrEntityName.Contains(term) ||
                x.KanaanId == term || (x.FullName != null && x.FullName.Contains(term)))
            .OrderBy(x => x.SurnameOrEntityName).ThenBy(x => x.Id).Take(40)).ToListAsync();
    }

    private static string Birth(string? id)
    {
        if (id is null || id.Length != 13 || !ClientEditValidation.IsValidSouthAfricanId(id)) return "";
        var century = string.CompareOrdinal(id[..6], DateTime.Today.ToString("yyMMdd", CultureInfo.InvariantCulture)) > 0 ? "19" : "20";
        return DateOnly.TryParseExact(century + id[..6], "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : "";
    }

    private static string Sex(string? gender) => gender?.Trim().ToUpperInvariant() switch
    {
        "F" or "FEMALE" or "VROULIK" => "F", "M" or "MALE" or "MANLIK" => "M", _ => ""
    };

    private async Task CheckCase(int clientId, int? caseId)
    {
        if (caseId.HasValue && !await db.ClientAdviceCases.AnyAsync(c => c.ClientId == clientId && c.Id == caseId.Value))
            throw new ValidationException("Advice case does not belong to this client.");
    }

    private IQueryable<ModelEvent> History(int id) =>
        db.ModelEvents.AsNoTracking().Where(e => e.Action == Action(id)).OrderByDescending(e => e.Id);

    // Only live, matched valuations feed automatic amounts. An old KYC entry can
    // identify an external fund, but cannot prove its current balance or pot split.
    internal static List<RetirementBalance> Balances(Client client, DateOnly today)
    {
        var accounts = client.InvestmentAccounts.ToDictionary(x => x.Id);
        var rows = InvestmentSummaryCalculator.BuildRows(client.InvestmentAccounts, client.FundValuations)
            .Where(r => !r.IsHistorical && r.CurrentValueZar.HasValue).ToList();
        var balances = new List<RetirementBalance>();
        foreach (var group in rows.GroupBy(r => new { r.AccountId, r.AccountNumber, r.CurrentValueDate }))
        {
            var value = group.Sum(r => r.CurrentValueZar!.Value);
            if (value <= 0) continue;
            var account = group.Key.AccountId is int key ? accounts.GetValueOrDefault(key) : null;
            var date = group.Key.CurrentValueDate;
            var kinds = group.Select(Classify).Distinct().ToArray();
            var check = account == null || date == null || date > today || group.Any(r => r.NeedsStatusCorrection)
                || kinds.Length != 1 || rows.Any(r => r.AccountNumber == group.Key.AccountNumber && r.CurrentValueDate != date);
            var latest = account == null ? null : InvestmentWithdrawalDisplay.LatestInstruction(account.Transactions, today);
            var instruction = latest == null ? null :
                $"{InvestmentWithdrawalDisplay.Label(latest, group.First().ForeignCurrencyCode)} ({latest.TransactionDate:dd MMM yyyy})";
            balances.Add(new(group.Key.AccountNumber ?? "Unmatched",
                group.First().ProductType ?? group.First().ProductName ?? "Unclassified", date, value, check,
                check ? "" : kinds[0], instruction, latest?.AnnualIncreasePercent is > 0 ? latest.AnnualIncreasePercent : null,
                latest?.TransactionDate));
        }
        return balances.OrderBy(b => b.Account).ToList();
    }

    private static string Classify(ClientFundSummaryRowModel row)
    {
        var type = row.ProductType?.Trim().ToUpperInvariant();
        var product = row.ProductName?.Trim().ToUpperInvariant();
        if (product?.Contains("PRESERVATION") == true) return "preservation";
        return type switch
        {
            "COMPULSORY, LA" or "LIVING ANNUITY" => "annuity",
            "COMPULSORY, RA" or "RETIREMENT ANNUITY" => "ra",
            "VOLUNTARY" => "voluntary",
            "OFFSHORE" when product is "MORIAH GLOBAL" or "EQUITY OFFSHORE" or "STABLE OFFSHORE" => "voluntary",
            _ => ""
        };
    }

    internal static decimal? AnnuityRate(IEnumerable<RetirementBalance> annuities, DateOnly date)
    {
        var policies = annuities.ToList();
        if (policies.Count == 0 || policies.Any(p => p.Rate is not (> 0 and <= 100) ||
            p.InstructionDate is null || p.InstructionDate > date || p.Value <= 0)) return null;
        return policies.Sum(p => p.Rate!.Value * p.Value) / policies.Sum(p => p.Value) / 100m;
    }

    public async Task<RetirementContext> LoadAsync(ClaimsPrincipal user, int id, int? caseId)
    {
        var (_, client) = await Access(user, id, details: true);
        await CheckCase(id, caseId);
        var name = ClientNameFormatter.FullNameAndSurname(client);
        var profile = client.PersonalProfile;
        var spouses = client.Relationships.Where(x => x.RelationshipType.Equals("Spouse", StringComparison.OrdinalIgnoreCase)).ToList();
        var spouse = spouses.Count == 1 ? spouses[0] : null;
        var balances = Balances(client, DateOnly.FromDateTime(DateTime.Today));
        var references = client.KycPolicies.Where(p => p.IncludeInCalculations && !p.IsQuote && !p.SurrenderOrLiquidate &&
                p.Value > 0 && (p.IsPreservationFund || p.IsRetirementAnnuity || p.SubClassName?.StartsWith("Savings Account") == true) &&
                (string.IsNullOrWhiteSpace(p.PolicyNumber) || !balances.Any(b => string.Equals(b.Account, p.PolicyNumber.Trim(), StringComparison.OrdinalIgnoreCase))))
            .Select(p => new RetirementReference(p.Product ?? p.SubClassName ?? "KYC", p.Administrator,
                p.ValuationDate, p.Value!.Value, p.IsPreservationFund ? "preservation" : p.IsRetirementAnnuity ? "ra" : "cash"))
            .OrderByDescending(p => p.Date).ToArray();
        var events = await History(id).ToListAsync();
        return new(new(id, name, client.KanaanId),
            new { name, birthDate = Birth(profile?.SouthAfricanIdNumber), sex = Sex(profile?.Gender) },
            new { has = spouse != null, name = spouse?.Name ?? "", sex = Sex(spouse?.Gender),
                birthDate = spouse?.BirthDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? Birth(spouse?.SouthAfricanIdNumber) },
            client.Language?.Trim().ToUpperInvariant() is "A" or "AF" or "AFR" or "AFRIKAANS" ? "af" : "en", balances,
            events.Select(e => new RetirementRevision(e.Id, e.AtUtc, e.Actor, JsonSerializer.Deserialize<RetirementPlan>(e.DetailJson)!)).ToList(),
            references, client.FinancialProfile?.RetirementAge, client.FinancialProfile?.OtherIncome);
    }

    public async Task<RetirementRevision> SaveAsync(ClaimsPrincipal user, int id, int? caseId, string name, DateOnly asOf, JsonElement snapshot)
    {
        var (actor, _) = await Access(user, id);
        await CheckCase(id, caseId);
        return await Append(id, actor, new(Guid.NewGuid(), RetirementWorkspace.Version, name.Trim(), asOf, caseId, snapshot));
    }

    private async Task<RetirementRevision> Append(int id, ApplicationUser actor, RetirementPlan plan)
    {
        Validate(plan);
        var entry = new ModelEvent { Action = Action(id), Actor = ComplianceWorkflowAccess.Label(actor),
            AtUtc = DateTime.UtcNow, DetailJson = JsonSerializer.Serialize(plan) };
        db.ModelEvents.Add(entry);
        await db.SaveChangesAsync();
        return new(entry.Id, entry.AtUtc, entry.Actor, plan);
    }

    internal static void Validate(RetirementPlan plan)
    {
        if (plan.Engine != RetirementWorkspace.Version || plan.Key == Guid.Empty || plan.AsOf == default ||
            string.IsNullOrWhiteSpace(plan.Name) || plan.Name.Length > 100 || JsonSerializer.SerializeToUtf8Bytes(plan).Length > Limit)
            throw new ValidationException("Invalid plan name, size, date or engine version.");
        var s = plan.Snapshot;
        if (s.ValueKind != JsonValueKind.Object || !s.TryGetProperty("case", out var c) || c.ValueKind != JsonValueKind.Object ||
            !s.TryGetProperty("lang", out var lang) || lang.ValueKind != JsonValueKind.String || lang.GetString() is not ("en" or "af") ||
            !s.TryGetProperty("result", out var result) || result.ValueKind is not (JsonValueKind.Object or JsonValueKind.Null) ||
            !c.TryGetProperty("funds", out var funds) || funds.ValueKind != JsonValueKind.Array || funds.GetArrayLength() > 100 ||
            new[] { "client", "spouse", "voluntary", "income", "assumptions", "reserveRule", "premium", "existingLA", "settings" }
                .Any(key => !c.TryGetProperty(key, out var field) || field.ValueKind != JsonValueKind.Object))
            throw new ValidationException("Incomplete retirement plan.");
        CheckFields(s);
    }

    private static void CheckFields(JsonElement node)
    {
        if (node.ValueKind == JsonValueKind.Object)
            foreach (var p in node.EnumerateObject())
            {
                if (p.Name is "__proto__" or "constructor" or "prototype") throw new ValidationException("Invalid plan field.");
                CheckFields(p.Value);
            }
        if (node.ValueKind == JsonValueKind.Array)
            foreach (var v in node.EnumerateArray()) CheckFields(v);
        if (node.ValueKind == JsonValueKind.Number && !double.IsFinite(node.GetDouble()))
            throw new ValidationException("Invalid plan amount.");
    }

    private static void CheckIdentity(Client client)
    {
        if (client.LegacyClientId is not > 0 || string.IsNullOrWhiteSpace(client.KanaanId))
            throw new ValidationException("A legacy client number and Kanaan ID are required for transfer.");
    }

    public async Task<byte[]> ExportAsync(ClaimsPrincipal user, int id, long revision, string password)
    {
        var (_, client) = await Access(user, id, admin: true);
        CheckIdentity(client);
        var row = await History(id).SingleOrDefaultAsync(e => e.Id == revision) ?? throw new ValidationException("Version not found.");
        var plan = JsonSerializer.Deserialize<RetirementPlan>(row.DetailJson)!;
        var package = new Package("KCAS-Retirement-1", client.LegacyClientId!.Value, client.KanaanId!, plan with { AdviceId = null });
        return FundModelTransferEncryption.Encrypt(JsonSerializer.SerializeToUtf8Bytes(package), password);
    }

    public async Task<RetirementRevision> ImportAsync(ClaimsPrincipal user, int id, byte[] bytes, string password)
    {
        var (actor, client) = await Access(user, id, admin: true);
        CheckIdentity(client);
        if (bytes.Length > Limit + 4096) throw new ValidationException("Package too large.");
        var package = JsonSerializer.Deserialize<Package>(FundModelTransferEncryption.Decrypt(bytes, password));
        if (package?.Type != "KCAS-Retirement-1" || package.Plan is null || package.LegacyId != client.LegacyClientId ||
            package.KanaanId != client.KanaanId || package.Plan.AdviceId != null)
            throw new ValidationException("Not a retirement package for this client.");
        var prior = await History(id).Select(e => e.DetailJson).ToListAsync();
        if (prior.Any(json => JsonSerializer.Deserialize<RetirementPlan>(json)?.Key == package.Plan.Key))
            throw new ValidationException("This version is already saved.");
        return await Append(id, actor, package.Plan);
    }
}
