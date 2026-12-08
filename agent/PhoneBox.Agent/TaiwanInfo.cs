using System.Globalization;
using System.Text.Json;
using System.Xml.Linq;

namespace PhoneBox.Agent;

/// <summary>Taiwan public information for the panel, fetched by the agent and pushed as values a Pushed value widget
/// shows (keys tw-aqi, tw-quake, tw-warnings, tw-fuel), with phone notifications for what needs attention:
/// - air quality: 環境部 station data with a MoenvKey, otherwise Open-Meteo's model for a place (no key);
/// - earthquakes: 氣象署 significant earthquake reports with a CwaKey, otherwise USGS (no key);
/// - weather warnings (typhoon, heavy rain…): 氣象署, only with a CwaKey;
/// - fuel prices: 台灣中油 list prices (no key).
/// Settings live in taiwan.json (TaiwanExtras.cs). Government data is used under the Open Government Data License.</summary>
public sealed class TaiwanInfo(TaiwanExtrasStore extras, PushStore push, ILogger<TaiwanInfo> log) : BackgroundService
{
    internal const string MoenvUrl = "https://data.moenv.gov.tw/api/v2/aqx_p_432?format=JSON&limit=1000&api_key=";
    internal const string OpenMeteoUrl = "https://air-quality-api.open-meteo.com/v1/air-quality?current=us_aqi,pm2_5,pm10&timezone=Asia%2FTaipei";
    internal const string CwaQuakeUrl = "https://opendata.cwa.gov.tw/api/v1/rest/datastore/E-A0015-001?limit=5&format=JSON&Authorization=";
    internal const string UsgsUrl = "https://earthquake.usgs.gov/fdsnws/event/1/query?format=geojson&minlatitude=21&maxlatitude=26.5&minlongitude=119&maxlongitude=123&orderby=time&limit=5&minmagnitude=";
    internal const string CwaWarningUrl = "https://opendata.cwa.gov.tw/api/v1/rest/datastore/W-C0033-002?format=JSON&Authorization=";
    internal const string CpcUrl = "https://vipmbr.cpc.com.tw/cpcstn/listpricewebservice.asmx/getCPCMainProdListPrice";

    private static readonly HttpClient SharedHttp = new(new HttpClientHandler { AllowAutoRedirect = false })
        { Timeout = TimeSpan.FromSeconds(15), MaxResponseContentBufferSize = 4 * 1024 * 1024 };
    private HttpClient _http = SharedHttp;
    internal HttpClient Http { set => _http = value; }

    private readonly Dictionary<string, long> _due = [];
    private bool _aqiHigh;
    private HashSet<string>? _quakesSeen;
    private HashSet<string>? _warningsSeen;
    private string _fuelPath = Path.Combine(AppPaths.LocalDir, "tw-fuel.json");
    internal string FuelPath { set => _fuelPath = value; }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        await Task.Delay(TimeSpan.FromSeconds(15), ct);
        while (!ct.IsCancellationRequested)
        {
            await PollAsync(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            await Task.Delay(TimeSpan.FromSeconds(30), ct);
        }
    }

    internal async Task PollAsync(long now)
    {
        var x = extras.Get();
        await Every("aqi", x.Air.Enabled, 10 * 60_000, now, () => Air(x));
        await Every("quake", x.Quake.Enabled, 60_000, now, () => Quakes(x, now));
        await Every("warn", x.Warnings.Enabled && x.CwaKey != "", 5 * 60_000, now, () => Warnings(x));
        await Every("fuel", x.Fuel.Enabled, 6 * 3600_000, now, Fuel);
    }

    private async Task Every(string name, bool enabled, long interval, long now, Func<Task> run)
    {
        if (!enabled || now < _due.GetValueOrDefault(name)) return;
        try
        {
            await run();
            _due[name] = now + interval;
        }
        catch (Exception ex)
        {
            log.LogDebug("taiwan {Name} fetch failed: {Error}", name, ex.Message);
            _due[name] = now + Math.Min(interval, 5 * 60_000); // retry sooner, but not every poll
        }
    }

