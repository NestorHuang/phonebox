using System.Globalization;
using System.Text.Json;

namespace PhoneBox.Agent;

/// <summary>The fork's stock extras, run on the agent so the phone app needs no change:
/// price alerts (a phone notification when a price crosses a line or the day's change passes a percent),
/// holdings (profit and loss, pushed as the "tw-holdings" value for a Pushed value widget), and the
/// Taiwan minute prices recorded for the intraday chart (TaiwanTicks). Settings live in taiwan.json.</summary>
public sealed class StockWatch(StockService stocks, TaiwanExtrasStore extras, PushStore push, ILogger<StockWatch> log) : BackgroundService
{
    internal const string HoldingsKey = "tw-holdings";
    private readonly AlertState _alerts = new();
    private string _lastHoldings = "";

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        await Task.Delay(TimeSpan.FromSeconds(10), ct);
        while (!ct.IsCancellationRequested)
        {
            try { Poll(DateTimeOffset.UtcNow); }
            catch (Exception ex) { log.LogWarning(ex, "stock watch failed"); }
            await Task.Delay(TimeSpan.FromSeconds(30), ct);
        }
    }

    internal void Poll(DateTimeOffset utc)
    {
        var x = extras.Get();
        stocks.ExtraCodes = x.Alerts.Select(a => a.Code).Concat(x.Holdings.Select(h => h.Code)).Distinct().ToArray();
        var recordTaiwan = TaiwanTicks.InSession(utc);
        if (x.Alerts.Count == 0 && x.Holdings.Count == 0 && !recordTaiwan) return;
        var quotes = stocks.AllQuotes();
        if (quotes.Count == 0) return;

        if (recordTaiwan)
        {
            var today = TaiwanTicks.TaipeiDate(utc);
            var changed = false;
            foreach (var q in quotes.Values) changed |= stocks.Ticks.Record(q, today);
            if (changed) stocks.Ticks.Save();
        }

        foreach (var n in _alerts.Check(x.Alerts, quotes, TaiwanTicks.TaipeiDate(utc)))
            push.Emit("notify", JsonSerializer.SerializeToElement(new { title = "股價提醒", text = n, level = "warn", vibrate = true, sound = true, seconds = 10 }));

        if (x.Holdings.Count > 0)
        {
            var view = Holdings(x.Holdings, quotes, x.Colours != "green-up");
            var json = JsonSerializer.Serialize(view);
            if (json != _lastHoldings && push.Set(HoldingsKey, JsonSerializer.SerializeToElement(view), null) is null) _lastHoldings = json;
        }
    }

    /// <summary>Edge-triggered alerts: each condition notifies when it becomes true, and again only after it was
    /// false in between (or on a new day).</summary>
    internal sealed class AlertState
    {
        private readonly Dictionary<string, bool> _on = [];
        private string _day = "";

        public List<string> Check(IEnumerable<TaiwanExtras.PriceAlert> alerts, IReadOnlyDictionary<string, StockQuote> quotes, string day)
        {
            if (day != _day) { _day = day; _on.Clear(); }
            var fired = new List<string>();
            foreach (var a in alerts)
            {
                if (!quotes.TryGetValue(a.Code, out var q)) continue;
                var name = q.Name;
                var price = Price(q.Price);
                var pct = Pct(q.ChangePct);
                if (a.Above is { } hi && Edge(a.Code + "|above|" + hi, q.Price >= hi))
                    fired.Add($"{name} {price} 漲破 {Price(hi)}（{pct}）");
                if (a.Below is { } lo && Edge(a.Code + "|below|" + lo, q.Price <= lo))
                    fired.Add($"{name} {price} 跌破 {Price(lo)}（{pct}）");
                if (a.ChangePct is { } p && p > 0 && Edge(a.Code + "|pct|" + p, Math.Abs(q.ChangePct) >= p))
                    fired.Add($"{name} {price} 今日{(q.ChangePct >= 0 ? "漲" : "跌")} {pct}，超過 ±{p.ToString(CultureInfo.InvariantCulture)}%");
            }
            return fired;
        }

        private bool Edge(string key, bool now)
        {
            var was = _on.GetValueOrDefault(key);
            _on[key] = now;
            return now && !was;
        }
    }

    /// <summary>The Pushed value for holdings: a list with today's and the total profit per currency first, then a
    /// row per holding. Colours by level: with red-up, a gain is "error" (red) and a loss "ok" (green).</summary>
    internal static object Holdings(IEnumerable<TaiwanExtras.Holding> holdings, IReadOnlyDictionary<string, StockQuote> quotes, bool redUp)
    {
        string Level(double v) => v == 0 ? "" : (v > 0) == redUp ? "error" : "ok";
        var rows = new List<object>();
        var totals = new List<object>();
        foreach (var group in holdings.Where(h => quotes.ContainsKey(h.Code)).GroupBy(h => Currency(h.Code)))
        {
            double today = 0, gain = 0, cost = 0;
            foreach (var h in group)
            {
                var q = quotes[h.Code];
                var dayGain = q.Change * h.Shares;
                var total = (q.Price - h.Cost) * h.Shares;
                today += dayGain;
                gain += total;
                cost += h.Cost * h.Shares;
                var totalPct = h.Cost > 0 ? total / (h.Cost * h.Shares) * 100 : 0;
                rows.Add(new { label = q.Name + " " + Shares(h.Code, h.Shares), value = $"今 {Money(dayGain)} · 總 {Money(total)}（{Pct(totalPct)}）", level = Level(total) });
            }
            var pct = cost > 0 ? gain / cost * 100 : 0;
            totals.Add(new { label = "今日 " + group.Key, value = Money(today), level = Level(today) });
            totals.Add(new { label = "未實現 " + group.Key, value = $"{Money(gain)}（{Pct(pct)}）", level = Level(gain) });
        }
        return new { title = "持股損益", items = totals.Concat(rows).ToList() };
    }

    private static string Currency(string code) =>
        code.StartsWith("tw", StringComparison.Ordinal) ? "NT$" : code.StartsWith("us", StringComparison.Ordinal) ? "US$"
        : code.StartsWith("hk", StringComparison.Ordinal) ? "HK$" : "¥";

    private static string Shares(string code, double shares) =>
        code.StartsWith("tw", StringComparison.Ordinal) && shares % 1000 == 0 ? $"{shares / 1000:0.##}張"
        : shares.ToString("#,0.####", CultureInfo.InvariantCulture) + "股";

    private static string Money(double v)
    {
        var r = Math.Round(v);
        return r == 0 ? "0" : (r > 0 ? "+" : "") + r.ToString("#,0", CultureInfo.InvariantCulture);
    }
    private static string Price(double v) => v.ToString("#,0.####", CultureInfo.InvariantCulture);
    private static string Pct(double v) => (v > 0 ? "+" : "") + v.ToString("0.00", CultureInfo.InvariantCulture) + "%";
}
