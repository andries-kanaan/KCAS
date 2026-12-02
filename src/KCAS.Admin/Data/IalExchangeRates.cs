using System.ComponentModel.DataAnnotations;
using System.Globalization;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.VisualBasic.FileIO;

namespace KCAS.Admin.Data;

public sealed record IalFxQuote(decimal Value, DateOnly ObservedOn, string Source, string? SourceUrl = null,
    string? OverrideReason = null, decimal? UsdZarLeg = null, decimal? GbpUsdLeg = null,
    decimal? EurZarLeg = null, decimal? EurGbpLeg = null, decimal? EurUsdLeg = null);
public sealed record IalFxOverride(decimal? Value, DateOnly? ObservedOn, string Source, string Reason);

public sealed class IalExchangeRates(IHttpClientFactory clients, IMemoryCache cache, ILogger<IalExchangeRates>? logger = null)
{
    public const string Usd = "Dollar Exchange Rate";
    public const string Gbp = "Sterling Exchange Rate";
    internal const string OfficialSource = "Federal Reserve H.10 via FRED (New York noon)";
    internal const string SeriesUrl = "https://fred.stlouisfed.org/series/DEXSFUS";
    internal const string EcbSource = "ECB euro reference rates (GBP/ZAR fallback)";
    internal const string EcbUsdSource = "ECB euro reference rates (USD/ZAR fallback)";
    private const string EcbRatesUrl = "https://www.ecb.europa.eu/stats/policy_and_exchange_rates/euro_reference_exchange_rates/html/index.en.html";
    private const int LookbackDays = 4;

    public async Task<IalFxQuote> FindAsync(DateOnly asOf, bool sterling = false)
    {
        var currency = sterling ? "GBP" : "USD";
        var pair = $"{currency}/ZAR";
        var fallbackKey = $"IalExchangeRates:ECB:{currency}ZAR:{asOf:yyyy-MM-dd}";
        if (cache.TryGetValue<IalFxQuote>(fallbackKey, out var cached) && cached is not null) return cached;
        try
        {
            var usd = await FetchAsync(asOf, "DEXSFUS");
            if (!sterling) return SelectUsd(usd);
            var gbp = await FetchAsync(asOf, "DEXUSUK");
            return Cross(usd, gbp, asOf);
        }
        catch (ValidationException ex)
        {
            logger?.LogWarning(ex, "FRED {CurrencyPair} lookup failed for {StatementDate}; checking ECB", pair, asOf);
        }
        try
        {
            var uri = FormattableString.Invariant($"https://data-api.ecb.europa.eu/service/data/EXR/D.{currency}+ZAR.EUR.SP00.A?startPeriod={asOf.AddDays(-LookbackDays):yyyy-MM-dd}&endPeriod={asOf:yyyy-MM-dd}&format=csvdata");
            var quote = ParseEcb(await DownloadAsync(uri), asOf, sterling);
            cache.Set(fallbackKey, quote, TimeSpan.FromMinutes(5));
            return quote;
        }
        catch (Exception ex) when (IsDownloadFailure(ex) || ex is ValidationException)
        {
            logger?.LogWarning(ex, "ECB {CurrencyPair} fallback failed for {StatementDate}", pair, asOf);
            throw new ValidationException($"{pair} is unavailable from both FRED and the ECB for the statement date window. Retry or enter a sourced override.");
        }
    }

    private async Task<Dictionary<DateOnly, decimal>> FetchAsync(DateOnly asOf, string series)
    {
        var key = $"IalExchangeRates:{series}:{asOf:yyyy-MM-dd}";
        if (cache.TryGetValue<Dictionary<DateOnly, decimal>>(key, out var cached) && cached is not null) return cached;
        // Only a public series identifier and date window are transmitted.
        var uri = FormattableString.Invariant($"https://fred.stlouisfed.org/graph/fredgraph.csv?id={series}&cosd={asOf.AddDays(-LookbackDays):yyyy-MM-dd}&coed={asOf:yyyy-MM-dd}");
        try
        {
            var rates = Observations(await DownloadAsync(uri), asOf, series);
            cache.Set(key, rates, rates.ContainsKey(asOf) ? TimeSpan.FromHours(2) : TimeSpan.FromMinutes(5));
            return rates;
        }
        catch (Exception ex) when (IsDownloadFailure(ex))
        {
            throw new ValidationException($"Published series {series} was unavailable. Retry or enter a sourced override.", ex);
        }
    }