    private async Task<string> Get(string url)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("User-Agent", "PhoneBox/" + AppPaths.Version);
        using var response = (await _http.SendAsync(request)).EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync();
    }

    private void Push(string key, object value) => push.Set(key, JsonSerializer.SerializeToElement(value), null);

    private void Notify(string title, string text, string level) =>
        push.Emit("notify", JsonSerializer.SerializeToElement(new { title, text, level, vibrate = true, sound = true, seconds = 15, wake = level == "error" }));

    // ------------------------------------------------------------------------------------------------ air quality

    internal sealed record AirReading(string Place, int Aqi, string? Pm25, string? Pollutant, string Time, string Source);

    private async Task Air(TaiwanExtras x)
    {
        var reading = x.MoenvKey != ""
            ? ParseMoenv(await Get(MoenvUrl + Uri.EscapeDataString(x.MoenvKey)), x.Air.Station)
            : ParseOpenMeteo(await Get(OpenMeteoUrl + $"&latitude={x.Air.Latitude.ToString(CultureInfo.InvariantCulture)}&longitude={x.Air.Longitude.ToString(CultureInfo.InvariantCulture)}"), "");
        if (reading is null) throw new InvalidDataException("no air quality reading");
        var (status, color) = AqiBand(reading.Aqi);
        Push("tw-aqi", new
        {
            title = "空氣品質" + (reading.Place != "" ? " · " + reading.Place : ""),
            value = reading.Aqi,
            unit = "AQI",
            sub = string.Join(" · ", new[] { status, reading.Pm25 is { } pm ? "PM2.5 " + pm : null, reading.Source }.Where(s => !string.IsNullOrEmpty(s))),
            color,
        });
        var high = x.Air.NotifyAt > 0 && reading.Aqi >= x.Air.NotifyAt;
        if (high && !_aqiHigh) Notify("空氣品質" + status, $"{reading.Place} AQI {reading.Aqi}".Trim(), "warn");
        _aqiHigh = high;
    }

    /// <summary>環境部 aqx_p_432: records with sitename, county, aqi, status, pollutant, pm2.5, publishtime.
    /// Accepts the answer as {"records": [...]} or as a bare array.</summary>
    internal static AirReading? ParseMoenv(string json, string station)
    {
        using var doc = JsonDocument.Parse(json);
        var rows = doc.RootElement.ValueKind == JsonValueKind.Array ? doc.RootElement
            : doc.RootElement.TryGetProperty("records", out var r) ? r : default;
        if (rows.ValueKind != JsonValueKind.Array) return null;
        foreach (var row in rows.EnumerateArray())
        {
            if (Str(row, "sitename") != station.Trim()) continue;
            if (!int.TryParse(Str(row, "aqi"), out var aqi)) return null;
            var pm = Str(row, "pm2.5");
            return new AirReading(station.Trim(), aqi, pm == "" ? null : pm, Str(row, "pollutant"), Str(row, "publishtime"), "環境部");
        }
        return null;
    }

    /// <summary>Open-Meteo air quality: current.us_aqi and current.pm2_5 (a model, not a station).</summary>
    internal static AirReading? ParseOpenMeteo(string json, string place)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("current", out var c) || !c.TryGetProperty("us_aqi", out var a) || a.ValueKind != JsonValueKind.Number)
            return null;
        var pm = c.TryGetProperty("pm2_5", out var p) && p.ValueKind == JsonValueKind.Number ? p.GetDouble().ToString("0.#", CultureInfo.InvariantCulture) : null;
        return new AirReading(place, (int)Math.Round(a.GetDouble()), pm, null, Str(c, "time"), "Open-Meteo");
    }

    /// <summary>Taiwan's AQI bands (the same breakpoints as the US AQI).</summary>
    internal static (string Status, string Color) AqiBand(int aqi) => aqi switch
    {
        <= 50 => ("良好", "#22c55e"),
        <= 100 => ("普通", "#eab308"),
        <= 150 => ("對敏感族群不健康", "#f97316"),
        <= 200 => ("對所有族群不健康", "#ef4444"),
        <= 300 => ("非常不健康", "#a855f7"),
        _ => ("危害", "#7f1d1d"),
    };

    // ------------------------------------------------------------------------------------------------ earthquakes

    internal sealed record Quake(string Id, DateTimeOffset Time, double Magnitude, string Place, string? Detail);

    private async Task Quakes(TaiwanExtras x, long now)
    {
        var list = x.CwaKey != ""
            ? ParseCwaQuakes(await Get(CwaQuakeUrl + Uri.EscapeDataString(x.CwaKey)))
            : ParseUsgs(await Get(UsgsUrl + Math.Max(2.5, x.Quake.MinMagnitude).ToString(CultureInfo.InvariantCulture)));
        list = list.Where(q => q.Magnitude >= x.Quake.MinMagnitude).OrderByDescending(q => q.Time).Take(5).ToList();
        Push("tw-quake", new
        {
            title = "地震" + (x.CwaKey != "" ? "" : " · USGS"),
            items = list.Count == 0 ? new[] { new { label = "近期沒有規模 " + x.Quake.MinMagnitude.ToString(CultureInfo.InvariantCulture) + " 以上的地震", value = "", level = "" } }
                : list.Select(q => new { label = Local(q.Time) + " " + q.Place, value = "M" + q.Magnitude.ToString("0.0", CultureInfo.InvariantCulture), level = q.Magnitude >= 6 ? "error" : q.Magnitude >= 5 ? "warn" : "" }).ToArray(),
        });
        var first = _quakesSeen is null;
        _quakesSeen ??= [];
        foreach (var q in list.Where(q => _quakesSeen.Add(q.Id)))
        {
            // the first answer after a start only marks what is already there; an old report is never news
            if (first || !x.Quake.Notify || now - q.Time.ToUnixTimeMilliseconds() > 3600_000) continue;
            Notify($"地震 M{q.Magnitude:0.0}", $"{Local(q.Time)} {q.Place}" + (q.Detail is { } d ? "\n" + d : ""), q.Magnitude >= 5 ? "error" : "warn");
        }
    }

    /// <summary>USGS GeoJSON: features[].id, properties.mag, place, time (Unix ms).</summary>
    internal static List<Quake> ParseUsgs(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var result = new List<Quake>();
        if (!doc.RootElement.TryGetProperty("features", out var features) || features.ValueKind != JsonValueKind.Array) return result;
        foreach (var f in features.EnumerateArray())
        {
            if (!f.TryGetProperty("properties", out var p)) continue;
            if (!p.TryGetProperty("mag", out var mag) || mag.ValueKind != JsonValueKind.Number) continue;
            if (!p.TryGetProperty("time", out var time) || time.ValueKind != JsonValueKind.Number) continue;
            result.Add(new Quake(Str(f, "id"), DateTimeOffset.FromUnixTimeMilliseconds(time.GetInt64()), mag.GetDouble(), Str(p, "place"), null));
        }
        return result;
    }

    /// <summary>氣象署 E-A0015-001: records.Earthquake[] with EarthquakeNo, ReportContent and EarthquakeInfo
    /// (OriginTime "yyyy-MM-dd HH:mm:ss" Taipei time, EarthquakeMagnitude.MagnitudeValue, Epicenter.Location),
    /// plus Intensity.ShakingArea[] (CountyName, AreaIntensity) for the strongest shaking.</summary>
    internal static List<Quake> ParseCwaQuakes(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var result = new List<Quake>();
        if (!doc.RootElement.TryGetProperty("records", out var records) || !records.TryGetProperty("Earthquake", out var list)
            || list.ValueKind != JsonValueKind.Array) return result;
        foreach (var e in list.EnumerateArray())
        {
            if (!e.TryGetProperty("EarthquakeInfo", out var info)) continue;
            if (!DateTime.TryParseExact(Str(info, "OriginTime"), "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var local)) continue;
            var mag = info.TryGetProperty("EarthquakeMagnitude", out var m) && m.TryGetProperty("MagnitudeValue", out var mv) && mv.ValueKind == JsonValueKind.Number ? mv.GetDouble() : 0;
            var place = info.TryGetProperty("Epicenter", out var ep) ? Str(ep, "Location") : "";
            // "花蓮縣政府南南東方 26.0 公里 (位於花蓮縣近海)": the part in brackets is the short form
            var open = place.LastIndexOf('(');
            var shortPlace = open >= 0 && place.EndsWith(')') ? place[(open + 1)..^1].Replace("位於", "").Trim() : place;
            string? strongest = null;
            if (e.TryGetProperty("Intensity", out var intensity) && intensity.TryGetProperty("ShakingArea", out var areas) && areas.ValueKind == JsonValueKind.Array)
            {
                var top = areas.EnumerateArray()
                    .Select(a => (County: Str(a, "CountyName"), Level: Str(a, "AreaIntensity")))
                    .Where(a => a.County != "" && a.Level != "")
                    .OrderByDescending(a => IntensityRank(a.Level)).FirstOrDefault();
                if (top.County != "") strongest = $"最大震度 {top.Level} · {top.County}";
            }
            var id = e.TryGetProperty("EarthquakeNo", out var no) ? no.ToString() : Str(info, "OriginTime");
            result.Add(new Quake(id, new DateTimeOffset(local, TimeSpan.FromHours(8)), mag, shortPlace, strongest));
        }
        return result;
    }

    /// <summary>"5強" ranks above "5弱", which ranks above "4級".</summary>
    private static double IntensityRank(string level)
    {
        var digits = new string(level.TakeWhile(char.IsDigit).ToArray());
        if (!int.TryParse(digits, out var n)) return 0;
        return n + (level.Contains('強') ? 0.5 : level.Contains('弱') ? 0.25 : 0);
    }

    // ------------------------------------------------------------------------------------------------ warnings

    internal sealed record Warning(string Id, string Name, string Areas, string Text);

    private async Task Warnings(TaiwanExtras x)
    {
        var list = ParseCwaWarnings(await Get(CwaWarningUrl + Uri.EscapeDataString(x.CwaKey)));
        Push("tw-warnings", list.Count == 0
            ? new { title = "天氣警特報", value = "目前沒有", sub = "氣象署", level = "ok" }
            : (object)new { title = "天氣警特報", items = list.Select(w => new { label = w.Name, value = w.Areas, level = w.Name.Contains("颱風") ? "error" : "warn" }).ToArray() });
        var first = _warningsSeen is null;
        _warningsSeen ??= [];
        foreach (var w in list.Where(w => _warningsSeen.Add(w.Id)))
            if (!first && x.Warnings.Notify) Notify(w.Name, w.Text.Length > 140 ? w.Text[..140] + "…" : w.Text, w.Name.Contains("颱風") ? "error" : "warn");
    }

    /// <summary>氣象署 W-C0033-002: records.record[] with datasetInfo (datasetDescription, issueTime),
    /// contents.content.contentText and hazardConditions.hazards.hazard[].info.affectedAreas.location[].locationName.</summary>
    internal static List<Warning> ParseCwaWarnings(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var result = new List<Warning>();
        if (!doc.RootElement.TryGetProperty("records", out var records) || !records.TryGetProperty("record", out var list)
            || list.ValueKind != JsonValueKind.Array) return result;
        foreach (var r in list.EnumerateArray())
        {
            var info = r.TryGetProperty("datasetInfo", out var di) ? di : default;
            var name = info.ValueKind == JsonValueKind.Object ? Str(info, "datasetDescription") : "";
            if (name == "") continue;
            var issued = info.ValueKind == JsonValueKind.Object ? Str(info, "issueTime") : "";
            var text = r.TryGetProperty("contents", out var cs) && cs.TryGetProperty("content", out var c) ? Str(c, "contentText").Trim() : "";
            var areas = new List<string>();
            if (r.TryGetProperty("hazardConditions", out var hc) && hc.TryGetProperty("hazards", out var hz) && hz.TryGetProperty("hazard", out var hs) && hs.ValueKind == JsonValueKind.Array)
                foreach (var h in hs.EnumerateArray())
                    if (h.TryGetProperty("info", out var hi) && hi.TryGetProperty("affectedAreas", out var aa) && aa.TryGetProperty("location", out var locs) && locs.ValueKind == JsonValueKind.Array)
                        areas.AddRange(locs.EnumerateArray().Select(l => Str(l, "locationName")).Where(n => n != ""));
            areas = areas.Distinct().ToList();
            var shown = areas.Count == 0 ? "" : areas.Count <= 3 ? string.Join("、", areas) : string.Join("、", areas.Take(3)) + $" 等 {areas.Count} 處";
            result.Add(new Warning(name + "|" + issued, name, shown, text));
        }
        return result;
    }

    // ------------------------------------------------------------------------------------------------ fuel prices

    internal sealed record FuelPrices(string Effective, Dictionary<string, double> Prices);

    private static readonly string[] FuelShown = ["92無鉛汽油", "95無鉛汽油", "98無鉛汽油", "超級柴油"];

    private async Task Fuel()
    {
        var now = ParseCpc(await Get(CpcUrl)) ?? throw new InvalidDataException("no fuel prices");
        // the week before is kept in a file, for the change since the last adjustment
        (FuelPrices? Current, FuelPrices? Previous) saved = (null, null);
        try { if (File.Exists(_fuelPath)) saved = ReadFuel(File.ReadAllText(_fuelPath)); }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { }
        var previous = saved.Current is { } c && c.Effective != now.Effective ? c : saved.Previous;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_fuelPath)!);
            File.WriteAllText(_fuelPath, JsonSerializer.Serialize(new { current = now, previous }));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        Push("tw-fuel", FuelView(now, previous));
    }

    internal static (FuelPrices? Current, FuelPrices? Previous) ReadFuel(string json)
    {
        using var doc = JsonDocument.Parse(json);
        FuelPrices? Read(string name) => doc.RootElement.TryGetProperty(name, out var e) && e.ValueKind == JsonValueKind.Object
            ? e.Deserialize<FuelPrices>(new JsonSerializerOptions(JsonSerializerDefaults.Web)) : null;
        return (Read("current"), Read("previous"));
    }

    internal static object FuelView(FuelPrices now, FuelPrices? previous) => new
    {
        title = "中油牌價 · " + (DateTime.TryParse(now.Effective, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d.ToString("M/d", CultureInfo.InvariantCulture) + " 起" : now.Effective),
        items = FuelShown.Where(now.Prices.ContainsKey).Select(name =>
        {
            var price = now.Prices[name];
            var delta = previous?.Prices.TryGetValue(name, out var old) == true ? Math.Round(price - old, 2) : 0;
            return new
            {
                label = name.Replace("無鉛汽油", "無鉛"),
                value = price.ToString("0.0", CultureInfo.InvariantCulture) + (delta != 0 ? $"（{(delta > 0 ? "+" : "")}{delta.ToString("0.0", CultureInfo.InvariantCulture)}）" : ""),
                level = delta > 0 ? "error" : delta < 0 ? "ok" : "",
            };
        }).ToArray(),
    };

    /// <summary>台灣中油 getCPCMainProdListPrice: a DataSet whose tbTable rows carry 產品名稱, 參考牌價 and
    /// 牌價生效時間; only 汽柴油零售 (retail fuel) rows are kept.</summary>
    internal static FuelPrices? ParseCpc(string xml)
    {
        var doc = XDocument.Parse(xml);
        var prices = new Dictionary<string, double>();
        var effective = "";
        foreach (var row in doc.Descendants().Where(e => e.Name.LocalName == "tbTable"))
        {
            string Field(string n) => row.Elements().FirstOrDefault(e => e.Name.LocalName == n)?.Value.Trim() ?? "";
            if (Field("型別名稱") != "汽柴油零售") continue;
            if (!double.TryParse(Field("參考牌價"), NumberStyles.Float, CultureInfo.InvariantCulture, out var price) || price <= 0) continue;
            prices[Field("產品名稱")] = price;
            var when = Field("牌價生效時間");
            if (string.CompareOrdinal(when, effective) > 0) effective = when;
        }
        return prices.Count == 0 ? null : new FuelPrices(effective.Length >= 10 ? effective[..10] : effective, prices);
    }

    // ------------------------------------------------------------------------------------------------ helpers

    private static string Local(DateTimeOffset t) => TaiwanTicks.TaipeiNow(t).ToString("M/d HH:mm", CultureInfo.InvariantCulture);

    private static string Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v)
            ? v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : v.ValueKind == JsonValueKind.Number ? v.GetRawText() : ""
            : "";
}
