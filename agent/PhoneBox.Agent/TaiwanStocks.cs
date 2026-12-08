using System.Globalization;
using System.Text.Json;

namespace PhoneBox.Agent;

/// <summary>Taiwan quotes for the Stocks widget. Codes are <c>tw</c> + symbol for the TWSE (上市,
/// e.g. tw2330, and twt00 for the TAIEX) and <c>two</c> + symbol for the TPEx (上櫃, e.g. two6488).
/// Tencent's feed carries neither, so they come from:
/// 1. mis.twse.com.tw getStockInfo.jsp (unofficial, near real time, no cookie needed; polled at most every 30 s);
/// 2. for any code it did not answer, the official daily closing quotes from the TWSE OpenAPI
///    (openapi.twse.com.tw) and TPEx OpenAPI (www.tpex.org.tw/openapi), cached for 30 minutes.
///    Source: 臺灣證券交易所 / 證券櫃檯買賣中心, under the Open Government Data License, version 1.0.
/// MIS has no per-stock minute series (only index OHLC files), so Taiwan codes have no intraday chart.</summary>
internal sealed class TaiwanStocks(HttpClient http, ILogger log)
{
    internal const string MisUrl = "https://mis.twse.com.tw/stock/api/getStockInfo.jsp?json=1&delay=0&ex_ch=";
    internal const string TwseDailyUrl = "https://openapi.twse.com.tw/v1/exchangeReport/STOCK_DAY_ALL";
    internal const string TpexDailyUrl = "https://www.tpex.org.tw/openapi/v1/tpex_mainboard_daily_close_quotes";
    private const long MisIntervalMs = 30_000;
    private const long DailyIntervalMs = 30 * 60_000;

    private Dictionary<string, StockQuote> _mis = [];
    private string _misKey = "";
    private long _misAt = long.MinValue / 2;
    private readonly Dictionary<string, (long At, Dictionary<string, StockQuote> Quotes)> _daily = [];

    /// <summary>True for a code this class answers (tw…/two…), false for Tencent's.</summary>
    internal static bool Owns(string code) => code.StartsWith("tw", StringComparison.Ordinal);

    private static bool IsOtc(string code) => code.StartsWith("two", StringComparison.Ordinal);
    private static string Symbol(string code) => code[(IsOtc(code) ? 3 : 2)..];

    /// <summary>MIS channel for a code: tw2330 → tse_2330.tw, two6488 → otc_6488.tw, tw00631l → tse_00631L.tw
    /// (MIS matches letters in symbols only in upper case, but the index t00 only in lower case).</summary>
    internal static string Channel(string code) =>
        (IsOtc(code) ? "otc_" : "tse_") + (code == "twt00" ? "t00" : Symbol(code).ToUpperInvariant()) + ".tw";

    /// <summary>Adds a quote to <paramref name="into"/> for each Taiwan code in <paramref name="symbols"/>
    /// it can answer. Never throws: a code left out counts as missing for the caller.</summary>
    public void Fetch(IReadOnlyCollection<string> symbols, Dictionary<string, StockQuote> into, long now)
    {
        var codes = symbols.Where(Owns).ToArray();
        if (codes.Length == 0) return;

        var key = string.Join(",", codes);
        if (key != _misKey || now - _misAt >= MisIntervalMs)
        {
            _misKey = key;
            _misAt = now;
            try
            {
                var json = Get(MisUrl + string.Join("|", codes.Select(Channel)));
                _mis = ParseMis(json).Where(kv => codes.Contains(kv.Key)).ToDictionary();
            }
            catch (Exception ex)
            {
                log.LogDebug("taiwan mis fetch failed: {Error}", ex.GetType().Name);
                _mis = [];
            }
        }
        foreach (var code in codes)
            if (_mis.TryGetValue(code, out var q)) into[code] = q;

        var missing = codes.Where(c => !into.ContainsKey(c)).ToArray();
        if (missing.Length == 0) return;
        foreach (var otc in missing.GroupBy(IsOtc))
        {
            var daily = Daily(otc.Key, now);
            foreach (var code in otc)
                if (daily.TryGetValue(code, out var q)) into[code] = q;
        }
    }

    private Dictionary<string, StockQuote> Daily(bool otc, long now)
    {
        var url = otc ? TpexDailyUrl : TwseDailyUrl;
        if (_daily.TryGetValue(url, out var cached) && now - cached.At < DailyIntervalMs) return cached.Quotes;
        try
        {
            // the TPEx file lists every security (about 5 MB), so it is read as a stream, never buffered
            using var response = http.SendAsync(Request(url), HttpCompletionOption.ResponseHeadersRead)
                .ConfigureAwait(false).GetAwaiter().GetResult().EnsureSuccessStatusCode();
            using var stream = response.Content.ReadAsStream();
            var quotes = otc ? ParseTpexDaily(stream) : ParseTwseDaily(stream);
            _daily[url] = (now, quotes);
            return quotes;
        }
        catch (Exception ex)
        {
            log.LogDebug("taiwan daily fetch failed: {Error}", ex.GetType().Name);
            // keep serving yesterday's answer rather than none, and retry after the interval
            var stale = cached.Quotes ?? [];
            _daily[url] = (now, stale);
            return stale;
        }
    }