    private async Task<string> DownloadAsync(string uri)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        using var http = clients.CreateClient("IalOfficialExchangeRates");
        using var response = await http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        response.EnsureSuccessStatusCode();
        await response.Content.LoadIntoBufferAsync(32 * 1024, timeout.Token);
        return await response.Content.ReadAsStringAsync(timeout.Token);
    }

    private static bool IsDownloadFailure(Exception ex) =>
        ex is HttpRequestException or OperationCanceledException or IOException or MalformedLineException;

    internal static IalFxQuote Parse(string text, DateOnly asOf) => SelectUsd(Observations(text, asOf, "DEXSFUS"));

    private static IalFxQuote SelectUsd(Dictionary<DateOnly, decimal> rates)
    {
        if (rates.Count == 0) throw new ValidationException("No USD/ZAR observation was published in the allowed date window.");
        var date = rates.Keys.Max();
        return new(rates[date], date, OfficialSource, SeriesUrl);
    }

    internal static IalFxQuote Cross(string usd, string gbp, DateOnly asOf) =>
        Cross(Observations(usd, asOf, "DEXSFUS"), Observations(gbp, asOf, "DEXUSUK"), asOf);

    private static IalFxQuote Cross(Dictionary<DateOnly, decimal> usd, Dictionary<DateOnly, decimal> gbp, DateOnly asOf)
    {
        var common = usd.Keys.Intersect(gbp.Keys).ToArray();
        if (common.Length == 0) throw new ValidationException("No common observation date for the GBP/ZAR cross-rate in the allowed window.");
        var date = common.Max();
        return new(usd[date] * gbp[date], date, $"{OfficialSource}, DEXSFUS × DEXUSUK",
            "https://fred.stlouisfed.org/series/DEXUSUK", UsdZarLeg: usd[date], GbpUsdLeg: gbp[date]);
    }

    internal static IalFxQuote ParseEcb(string text, DateOnly asOf, bool sterling = true)
    {
        using var parser = new TextFieldParser(new StringReader(text.TrimStart('\uFEFF'))) { TextFieldType = FieldType.Delimited };
        parser.SetDelimiters(",");
        var header = parser.ReadFields() ?? [];
        var keyIndex = Array.IndexOf(header, "KEY");
        var dateIndex = Array.IndexOf(header, "TIME_PERIOD");
        var valueIndex = Array.IndexOf(header, "OBS_VALUE");
        if (keyIndex < 0 || dateIndex < 0 || valueIndex < 0 || header.Distinct().Count() != header.Length)
            throw new ValidationException("ECB exchange-rate data returned an unexpected format.");
        var currency = sterling ? "GBP" : "USD";
        var baseKey = $"EXR.D.{currency}.EUR.SP00.A";
        var baseRates = new Dictionary<DateOnly, decimal>();
        var zar = new Dictionary<DateOnly, decimal>();
        while (!parser.EndOfData)
        {
            var row = parser.ReadFields();
            if (row is null || row.Length != header.Length || !DateOnly.TryParseExact(row[dateIndex], "yyyy-MM-dd",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                throw new ValidationException("ECB exchange-rate data returned an invalid observation.");
            var series = row[keyIndex] switch
            {
                "EXR.D.ZAR.EUR.SP00.A" => zar,
                var key when key == baseKey => baseRates,
                _ => throw new ValidationException("ECB exchange-rate data returned an unexpected series.")
            };
            if (date > asOf || date < asOf.AddDays(-LookbackDays) || row[valueIndex] is "" or ".") continue;
            if (!decimal.TryParse(row[valueIndex], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var rate) ||
                rate is < 0.001m or > 1000m || !series.TryAdd(date, rate))
                throw new ValidationException("ECB exchange-rate data returned an invalid or duplicate rate.");
        }
        var common = baseRates.Keys.Intersect(zar.Keys).ToArray();
        if (common.Length == 0) throw new ValidationException($"No common {currency} and ZAR observation date was published by the ECB in the allowed window.");
        var observed = common.Max();
        var cross = decimal.Round(zar[observed] / baseRates[observed], 8, MidpointRounding.AwayFromZero);
        return new(cross, observed, sterling ? EcbSource : EcbUsdSource, EcbRatesUrl, EurZarLeg: zar[observed],
            EurGbpLeg: sterling ? baseRates[observed] : null, EurUsdLeg: sterling ? null : baseRates[observed]);
    }

    private static Dictionary<DateOnly, decimal> Observations(string text, DateOnly asOf, string series)
    {
        using var parser = new TextFieldParser(new StringReader(text.TrimStart('\uFEFF'))) { TextFieldType = FieldType.Delimited };
        parser.SetDelimiters(",");
        var header = parser.ReadFields();
        if (header is not { Length: 2 } || header[0] is not ("observation_date" or "DATE") || header[1] != series)
            throw new ValidationException($"Published series {series} returned an unexpected format.");
        var seen = new HashSet<DateOnly>();
        var rates = new Dictionary<DateOnly, decimal>();
        while (!parser.EndOfData)
        {
            var fields = parser.ReadFields();
            if (fields is not { Length: 2 } || !DateOnly.TryParseExact(fields[0], "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var observed) || !seen.Add(observed))
                throw new ValidationException($"Published series {series} returned invalid or duplicate observation dates.");
            if (observed > asOf || observed < asOf.AddDays(-LookbackDays) || fields[1] is "" or ".") continue;
            if (!decimal.TryParse(fields[1], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var rate) || rate is <= 0 or > 1000)
                throw new ValidationException($"Published series {series} returned an invalid rate.");
            rates.Add(observed, rate);
        }
        return rates;
    }

    internal static IalFxQuote Manual(DateOnly asOf, IalFxOverride input, IalReference? uploaded, bool sterling = false)
    {
        var pair = sterling ? "GBP/ZAR" : "USD/ZAR";
        var value = input.Value ?? uploaded?.Value;
        var observed = input.ObservedOn ?? uploaded?.Date;
        if (value is null or <= 0 or > 1000 || observed is null || observed > asOf || observed < asOf.AddDays(-LookbackDays))
            throw new ValidationException($"A {pair} override needs a positive rate and an observation within four calendar days before or on the statement date.");
        if (uploaded is not null && (uploaded.Date != observed || uploaded.Value != value))
            throw new ValidationException($"The override differs from the uploaded {pair} file. Remove the file or use its recorded rate and date.");
        var source = ComplianceWorkflowAccess.Required(input.Source, $"{pair} override source", 300);
        var reason = ComplianceWorkflowAccess.Required(input.Reason, $"{pair} override reason", 500);
        return new(value.Value, observed.Value, source, OverrideReason: reason);
    }
}
