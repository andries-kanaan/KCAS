using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json.Serialization;
using Microsoft.VisualBasic.FileIO;

namespace KCAS.Admin.Data;

public sealed record IalPosition(int Row, string Account, string InstrumentAccount, string Code, string Instrument,
    string Product, string TradingCurrency, decimal Share, decimal SystemValue,
    string? PreferredCurrency = null, decimal? PreferredValue = null)
{
    [JsonIgnore] public decimal? NativeValue => TradingCurrency switch
    {
        "USD" => SystemValue,
        "GBP" when PreferredCurrency == "GBP" => PreferredValue,
        _ => null
    };
}
public sealed record IalStatement(DateOnly Date, IalPosition[] Positions);
public sealed record IalBalanceMap(int Id, string CompanyCode, string Account, int LegacyClientId, string Name,
    string Fund, decimal? PreviousUsd, DateOnly? PreviousDate, string Description, string Product, string ProductType, string Administrator,
    string? InstrumentAccount = null, string? InstrumentCode = null);
public sealed record IalBalanceRow(IalBalanceMap Map, IalPosition Position)
{
    [JsonIgnore] public string Currency => Position.TradingCurrency;
    [JsonIgnore] public decimal Native => IalMonthlyStatement.Money(Position.NativeValue
        ?? throw new ValidationException("No evidenced native value for this holding."));
}
public sealed record IalBalanceMatch(IalBalanceRow[] Matches, IalBalanceMap[] Missing, IalPosition[] Unmapped,
    string[] Blockers, string[] Deferred, int Excluded, IalBalanceMap[]? Retired = null, IalPolicyChange[]? Policies = null)
{
    [JsonIgnore] public IalBalanceMap[] RetiredHoldings => Retired ?? [];
    [JsonIgnore] public IalPolicyChange[] PolicyChanges => Policies ?? [];
    [JsonIgnore] public bool HasHeldPolicies => PolicyChanges.Any(p => p.Status == "Review");
}
public sealed record IalReference(string Name, DateOnly Date, decimal Value);

public static class IalMonthlyStatement
{
    public const string ClientProduct = "Linked Investment Policy (KAM)";
    public const string Administrator = "International Assurance";
    public const string Provider = "Moriah Global";
    public const int MaximumBytes = 4 * 1024 * 1024;
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly string[] Columns = ["Date of report", "Account number", "Instrument account numbers", "Instrument code",
        "Instrument name", "Product", "% of account", "Market Value in System Currency", "Trading Currency"];
    public static readonly string[] ReferenceNames = ["MG Price", "EO Price", "SO Price", "TO Price", "CO Price",
        "Dollar Exchange Rate", "Sterling Exchange Rate"];

    public static IalStatement Read(byte[] input)
    {
        using var parser = Parser(input);
        var headers = parser.ReadFields() ?? [];
        var indexes = Columns.Select(c => Array.FindIndex(headers, h => string.Equals(c, h, StringComparison.OrdinalIgnoreCase))).ToArray();
        var preferred = Array.FindIndex(headers, h => Same(h, "Preferred Currency"));
        var value = Array.FindIndex(headers, h => Same(h, "Value"));
        if (indexes.Contains(-1) || headers.Distinct(StringComparer.OrdinalIgnoreCase).Count() != headers.Length)
            throw new ValidationException("Use the original IAL Detailed Instrument Accounts CSV with its unmodified headers.");
        var dates = new HashSet<DateOnly>();
        var rows = new List<IalPosition>();
        while (!parser.EndOfData)
        {
            var number = (int)parser.LineNumber;
            var fields = parser.ReadFields() ?? [];
            if (fields.Length != headers.Length || rows.Count >= 10000) throw BadRow(number);
            var row = indexes.Select(i => fields[i]).ToArray();
            var date = Date(row[0]);
            if (date.Year < 2000 || date > DateOnly.FromDateTime(DateTime.Today) || row.Skip(1).Take(5).Any(x => x.Length is 0 or > 256) ||
                row[8].Length != 3 || !Number(row[6], out var share) || !Number(row[7], out var amount) ||
                amount is < -1_000_000_000_000m or > 1_000_000_000_000m)
                throw BadRow(number);
            dates.Add(date);
            decimal? preferredValue = value >= 0 && Number(fields[value], out var quoted) &&
                quoted is >= -1_000_000_000_000m and <= 1_000_000_000_000m ? quoted : null;
            rows.Add(new(number, row[1], row[2], row[3], row[4], row[5], row[8].ToUpperInvariant(), share, amount,
                preferred >= 0 ? fields[preferred].ToUpperInvariant() : null, preferredValue));
        }
        if (dates.Count != 1 || !rows.Any(r => IsClient(r)))
            throw new ValidationException("Select a single-date IAL client statement; date ranges and files without client holdings are not supported.");
        return new(dates.Single(), rows.ToArray());
    }

