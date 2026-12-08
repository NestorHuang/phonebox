using System.Net;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using PhoneBox.Agent;
using Xunit;

/// <summary>US quotes from cnyes (CnyesStocks.cs), parsed from answers saved from ws.api.cnyes.com on 2026-12-08:
/// quotes for USS:AAPL, USS:NVDA and USS:SPY (an ETF, same form), and AAPL's one-minute history for 2026-12-07.</summary>
public sealed class CnyesStockTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("phonebox-cnyes-").FullName;

    private static string Fixture(string name) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name));

    [Theory]
    [InlineData("usaapl", "USS:AAPL:STOCK")]
    [InlineData("usspy", "USS:SPY:STOCK")]
    public void MapsCodesToCnyesSymbols(string code, string symbol) => Assert.Equal(symbol, CnyesStocks.Symbol(code));

    [Fact]
    public void ParsesQuotesWithTraditionalAndEnglishNames()
    {
        var quotes = CnyesStocks.ParseQuotes(Fixture("cnyes-us-quotes.json"));

        Assert.Equal(["usaapl", "usnvda", "usspy"], quotes.Keys.Order());
        var apple = quotes["usaapl"];
        Assert.Equal(("蘋果", "Apple Inc", 349.46, 345.87, 3.59, 1.04, "US", "20261207160001"),
            (apple.Name, apple.EnglishName, apple.Price, apple.PrevClose, apple.Change, apple.ChangePct, apple.Market, apple.Time));
        var nvidia = quotes["usnvda"];
        Assert.Equal(("輝達", 130.87, 138.81, -5.72), (nvidia.Name, nvidia.Price, nvidia.PrevClose, nvidia.ChangePct));
        Assert.Equal("SPDR標準普爾500指數ETF", quotes["usspy"].Name);
    }

    [Fact]
    public void AnErrorAnswerGivesNoQuotes()
    {
        // what cnyes answers for a malformed symbol (USS:SPY:ETF)
        Assert.Empty(CnyesStocks.ParseQuotes("""{"statusCode":4002,"message":"Invalid parameter","data":{"items":[{"error message":"Invalid symbol"}]}}"""));
    }

    [Fact]
    public void ParsesMinutesOldestFirstInNewYorkTime()
    {
        var minutes = CnyesStocks.ParseMinutes(Fixture("cnyes-us-minutes-aapl.json"), 42)!;

        Assert.Null(minutes.Error);
        Assert.Equal(391, minutes.Points!.Count);
        Assert.Equal(new object[] { "0930", 348.05 }, minutes.Points[0]);
        Assert.Equal(new object[] { "1600", 349.46 }, minutes.Points[^1]);
        Assert.Equal((345.87, "20261207", 42L), (minutes.PrevClose, minutes.Date, minutes.Updated));
    }

    [Fact]
    public async Task UsCodesComeFromCnyesAndWhatItMissesFromTencent()
    {
        var store = new ConfigStore(Path.Combine(_root, "config.json"));
        Assert.Null(store.Save("""{"stocks":["usaapl","sh000001","uszzzz","usnvda"]}"""));
        using var feed = new Feeds();
        using var http = new HttpClient(feed);
        var stocks = new StockService(store, NullLogger<StockService>.Instance, http);

        var snapshot = stocks.Snapshot();

        Assert.Null(snapshot.Error);
        Assert.Equal(["蘋果", "上证指数", "ZZZZ from Tencent", "輝達"], snapshot.Quotes.Select(q => q.Name));
        Assert.Equal("https://ws.api.cnyes.com/ws/api/v1/quote/quotes/USS:AAPL:STOCK,USS:ZZZZ:STOCK,USS:NVDA:STOCK?column=G",
            feed.Urls.Single(u => u.Contains("/quote/quotes/")));
        Assert.Equal("https://qt.gtimg.cn/q=sh000001,usZZZZ", feed.Urls.Single(u => u.Contains("gtimg")));

        var minutes = await stocks.MinutesAsync("usaapl");
        Assert.Equal(391, minutes.Points!.Count);
        Assert.DoesNotContain(feed.Urls, u => u.Contains("proxy.finance"));
    }

    [Fact]
    public async Task WhenCnyesIsDownTencentAnswersEverything()
    {
        var store = new ConfigStore(Path.Combine(_root, "config.json"));
        Assert.Null(store.Save("""{"stocks":["usaapl","usnvda"]}"""));
        using var feed = new Feeds { CnyesFails = true };
        using var http = new HttpClient(feed);
        var stocks = new StockService(store, NullLogger<StockService>.Instance, http);

        var snapshot = stocks.Snapshot();

        Assert.Null(snapshot.Error);
        Assert.Equal(["苹果", "英伟达"], snapshot.Quotes.Select(q => q.Name));
        Assert.Equal("https://qt.gtimg.cn/q=usAAPL,usNVDA", feed.Urls.Single(u => u.Contains("gtimg")));

        var minutes = await stocks.MinutesAsync("usaapl");
        Assert.Equal(new object[] { "0930", 355.5 }, Assert.Single(minutes.Points!));
        Assert.Contains(feed.Urls, u => u.Contains("proxy.finance"));
    }

    private sealed class Feeds : HttpMessageHandler
    {
        public bool CnyesFails { get; init; }
        public List<string> Urls { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
        {
            var url = request.RequestUri!.ToString();
            lock (Urls) Urls.Add(url);
            var host = request.RequestUri.Host;
            if (host == "ws.api.cnyes.com" && CnyesFails)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway));
            byte[] body = host switch
            {
                // cnyes leaves out a symbol it does not know (USS:ZZZZ here)
                "ws.api.cnyes.com" when url.Contains("/quote/quotes/") => Encoding.UTF8.GetBytes(Fixture("cnyes-us-quotes.json")),
                "ws.api.cnyes.com" => Encoding.UTF8.GetBytes(Fixture("cnyes-us-minutes-aapl.json")),
                "qt.gtimg.cn" => Encoding.GetEncoding("GB18030").GetBytes(
                    Tencent("sh000001", "上证指数", "3375.21") + Tencent("usZZZZ", "ZZZZ from Tencent", "12.5")
                    + Tencent("usAAPL", "苹果", "349.46") + Tencent("usNVDA", "英伟达", "130.87")),
                "proxy.finance.qq.com" => Encoding.UTF8.GetBytes("""{"data":{"usAAPL":{"data":{"date":"20261207","data":["0930 355.5 0 0"]}}}}"""),
                _ => throw new InvalidOperationException("unexpected request " + url),
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) });
        }

        private static string Tencent(string code, string name, string price)
        {
            var fields = new string[47];
            fields[1] = name;
            fields[3] = price;
            return $"v_{code}=\"{string.Join('~', fields)}\";\n";
        }
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