    private string Get(string url)
    {
        using var response = http.SendAsync(Request(url)).ConfigureAwait(false).GetAwaiter().GetResult()
            .EnsureSuccessStatusCode();
        return response.Content.ReadAsStringAsync().ConfigureAwait(false).GetAwaiter().GetResult();
    }

    private static HttpRequestMessage Request(string url)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("User-Agent", "PhoneBox/" + AppPaths.Version);
        request.Headers.TryAddWithoutValidation("Accept", "application/json");
        return request;
    }

    /// <summary>Parses a getStockInfo.jsp answer. Fields: c symbol, ex tse/otc, n name, z last trade
    /// ("-" when nothing traded in the last tick), y previous close, d yyyyMMdd, t HH:mm:ss,
    /// a/b best asks/bids ("p1_p2_…_").</summary>
    internal static Dictionary<string, StockQuote> ParseMis(string json)
    {
        var result = new Dictionary<string, StockQuote>();
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("msgArray", out var rows) || rows.ValueKind != JsonValueKind.Array) return result;
        foreach (var row in rows.EnumerateArray())
        {
            var symbol = Str(row, "c");
            var ex = Str(row, "ex");
            if (symbol.Length == 0 || ex is not ("tse" or "otc")) continue;
            var code = StockService.NormalizeCode((ex == "otc" ? "two" : "tw") + symbol);
            if (code is null) continue;
            var prev = Num(Str(row, "y"));
            var price = Num(Str(row, "z"));
            if (price <= 0 && row.TryGetProperty("trade", out var trade) && trade.ValueKind == JsonValueKind.Object)
                price = Num(Str(trade, "z"));
            if (price <= 0) price = Num(Str(row, "pz"));
            if (price <= 0) price = Num(Str(row, "b").Split('_')[0]);
            if (price <= 0) price = Num(Str(row, "a").Split('_')[0]);
            if (price <= 0 || prev <= 0) continue;
            var time = Str(row, "d") + Str(row, "t").Replace(":", "");
            result[code] = Quote(code, Str(row, "n"), price, prev, time);
        }
        return result;
    }

    /// <summary>Parses TWSE OpenAPI STOCK_DAY_ALL: Date (ROC yyyMMdd), Code, Name, ClosingPrice, Change.</summary>
    internal static Dictionary<string, StockQuote> ParseTwseDaily(Stream json) =>
        ParseDaily(json, "tw", "Code", "Name", "ClosingPrice", "Change");

    /// <summary>Parses TPEx OpenAPI tpex_mainboard_daily_close_quotes: Date, SecuritiesCompanyCode,
    /// CompanyName, Close, Change ("+8.00", "--- " when nothing traded).</summary>
    internal static Dictionary<string, StockQuote> ParseTpexDaily(Stream json) =>
        ParseDaily(json, "two", "SecuritiesCompanyCode", "CompanyName", "Close", "Change");

    private static Dictionary<string, StockQuote> ParseDaily(Stream json, string prefix, string codeKey, string nameKey, string closeKey, string changeKey)
    {
        var result = new Dictionary<string, StockQuote>();
        foreach (var row in JsonSerializer.DeserializeAsyncEnumerable<JsonElement>(json).ToBlockingEnumerable())
        {
            if (row.ValueKind != JsonValueKind.Object) continue;
            var code = StockService.NormalizeCode(prefix + Str(row, codeKey));
            var close = Num(Str(row, closeKey));
            var change = Str(row, changeKey).Trim().TrimStart('+');
            if (code is null || close <= 0 || !double.TryParse(change, NumberStyles.Float, CultureInfo.InvariantCulture, out var delta)) continue;
            var prev = close - delta;
            if (prev <= 0) continue;
            result[code] = Quote(code, Str(row, nameKey), close, prev, RocDate(Str(row, "Date")) + "133000");
        }
        return result;
    }

    private static StockQuote Quote(string code, string name, double price, double prev, string time)
    {
        var change = Math.Round(price - prev, 4);
        var pct = Math.Round(change / prev * 100, 2);
        return new StockQuote(code, name.Trim().Length > 0 ? name.Trim() : code, price, prev, change, pct, "TW", time);
    }

    /// <summary>ROC date 1151207 → 20261207.</summary>
    private static string RocDate(string roc) =>
        roc.Length is 6 or 7 && int.TryParse(roc[..^4], out var year)
            ? (year + 1911).ToString(CultureInfo.InvariantCulture) + roc[^4..] : "";

    private static string Str(JsonElement row, string name) =>
        row.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    private static double Num(string s) =>
        double.TryParse(s.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && double.IsFinite(v) ? v : 0;
}
