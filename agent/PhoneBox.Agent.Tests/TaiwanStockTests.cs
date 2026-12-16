using System.Net;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using PhoneBox.Agent;
using Xunit;

/// <summary>Taiwan quotes (TaiwanStocks.cs), parsed from answers saved from the real services on 2026-12-08:
/// mis.twse.com.tw getStockInfo.jsp for tse_2330.tw|otc_6488.tw|tse_t00.tw|tse_9999.tw (the last one unknown),
/// and a few rows of the TWSE and TPEx OpenAPI daily closing quotes.</summary>
public sealed class TaiwanStockTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("phonebox-twstocks-").FullName;

    private static string Fixture(string name) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name));

    private static MemoryStream FixtureStream(string name) => new(Encoding.UTF8.GetBytes(Fixture(name)));

    [Fact]
    public void NormalizesTaiwanCodes()
    {
        var path = Path.Combine(_root, "config.json");
        File.WriteAllText(path, """
            {"stocks":[" TW2330 ","two6488","tw00631L","twt00","tw2330","tw12","two1234567","twa330","twot00","tw 2330"]}
            """);

        Assert.Equal(["tw2330", "two6488", "tw00631l", "twt00"], new ConfigStore(path).Get().Stocks);
    }

    [Theory]
    [InlineData("ersinkoc/phonebox")]
    [InlineData(" ErsinKoc/PhoneBox ")]
    [InlineData("")]
    public void UpdatesStayOnTheFork(string repo)
    {
        // a config.json from upstream's agent names upstream's repo, which would swap this build for upstream's
        var path = Path.Combine(_root, "config.json");
        File.WriteAllText(path, $$$"""{"updates":{"auto":true,"repo":"{{{repo}}}"}}""");

        Assert.Equal("NestorHuang/phonebox", new ConfigStore(path).Get().Updates.Repo);
    }

    [Fact]
    public void AnotherForkCanStillBeChosen()
    {
        var path = Path.Combine(_root, "config.json");
        File.WriteAllText(path, """{"updates":{"repo":"someone/phonebox"}}""");

        Assert.Equal("someone/phonebox", new ConfigStore(path).Get().Updates.Repo);
    }

    [Theory]
    [InlineData("tw2330", "tse_2330.tw")]
    [InlineData("twt00", "tse_t00.tw")]
    [InlineData("tw00631l", "tse_00631L.tw")]
    [InlineData("two6488", "otc_6488.tw")]
    public void MapsCodesToMisChannels(string code, string channel) => Assert.Equal(channel, TaiwanStocks.Channel(code));

    [Fact]
    public void ParsesTheMisAnswer()
    {
        var quotes = TaiwanStocks.ParseMis(Fixture("twse-mis-getstockinfo.json"));

        Assert.Equal(["tw2330", "two6488", "twt00"], quotes.Keys.Order());
        var tsmc = quotes["tw2330"];
        Assert.Equal(("台積電", 2130d, 2140d, -10d, -0.47, "TW", "20261208133000"),
            (tsmc.Name, tsmc.Price, tsmc.PrevClose, tsmc.Change, tsmc.ChangePct, tsmc.Market, tsmc.Time));
        Assert.Null(tsmc.EnglishName);
        var gw = quotes["two6488"];
        Assert.Equal(("環球晶", 541d, 533d, 8d, 1.5), (gw.Name, gw.Price, gw.PrevClose, gw.Change, gw.ChangePct));
        var taiex = quotes["twt00"];
        Assert.Equal(("發行量加權股價指數", 38976.81, 38886.28), (taiex.Name, taiex.Price, taiex.PrevClose));
    }

    [Fact]
    public void MisWithoutALastTradeFallsBackToTheEarlierPriceThenTheBestBid()
    {
        // between ticks z is "-"; the trade block is not always there
        var json = Fixture("twse-mis-getstockinfo.json")
            .Replace("\"z\":\"2130.0000\",\"ts\"", "\"z\":\"-\",\"ts\"")
            .Replace("\"trade\":{\"t\":\"13:30:00\",\"v\":6626,\"z\":\"2130.0000\",\"ft\":20},", "");
        Assert.Equal(2125, TaiwanStocks.ParseMis(json)["tw2330"].Price); // pz

        json = json.Replace("\"pz\":\"2125.0000\"", "\"pz\":\"-\"");
        Assert.Equal(2130, TaiwanStocks.ParseMis(json)["tw2330"].Price); // first bid
    }

    [Fact]
    public void ParsesTheTwseDailyCloses()
    {
        using var json = FixtureStream("twse-openapi-stock-day-all.json");
        var quotes = TaiwanStocks.ParseTwseDaily(json);

        // 00625K did not trade (empty ClosingPrice) and is left out
        Assert.Equal(["tw0050", "tw00631l", "tw2330"], quotes.Keys.Order());
        var tsmc = quotes["tw2330"];
        Assert.Equal(("台積電", 2140d, 2260d, -120d, -5.31, "20261207133000"),
            (tsmc.Name, tsmc.Price, tsmc.PrevClose, tsmc.Change, tsmc.ChangePct, tsmc.Time));
    }

    [Fact]
    public void ParsesTheTpexDailyCloses()
    {
        using var json = FixtureStream("tpex-openapi-daily-close-quotes.json");
        var quotes = TaiwanStocks.ParseTpexDaily(json);

        // 020001 did not trade (Close " ---", Change "--- ") and is left out
        Assert.Equal(["two006201", "two6488", "two8069"], quotes.Keys.Order());
        var gw = quotes["two6488"];
        Assert.Equal(("環球晶", 541d, 533d, 8d, 1.5, "20261208133000"),
            (gw.Name, gw.Price, gw.PrevClose, gw.Change, gw.ChangePct, gw.Time));
    }

    [Fact]
    public async Task WatchlistMixesTencentMisAndTheDailyFallback()
    {
        var store = new ConfigStore(Path.Combine(_root, "config.json"));
        Assert.Null(store.Save("""{"stocks":["sh000001","tw2330","two8069","tw0050"]}"""));
        using var feed = new Feeds();
        using var http = new HttpClient(feed);
        var stocks = new StockService(store, NullLogger<StockService>.Instance, http);

        var snapshot = stocks.Snapshot();

        Assert.Null(snapshot.Error);
        Assert.Equal(["sh000001", "tw2330", "two8069", "tw0050"], snapshot.Quotes.Select(q => q.Code));
        Assert.Equal([3375.21, 2130, 127, 91.65], snapshot.Quotes.Select(q => q.Price));
        // Tencent is never asked for Taiwan codes; MIS is asked for all of them, the daily files for what it missed
        Assert.Equal("https://qt.gtimg.cn/q=sh000001", feed.Urls.Single(u => u.Contains("gtimg")));
        Assert.Equal(TaiwanStocks.MisUrl + "tse_2330.tw|otc_8069.tw|tse_0050.tw", Uri.UnescapeDataString(feed.Urls.Single(u => u.Contains("mis."))));
        Assert.Single(feed.Urls, TaiwanStocks.TwseDailyUrl);
        Assert.Single(feed.Urls, TaiwanStocks.TpexDailyUrl);

        // nothing recorded yet: an empty chart from the agent's own ticks, never Tencent's minute feed
        var minutes = await stocks.MinutesAsync("tw2330");
        Assert.Empty(minutes.Points!);
        Assert.Null(minutes.Error);
        Assert.DoesNotContain(feed.Urls, u => u.Contains("proxy.finance"));
    }

    [Fact]
    public void AFailedMisFallsBackToTheDailyClosesWithoutTencent()
    {
        var store = new ConfigStore(Path.Combine(_root, "config.json"));
        Assert.Null(store.Save("""{"stocks":["tw2330","two6488"]}"""));
        using var feed = new Feeds { MisFails = true };
        using var http = new HttpClient(feed);
        var stocks = new StockService(store, NullLogger<StockService>.Instance, http);

        var snapshot = stocks.Snapshot();

        Assert.Null(snapshot.Error);
        Assert.Equal([2140, 541], snapshot.Quotes.Select(q => q.Price));
        Assert.DoesNotContain(feed.Urls, u => u.Contains("gtimg"));
    }

    [Fact]
    public void MisIsAskedAtMostEveryThirtySecondsAndTheDailyFilesEveryThirtyMinutes()
    {
        using var feed = new Feeds();
        using var http = new HttpClient(feed);
        var taiwan = new TaiwanStocks(http, NullLogger.Instance);
        string[] codes = ["tw2330", "tw0050"];

        foreach (var now in new long[] { 0, 10_000, 29_999, 30_000, 60_000, 1_800_000 })
        {
            var quotes = new Dictionary<string, StockQuote>();
            taiwan.Fetch(codes, quotes, now);
            Assert.Equal(2, quotes.Count);
        }

        Assert.Equal(4, feed.Urls.Count(u => u.Contains("mis.")));         // 0, 30 000, 60 000, 1 800 000
        Assert.Equal(2, feed.Urls.Count(u => u == TaiwanStocks.TwseDailyUrl)); // 0, 1 800 000
        Assert.DoesNotContain(TaiwanStocks.TpexDailyUrl, feed.Urls);
    }

    private sealed class Feeds : HttpMessageHandler
    {
        public bool MisFails { get; init; }
        public List<string> Urls { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
        {
            var url = request.RequestUri!.ToString();
            lock (Urls) Urls.Add(url);
            var host = request.RequestUri.Host;
            if (host == "mis.twse.com.tw" && MisFails)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));
            byte[] body = host switch
            {
                "qt.gtimg.cn" => Encoding.GetEncoding("GB18030").GetBytes(TencentQuote("sh000001", "3375.21")),
                "mis.twse.com.tw" => Encoding.UTF8.GetBytes(Fixture("twse-mis-getstockinfo.json")),
                "openapi.twse.com.tw" => Encoding.UTF8.GetBytes(Fixture("twse-openapi-stock-day-all.json")),
                "www.tpex.org.tw" => Encoding.UTF8.GetBytes(Fixture("tpex-openapi-daily-close-quotes.json")),
                _ => throw new InvalidOperationException("unexpected request " + url),
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) });
        }

        private static string TencentQuote(string code, string price)
        {
            var fields = new string[47];
            fields[1] = code;
            fields[3] = price;
            return $"v_{code}=\"{string.Join('~', fields)}\";\n";
        }
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