    public static IalBalanceMatch Match(IalStatement statement, IReadOnlyList<IalBalanceMap> maps)
    {
        var matches = new List<IalBalanceRow>();
        var missing = new List<IalBalanceMap>();
        var blockers = new List<string>();
        var deferred = new List<string>();
        var positions = statement.Positions.Where(IsClient).ToLookup(x => x.Account, StringComparer.OrdinalIgnoreCase);
        var used = new HashSet<int>();
        foreach (var map in maps)
        {
            var candidates = positions[map.Account].Where(p => map.InstrumentCode is { } code && map.InstrumentAccount is { } instrument
                ? Same(code, p.Code) && Same(instrument, p.InstrumentAccount)
                : Alias(map.Fund, p.Instrument)).ToArray();
            if (candidates.Length == 0) { missing.Add(map); continue; }
            if (candidates.Length != 1 || !used.Add(candidates[0].Row))
            {
                blockers.Add($"Account {map.Account}: ambiguous or duplicate match for {map.Fund}.");
                continue;
            }
            var p = candidates[0];
            if (p.NativeValue is null or < 0 || p.SystemValue < 0 || (p.TradingCurrency == "GBP") != IsSterling(map.Fund))
            {
                missing.Add(map);
                deferred.Add($"IAL row {p.Row}: {map.Fund} has no supported non-negative native value. Retain the previous balance and date or reconcile it separately.");
                continue;
            }
            matches.Add(new(map, p));
        }
        var unmapped = statement.Positions.Where(p => IsClient(p) && !used.Contains(p.Row) && !LowValue(p))
            .OrderBy(p => p.Account).ThenBy(p => p.Row).ToArray();
        return new(matches.ToArray(), missing.ToArray(), unmapped, blockers.Distinct().ToArray(), deferred.Distinct().ToArray(),
            statement.Positions.Length - used.Count - unmapped.Length);
    }

    public static IalReference ReadReference(string fileName, byte[] input)
    {
        var name = ReferenceNames.SingleOrDefault(n => Same(fileName, $"misc{n}.csv"))
            ?? throw new ValidationException("Use the named KanaanClients price and exchange-rate CSV files.");
        using var parser = Parser(input);
        if (parser.ReadFields() is not { Length: 2 } fields || !parser.EndOfData ||
            !Number(fields[1], out var value) || value is <= 0 or > 1000)
            throw new ValidationException($"Invalid {name} file. Use one date and one positive value.");
        return new(name, Date(fields[0]), value);
    }

    public static byte[] LegacyBundle(DateOnly date, IEnumerable<IalBalanceRow> rows, IEnumerable<IalReference> references,
        IEnumerable<IalBalanceMap>? statementZeros = null)
    {
        using var output = new MemoryStream();
        using (var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            using (var csv = new StreamWriter(archive.CreateEntry("moriah global.csv").Open(), Utf8))
                foreach (var row in rows.Select(row => (row.Map, row.Native))
                    .Concat((statementZeros ?? []).Select(map => (Map: map, Native: 0m)))
                    .OrderBy(row => row.Map.CompanyCode).ThenBy(row => row.Map.Fund))
                {
                    var m = row.Map;
                    csv.WriteLine(string.Join(",", new[] { m.CompanyCode, m.Account, m.LegacyClientId.ToString(Invariant), m.Name, m.Fund,
                        row.Native.ToString("F2", Invariant), date.ToString("dd-MMM-yy", Invariant),
                        m.Description, m.Product, m.ProductType, m.Administrator, "" }.Select(Csv)));
                }
            foreach (var r in references)
            {
                using var csv = new StreamWriter(archive.CreateEntry($"misc{r.Name}.csv").Open(), Utf8);
                csv.WriteLine($"{r.Date.ToString("dd-MMM-yyyy", Invariant)},{r.Value.ToString(Invariant)}");
            }
        }
        return output.ToArray();
    }

    public static decimal Money(decimal amount) => decimal.Round(amount, 2, MidpointRounding.AwayFromZero);
    internal static bool IsSterling(string fund) => fund.Contains("(GBP)", StringComparison.OrdinalIgnoreCase);

    private static bool IsClient(IalPosition p) => Same(p.Product, ClientProduct);
    internal static bool LowValue(IalPosition p) => p.SystemValue <= 0 || p.Share < .2m ||
        p.Share < 2m && p.Instrument is not ("Stable Offshore FoF (USD)" or "Moriah Global FoF (USD)" or
            "Equity Offshore FoF (USD)" or "Kanaan Income Offshore FoF (USD)" or "CIL Treasury account (USD)" or "Currencies Offshore Fund (USD)");
    internal static bool Alias(string fund, string instrument) =>
        !string.IsNullOrWhiteSpace(fund) && instrument.Contains(fund[..Math.Min(fund.Length, 25)], StringComparison.OrdinalIgnoreCase);
    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    private static string Csv(string value) => "\"" + value.Replace("\"", "\"\"") + "\"";
    internal static bool Number(string value, out decimal number) => decimal.TryParse(value,
        NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign | NumberStyles.AllowThousands, Invariant, out number);
    internal static DateOnly Date(string value) =>
        DateOnly.TryParseExact(value, ["yyyy/MM/dd", "yyyy-MM-dd", "dd-MMM-yyyy", "dd-MMM-yy"], Invariant, DateTimeStyles.None, out var date)
            ? date : throw new ValidationException("Invalid statement or reference date.");
    private static ValidationException BadRow(int row) => new($"IAL row {row} has missing or invalid fields.");
    internal static TextFieldParser Parser(byte[] bytes)
    {
        if (bytes.Length is 0 or > MaximumBytes) throw new ValidationException("Select a CSV file of up to 4 MB.");
        string text;
        try { text = Utf8.GetString(bytes).TrimStart('\uFEFF'); }
        catch (DecoderFallbackException) { throw new ValidationException("Use a UTF-8 CSV file."); }
        var parser = new TextFieldParser(new StringReader(text)) { HasFieldsEnclosedInQuotes = true, TrimWhiteSpace = true };
        parser.SetDelimiters(",");
        return parser;
    }
}
