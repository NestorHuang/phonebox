using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using PhoneBox.Agent;
using Xunit;

/// <summary>The fork's Taiwan extras: price alerts, holdings and recorded Taiwan ticks (StockWatch, TaiwanTicks), and
/// the public information pushed to the panel (TaiwanInfo). Fixtures saved on 2026-12-08: TWSE MIS, USGS (Taiwan box),
/// Open-Meteo air quality and the 台灣中油 price list. The 氣象署 and 環境部 answers need a key, so
/// cwa-earthquake-sample.json, cwa-warnings-sample.json and moenv-aqx-sample.json are written from their documented
/// formats, not saved from the services.</summary>
public sealed class TaiwanExtrasTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("phonebox-twx-").FullName;

    private static string Fixture(string name) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name));

    private static StockQuote Tw(string code, double price, string time, double prev = 100) =>
        new(code, code, price, prev, price - prev, Math.Round((price - prev) / prev * 100, 2), "TW", time);

    // ------------------------------------------------------------------------------------------ ticks

    [Fact]
    public void TicksKeepTodaysSessionWithTheLastPricePerMinute()
    {
        var ticks = new TaiwanTicks();
        Assert.True(ticks.Record(Tw("tw2330", 101, "20261208090010"), "20261208"));
        Assert.True(ticks.Record(Tw("tw2330", 102, "20261208090050"), "20261208"));
        Assert.False(ticks.Record(Tw("tw2330", 102, "20261208090055"), "20261208")); // same minute, same price
        Assert.True(ticks.Record(Tw("tw2330", 99, "20261208090130"), "20261208"));
        Assert.False(ticks.Record(Tw("tw2330", 98, "20261207133000"), "20261208")); // yesterday's close
        Assert.False(ticks.Record(Tw("tw2330", 98, "20261208085900"), "20261208")); // before the open
        Assert.False(ticks.Record(Tw("tw2330", 98, "20261208140000"), "20261208")); // after the close
        Assert.False(ticks.Record(new StockQuote("usaapl", "蘋果", 1, 1, 0, 0, "US", "20261208090000"), "20261208"));

        var day = ticks.Minutes("tw2330", 1);
        Assert.Equal(["0900", "0901"], day.Points!.Select(p => (string)p[0]));
        Assert.Equal([102.0, 99.0], day.Points!.Select(p => (double)p[1]));
        Assert.Equal((100.0, "20261208"), (day.PrevClose, day.Date));
        Assert.Empty(ticks.Minutes("two6488", 1).Points!);
    }

    [Fact]
    public void TicksSurviveARestartButNotANewDay()
    {
        var path = Path.Combine(_root, "tw-ticks.json");
        var ticks = new TaiwanTicks(path);
        ticks.Record(Tw("tw2330", 101, "20261208100000"), "20261208");
        ticks.Save();

        var again = new TaiwanTicks(path);
        Assert.Single(again.Minutes("tw2330", 1).Points!);
        again.Record(Tw("tw2330", 103, "20261209090000"), "20261209");
        Assert.Equal(["0900"], again.Minutes("tw2330", 1).Points!.Select(p => (string)p[0]));
    }

    [Theory]
    [InlineData("2026-12-08T01:00:00Z", true)]   // Tue 09:00 Taipei
    [InlineData("2026-12-08T05:35:00Z", true)]   // 13:35
    [InlineData("2026-12-08T05:40:00Z", false)]  // 13:40
    [InlineData("2026-12-08T00:50:00Z", false)]  // 08:50
    [InlineData("2026-12-12T02:00:00Z", false)]  // Saturday
    public void TheSessionIsWeekdayMorningsTaipeiTime(string utc, bool open) =>
        Assert.Equal(open, TaiwanTicks.InSession(DateTimeOffset.Parse(utc)));

    // ------------------------------------------------------------------------------------------ alerts

    [Fact]
    public void AlertsFireOnceWhenTheyBecomeTrueAndAgainAfterResetting()
    {
        var state = new StockWatch.AlertState();
        TaiwanExtras.PriceAlert[] alerts = [new() { Code = "tw2330", Above = 110, Below = 90, ChangePct = 5 }];
        Dictionary<string, StockQuote> At(double price) => new() { ["tw2330"] = Tw("tw2330", price, "20261208100000") with { Name = "台積電" } };

        Assert.Empty(state.Check(alerts, At(104), "20261208"));
        Assert.Equal(["台積電 110 漲破 110（+10.00%）", "台積電 110 今日漲 +10.00%，超過 ±5%"], state.Check(alerts, At(110), "20261208"));
        Assert.Empty(state.Check(alerts, At(111), "20261208")); // still above: no repeat
        Assert.Empty(state.Check(alerts, At(104), "20261208"));
        Assert.Single(state.Check(alerts, At(110.5), "20261208"), n => n.Contains("漲破"));
        Assert.Single(state.Check(alerts, At(110.5), "20261209"), n => n.Contains("漲破")); // a new day re-arms
        // the ±5% line was already passed today (at +10.5%), so only the price line notifies
        Assert.Equal(["台積電 89 跌破 90（-11.00%）"], state.Check(alerts, At(89), "20261209"));
    }

    // ------------------------------------------------------------------------------------------ holdings

    [Fact]
    public void HoldingsShowTotalsPerCurrencyThenEachHoldingInRedUpColours()
    {
        var quotes = new Dictionary<string, StockQuote>
        {
            ["tw2330"] = new("tw2330", "台積電", 1100, 1080, 20, 1.85, "TW", ""),
            ["usaapl"] = new("usaapl", "蘋果", 200, 205, -5, -2.44, "US", ""),
        };
        TaiwanExtras.Holding[] holdings =
        [
            new() { Code = "tw2330", Shares = 2000, Cost = 1000 },
            new() { Code = "usaapl", Shares = 10, Cost = 250 },
            new() { Code = "two6488", Shares = 1000, Cost = 500 }, // no quote: left out
        ];

        var view = JsonSerializer.SerializeToElement(StockWatch.Holdings(holdings, quotes, redUp: true));
        var items = view.GetProperty("items").EnumerateArray().Select(i => (i.GetProperty("label").GetString(), i.GetProperty("value").GetString(), i.GetProperty("level").GetString())).ToList();

        Assert.Equal("持股損益", view.GetProperty("title").GetString());
        Assert.Equal(
        [
            ("今日 NT$", "+40,000", "error"),
            ("未實現 NT$", "+200,000（+10.00%）", "error"),
            ("今日 US$", "-50", "ok"),
            ("未實現 US$", "-500（-20.00%）", "ok"),
            ("台積電 2張", "今 +40,000 · 總 +200,000（+10.00%）", "error"),
            ("蘋果 10股", "今 -50 · 總 -500（-20.00%）", "ok"),
        ], items);
        var greenUp = JsonSerializer.SerializeToElement(StockWatch.Holdings(holdings, quotes, redUp: false));
        Assert.Equal("ok", greenUp.GetProperty("items")[0].GetProperty("level").GetString());
    }

    [Fact]
    public async Task PollRecordsTicksPushesHoldingsAndNotifiesAlertsForCodesOffTheWatchlist()
    {
        var store = new ConfigStore(Path.Combine(_root, "config.json"));
        Assert.Null(store.Save("""{"stocks":["two6488"]}"""));
        var extrasPath = Path.Combine(_root, "taiwan.json");
        await File.WriteAllTextAsync(extrasPath, """
            { "alerts": [ { "code": "TW2330", "below": 2135 } ],
              "holdings": [ { "code": "tw2330", "shares": 1000, "cost": 2000 } ] }
            """);
        using var http = new HttpClient(new MisOnly());
        var stocks = new StockService(store, NullLogger<StockService>.Instance, http);
        using var push = new PushStore(NullLogger<PushStore>.Instance, Path.Combine(_root, "data.json")); // never the real data.json
        var watch = new StockWatch(stocks, new TaiwanExtrasStore(extrasPath, NullLogger<TaiwanExtrasStore>.Instance), push, NullLogger<StockWatch>.Instance);

        watch.Poll(DateTimeOffset.Parse("2026-12-08T05:30:30Z")); // 13:30 Taipei, the fixture's last trade

        Assert.Equal(["two6488"], stocks.Snapshot().Quotes.Select(q => q.Code)); // the widget still sees only the watchlist
        var note = Assert.Single(push.Since(0), e => e.Kind == "notify");
        Assert.Contains("跌破 2,135", note.Data!.Value.GetProperty("text").GetString());
        var holdings = push.Get(StockWatch.HoldingsKey)!.Data;
        Assert.Equal("今 -10,000 · 總 +130,000（+6.50%）", holdings.GetProperty("items")[2].GetProperty("value").GetString());
        var minutes = await stocks.MinutesAsync("two6488");
        Assert.Equal(["1330"], minutes.Points!.Select(p => (string)p[0]));
        Assert.Equal(533, minutes.PrevClose);
    }

    [Fact]
    public void ABrokenSettingsFileKeepsTheLastGoodOne()
    {
        var path = Path.Combine(_root, "taiwan.json");
        var extras = new TaiwanExtrasStore(path, NullLogger<TaiwanExtrasStore>.Instance);
        Assert.True(extras.Get().Air.Enabled); // a starter file is written
        Assert.True(File.Exists(path));
        File.WriteAllText(path, """{"alerts":[{"code":"tw2330","above":1},{"code":"bad code","above":1}],"cwaKey":"k"}""");
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddSeconds(5));
        Assert.Equal(["tw2330"], extras.Get().Alerts.Select(a => a.Code));
        File.WriteAllText(path, "{ not json");
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddSeconds(10));
        Assert.Equal("k", extras.Get().CwaKey);
    }

    // ------------------------------------------------------------------------------------------ public information

    [Fact]
    public void ParsesAirQualityFromAStationOrTheModel()
    {
        var station = TaiwanInfo.ParseMoenv(Fixture("moenv-aqx-sample.json"), "中山")!;
        Assert.Equal(("中山", 112, "38", "環境部"), (station.Place, station.Aqi, station.Pm25, station.Source));
        Assert.Null(TaiwanInfo.ParseMoenv(Fixture("moenv-aqx-sample.json"), "不存在"));
        Assert.Equal(45, TaiwanInfo.ParseMoenv("[" + """{"sitename":"士林","aqi":"45"}""" + "]", "士林")!.Aqi); // a bare array works too

        var model = TaiwanInfo.ParseOpenMeteo(Fixture("open-meteo-air-quality.json"), "")!;
        Assert.Equal((98, "18.1", "Open-Meteo"), (model.Aqi, model.Pm25, model.Source));
        Assert.Equal(("普通", "#eab308"), TaiwanInfo.AqiBand(98));
        Assert.Equal("對敏感族群不健康", TaiwanInfo.AqiBand(112).Status);
    }

    [Fact]
    public void ParsesEarthquakesFromUsgsAndTheCwa()
    {
        var usgs = TaiwanInfo.ParseUsgs(Fixture("usgs-taiwan-quakes.json"));
        Assert.NotEmpty(usgs);
        Assert.Equal(("us6000uezb", 4.4, "43 km SE of Yilan, Taiwan"), (usgs[0].Id, usgs[0].Magnitude, usgs[0].Place));

        var cwa = TaiwanInfo.ParseCwaQuakes(Fixture("cwa-earthquake-sample.json"));
        Assert.Equal(2, cwa.Count);
        Assert.Equal(("115123", 5.1, "花蓮縣近海", "最大震度 4級 · 花蓮縣"), (cwa[0].Id, cwa[0].Magnitude, cwa[0].Place, cwa[0].Detail));
        Assert.Equal(DateTimeOffset.Parse("2026-12-07T06:03:21Z"), cwa[0].Time);
    }

    [Fact]
    public void ParsesWeatherWarningsWithTheirAreas()
    {
        var list = TaiwanInfo.ParseCwaWarnings(Fixture("cwa-warnings-sample.json"));
        Assert.Equal(["陸上颱風警報", "豪雨特報"], list.Select(w => w.Name));
        Assert.Equal("花蓮縣、臺東縣、宜蘭縣 等 4 處", list[0].Areas);
        Assert.Equal("花蓮縣", list[1].Areas);
        Assert.StartsWith("中度颱風", list[0].Text);
        Assert.Empty(TaiwanInfo.ParseCwaWarnings("""{"records":{"record":[]}}"""));
    }

    [Fact]
    public void ParsesFuelPricesAndShowsTheChangeSinceTheLastAdjustment()
    {
        var now = TaiwanInfo.ParseCpc(Fixture("cpc-main-prod-list-price.xml"))!;
        Assert.Equal("2026-12-07", now.Effective);
        Assert.Equal((31.2, 32.7, 34.7, 29.9), (now.Prices["92無鉛汽油"], now.Prices["95無鉛汽油"], now.Prices["98無鉛汽油"], now.Prices["超級柴油"]));
        Assert.DoesNotContain("特種低硫燃料油", now.Prices.Keys); // only retail fuel

        var before = new TaiwanInfo.FuelPrices("2026-11-30", new() { ["92無鉛汽油"] = 31.0, ["95無鉛汽油"] = 32.7, ["98無鉛汽油"] = 34.9 });
        var view = JsonSerializer.SerializeToElement(TaiwanInfo.FuelView(now, before));
        Assert.Equal("中油牌價 · 12/7 起", view.GetProperty("title").GetString());
        Assert.Equal(["31.2（+0.2）|error", "32.7|", "34.7（-0.2）|ok", "29.9|"],
            view.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("value").GetString() + "|" + i.GetProperty("level").GetString()));
    }

    [Fact]
    public async Task APollPushesEachValueAndOnlyNewsWorthANotification()
    {
        var path = Path.Combine(_root, "taiwan.json");
        await File.WriteAllTextAsync(path, """{"air":{"notifyAt":50},"quake":{"minMagnitude":4}}""");
        using var push = new PushStore(NullLogger<PushStore>.Instance, Path.Combine(_root, "data.json")); // never the real data.json
        var info = new TaiwanInfo(new TaiwanExtrasStore(path, NullLogger<TaiwanExtrasStore>.Instance), push, NullLogger<TaiwanInfo>.Instance)
        {
            Http = new HttpClient(new PublicFeeds()),
            FuelPath = Path.Combine(_root, "tw-fuel.json"),
        };

        await info.PollAsync(DateTimeOffset.Parse("2026-12-08T14:00:00Z").ToUnixTimeMilliseconds());

        Assert.Equal(98, push.Get("tw-aqi")!.Data.GetProperty("value").GetInt32());
        Assert.StartsWith("地震 · USGS", push.Get("tw-quake")!.Data.GetProperty("title").GetString());
        Assert.Equal("92無鉛", push.Get("tw-fuel")!.Data.GetProperty("items")[0].GetProperty("label").GetString());
        Assert.Null(push.Get("tw-warnings")); // needs a 氣象署 key
        // the AQI crossed the line; the earthquakes already listed at start are not news
        Assert.Equal(["空氣品質普通"], push.Since(0).Where(e => e.Kind == "notify").Select(e => e.Data!.Value.GetProperty("title").GetString()));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    private sealed class MisOnly : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel) =>
            Task.FromResult(request.RequestUri!.Host == "mis.twse.com.tw"
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Fixture("twse-mis-getstockinfo.json"), Encoding.UTF8) }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
    }

    private sealed class PublicFeeds : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
        {
            var body = request.RequestUri!.Host switch
            {
                "air-quality-api.open-meteo.com" => Fixture("open-meteo-air-quality.json"),
                "earthquake.usgs.gov" => Fixture("usgs-taiwan-quakes.json"),
                "vipmbr.cpc.com.tw" => Fixture("cpc-main-prod-list-price.xml"),
                _ => null,
            };
            return Task.FromResult(body is null ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8) });
        }
    }
}
