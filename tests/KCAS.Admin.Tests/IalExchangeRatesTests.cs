using System.ComponentModel.DataAnnotations;
using System.Net;
using KCAS.Admin.Data;
using Microsoft.Extensions.Caching.Memory;

namespace KCAS.Admin.Tests;

public class IalExchangeRatesTests
{
    private static readonly DateOnly AugustStatement = new(2026, 8, 31);
    private const string FredHeader = "observation_date,DEXSFUS\n";
    private const string EcbHeader = "KEY,TIME_PERIOD,OBS_VALUE\n";
    private const string AugustEcbUsd = EcbHeader +
        "EXR.D.USD.EUR.SP00.A,2026-08-31,1.1596\nEXR.D.ZAR.EUR.SP00.A,2026-08-31,18.6885\n";
    private const string FredUrl = "https://fred.stlouisfed.org/graph/fredgraph.csv?id=DEXSFUS&cosd=2026-08-27&coed=2026-08-31";
    private const string EcbUsdUrl = "https://data-api.ecb.europa.eu/service/data/EXR/D.USD+ZAR.EUR.SP00.A?startPeriod=2026-08-27&endPeriod=2026-08-31&format=csvdata";
    private const string EcbGbpUrl = "https://data-api.ecb.europa.eu/service/data/EXR/D.GBP+ZAR.EUR.SP00.A?startPeriod=2026-08-27&endPeriod=2026-08-31&format=csvdata";

    [Theory]
    [InlineData("16.1159", 31)]
    [InlineData(".", 28)]
    public async Task UsdPrefersFredWhenAnyObservationIsAvailableInTheWindow(string monthEndRate, int observedDay)
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var feed = new Feed(uri => uri == FredUrl ? Csv(FredHeader + $"2026-08-28,16.1319\n2026-08-31,{monthEndRate}")
            : throw new InvalidOperationException($"Unexpected FX request: {uri}"));
        var exchange = new IalExchangeRates(feed, cache);

        var quote = await exchange.FindAsync(AugustStatement);

        Assert.Equal(new DateOnly(2026, 8, observedDay), quote.ObservedOn);
        Assert.Equal(observedDay == 31 ? 16.1159m : 16.1319m, quote.Value);
        Assert.Equal(IalExchangeRates.OfficialSource, quote.Source);
        Assert.Equal(new[] { FredUrl }, feed.Requests);
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, "")]
    [InlineData(HttpStatusCode.OK, FredHeader + "2026-08-31,.\n")]
    [InlineData(HttpStatusCode.OK, "unexpected response")]
    public async Task UnusableFredFeedFallsBackToEcbUsdAndCachesTheSourcedQuote(HttpStatusCode status, string body)
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var feed = new Feed(uri => uri switch
        {
            FredUrl => new(status) { Content = new StringContent(body) },
            EcbUsdUrl => Csv(AugustEcbUsd),
            _ => throw new InvalidOperationException($"Unexpected FX request: {uri}")
        });
        var exchange = new IalExchangeRates(feed, cache);

        var quote = await exchange.FindAsync(AugustStatement);

        Assert.Equal(16.11633322m, quote.Value);
        Assert.Equal(AugustStatement, quote.ObservedOn);
        Assert.Equal(IalExchangeRates.EcbUsdSource, quote.Source);
        Assert.StartsWith("https://www.ecb.europa.eu/", quote.SourceUrl);
        Assert.Equal(18.6885m, quote.EurZarLeg);
        Assert.Equal(1.1596m, quote.EurUsdLeg);
        Assert.Null(quote.EurGbpLeg);
        Assert.Equal(quote, await exchange.FindAsync(AugustStatement));
        Assert.Equal(new[] { FredUrl, EcbUsdUrl }, feed.Requests);
    }

    [Fact]
    public async Task EcbFallbacksForUsdAndSterlingHaveIndependentQuotes()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var feed = new Feed(uri => uri switch
        {
            FredUrl => new(HttpStatusCode.ServiceUnavailable),
            EcbUsdUrl => Csv(AugustEcbUsd),
            EcbGbpUrl => Csv(EcbHeader + "EXR.D.GBP.EUR.SP00.A,2026-08-31,0.85648\nEXR.D.ZAR.EUR.SP00.A,2026-08-31,18.6885\n"),
            _ => throw new InvalidOperationException($"Unexpected FX request: {uri}")
        });
        var exchange = new IalExchangeRates(feed, cache);

        var usd = await exchange.FindAsync(AugustStatement);
        var sterling = await exchange.FindAsync(AugustStatement, sterling: true);

        Assert.Equal(16.11633322m, usd.Value);
        Assert.Equal(21.82012423m, sterling.Value);
        Assert.Equal(IalExchangeRates.EcbSource, sterling.Source);
        Assert.Equal(0.85648m, sterling.EurGbpLeg);
        Assert.Null(sterling.EurUsdLeg);
        Assert.Equal(new[] { FredUrl, EcbUsdUrl, FredUrl, EcbGbpUrl }, feed.Requests);
    }

    [Fact]
    public async Task UnavailableFredAndEcbWithNoSameDateLegsRequiresASourcedOverride()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var feed = new Feed(uri => uri switch
        {
            FredUrl => new(HttpStatusCode.ServiceUnavailable),
            EcbUsdUrl => Csv(EcbHeader + "EXR.D.USD.EUR.SP00.A,2026-08-31,1.1596\nEXR.D.ZAR.EUR.SP00.A,2026-08-28,18.6309\n"),
            _ => throw new InvalidOperationException($"Unexpected FX request: {uri}")
        });
        var exchange = new IalExchangeRates(feed, cache);

        var error = await Assert.ThrowsAsync<ValidationException>(() => exchange.FindAsync(AugustStatement));

        Assert.Contains("USD/ZAR is unavailable from both FRED and the ECB", error.Message);
        Assert.Contains("enter a sourced override", error.Message);
    }

    private static HttpResponseMessage Csv(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body) };

    private sealed class Feed(Func<string, HttpResponseMessage> respond) : IHttpClientFactory
    {
        public List<string> Requests { get; } = [];

        public HttpClient CreateClient(string name) => new(new Handler(this, respond));

        private sealed class Handler(Feed feed, Func<string, HttpResponseMessage> respond) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                var uri = request.RequestUri!.AbsoluteUri;
                feed.Requests.Add(uri);
                return Task.FromResult(respond(uri));
            }
        }
    }
}
