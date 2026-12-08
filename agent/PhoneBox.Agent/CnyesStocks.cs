using System.Globalization;
using System.Text.Json;

namespace PhoneBox.Agent;

/// <summary>US quotes and intraday minutes for the Stocks widget from cnyes (鉅亨網, ws.api.cnyes.com), whose names are
/// in Traditional Chinese (蘋果, 輝達) with the English name beside them. Codes stay us + symbol (usaapl → USS:AAPL:STOCK;
/// ETFs use the same form). The service is unofficial and needs no key. A code it does not answer is left out, so
/// StockService falls back to Tencent for it, and a failed minute request falls back to Tencent's minutes.</summary>
internal sealed class CnyesStocks(HttpClient http, ILogger log)
{
    internal const string QuotesUrl = "https://ws.api.cnyes.com/ws/api/v1/quote/quotes/";
    internal const string MinutesUrl = "https://ws.api.cnyes.com/ws/api/v1/charting/history?resolution=1&quote=1&symbol=";

    private static readonly TimeZoneInfo NewYork = FindNewYork();

    /// <summary>True for a code this class answers first (us…).</summary>
    internal static bool Owns(string code) => code.StartsWith("us", StringComparison.Ordinal);

    /// <summary>usaapl → USS:AAPL:STOCK.</summary>
    internal static string Symbol(string code) => "USS:" + code[2..].ToUpperInvariant() + ":STOCK";

    /// <summary>Adds a quote to <paramref name="into"/> for each US code in <paramref name="symbols"/> cnyes answers.
    /// Never throws: a code left out is asked of Tencent by the caller.</summary>
    public void Fetch(IReadOnlyCollection<string> symbols, Dictionary<string, StockQuote> into)
    {
        var codes = symbols.Where(Owns).ToArray();
        if (codes.Length == 0) return;
        try
        {
            // an unknown symbol is simply missing from the answer; the others still come back
            var json = Get(QuotesUrl + string.Join(",", codes.Select(Symbol)) + "?column=G");
            foreach (var (code, q) in ParseQuotes(json))
                if (codes.Contains(code)) into[code] = q;
        }
        catch (Exception ex)
        {
            log.LogDebug("cnyes quote fetch failed: {Error}", ex.GetType().Name);
        }
    }

    /// <summary>Today's minute prices for one US code, or null when cnyes has none (the caller then asks Tencent).</summary>
    public async Task<StockService.MinuteResult?> MinutesAsync(string code, long now)
    {
        if (!Owns(code)) return null;
        try
        {
            using var request = Request(MinutesUrl + Uri.EscapeDataString(Symbol(code)));
            using var response = (await http.SendAsync(request)).EnsureSuccessStatusCode();
            return ParseMinutes(await response.Content.ReadAsStringAsync(), now);
        }
        catch (Exception ex)
        {
            log.LogDebug("cnyes minutes fetch failed: {Error}", ex.GetType().Name);
            return null;
        }
    }

    private string Get(string url)
    {
        using var request = Request(url);
        using var response = http.SendAsync(request).ConfigureAwait(false).GetAwaiter().GetResult().EnsureSuccessStatusCode();
        return response.Content.ReadAsStringAsync().ConfigureAwait(false).GetAwaiter().GetResult();
    }

    private static HttpRequestMessage Request(string url)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("User-Agent", "PhoneBox/" + AppPaths.Version);
        request.Headers.TryAddWithoutValidation("Accept", "application/json");
        return request;
    }

    /// <summary>Parses a quotes answer. Fields are numbered: 200010 symbol, 200009 Traditional Chinese name,
    /// 200024 English name, 6 last price, 11 change, 56 change %, 200007 quote time (Unix seconds).</summary>
    internal static Dictionary<string, StockQuote> ParseQuotes(string json)
    {
        var result = new Dictionary<string, StockQuote>();
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (!root.TryGetProperty("statusCode", out var status) || status.ValueKind != JsonValueKind.Number || status.GetInt32() != 200
            || !root.TryGetProperty("data", out var rows) || rows.ValueKind != JsonValueKind.Array)
            return result;
        foreach (var row in rows.EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.Object) continue;
            var code = StockService.NormalizeCode("us" + Str(row, "200010"));
            var price = Num(row, "6");
            var change = Num(row, "11");
            if (code is null || price is not > 0 || change is null) continue;
            var prev = Math.Round(price.Value - change.Value, 4);
            if (prev <= 0) continue;
            var pct = Num(row, "56") ?? Math.Round(change.Value / prev * 100, 2);
            var name = Str(row, "200009").Trim();
            var english = Str(row, "200024").Trim();
            var time = Num(row, "200007") is { } seconds ? NewYorkTime(seconds, "yyyyMMddHHmmss") : "";
            result[code] = new StockQuote(code, name.Length > 0 ? name : english.Length > 0 ? english : code,
                price.Value, prev, change.Value, Math.Round(pct, 2), "US", time, english.Length > 0 ? english : null);
        }
        return result;
    }

    /// <summary>Parses a charting/history answer: t (Unix seconds) and c (close) newest first, quote.21 the previous
    /// close. Points become [hhmm New York time, price], oldest first, like Tencent's.</summary>
    internal static StockService.MinuteResult? ParseMinutes(string json, long now)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object
            || !data.TryGetProperty("t", out var times) || times.ValueKind != JsonValueKind.Array
            || !data.TryGetProperty("c", out var closes) || closes.ValueKind != JsonValueKind.Array)
            return null;
        var n = Math.Min(times.GetArrayLength(), closes.GetArrayLength());
        var rows = new List<(double T, double P)>();
        for (var i = 0; i < n; i++)
            if (times[i].ValueKind == JsonValueKind.Number && closes[i].ValueKind == JsonValueKind.Number
                && closes[i].GetDouble() is var p && double.IsFinite(p) && p > 0)
                rows.Add((times[i].GetDouble(), p));
        if (rows.Count == 0) return null;
        rows.Sort((a, b) => a.T.CompareTo(b.T));
        var prev = data.TryGetProperty("quote", out var quote) && quote.ValueKind == JsonValueKind.Object ? Num(quote, "21") ?? 0 : 0;
        var points = rows.Select(r => new object[] { NewYorkTime(r.T, "HHmm"), r.P }).ToList();
        return new StockService.MinuteResult(points, prev > 0 ? prev : 0, NewYorkTime(rows[^1].T, "yyyyMMdd"), now, null);
    }

    private static string NewYorkTime(double seconds, string format) =>
        TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeSeconds((long)seconds), NewYork).ToString(format, CultureInfo.InvariantCulture);

    private static TimeZoneInfo FindNewYork()
    {
        foreach (var id in new[] { "America/New_York", "Eastern Standard Time" })
            try { return TimeZoneInfo.FindSystemTimeZoneById(id); } catch (Exception) { }
        return TimeZoneInfo.Utc;
    }

    private static string Str(JsonElement row, string name) =>
        row.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    private static double? Num(JsonElement row, string name) =>
        row.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.GetDouble() is var d && double.IsFinite(d) ? d : null;
}
