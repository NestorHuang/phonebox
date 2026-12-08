using System.Globalization;
using System.Text.Json;

namespace PhoneBox.Agent;

/// <summary>The day's minute prices for Taiwan codes, recorded by the agent from the quotes it polls, because MIS
/// has no per-stock minute series. A minute keeps its last price. Only quotes from today's session (09:00–13:30
/// Taipei time) are taken, so the chart starts when the agent started that day; the day is saved to a file so a
/// restart keeps what was recorded.</summary>
public sealed class TaiwanTicks(string? path = null)
{
    private readonly Lock _gate = new();
    private string _date = "";
    private Dictionary<string, SortedDictionary<string, double>> _points = [];
    private Dictionary<string, double> _prevClose = [];
    private bool _loaded;

    /// <summary>Records <paramref name="q"/> if it is a Taiwan quote from today's trading session.
    /// <paramref name="today"/> is the Taipei date as yyyyMMdd.</summary>
    public bool Record(StockQuote q, string today)
    {
        if (!TaiwanStocks.Owns(q.Code) || q.Price <= 0 || q.Time.Length < 12 || !q.Time.StartsWith(today, StringComparison.Ordinal))
            return false;
        var hhmm = q.Time[8..12];
        if (string.CompareOrdinal(hhmm, "0900") < 0 || string.CompareOrdinal(hhmm, "1330") > 0) return false;
        lock (_gate)
        {
            Load();
            if (_date != today)
            {
                _date = today;
                _points = [];
                _prevClose = [];
            }
            if (!_points.TryGetValue(q.Code, out var series)) _points[q.Code] = series = new(StringComparer.Ordinal);
            var changed = !series.TryGetValue(hhmm, out var old) || old != q.Price;
            series[hhmm] = q.Price;
            if (q.PrevClose > 0) _prevClose[q.Code] = q.PrevClose;
            return changed;
        }
    }

    /// <summary>The recorded day for <paramref name="code"/>, oldest first, as the chart's [hhmm, price] pairs.</summary>
    public StockService.MinuteResult Minutes(string code, long now)
    {
        lock (_gate)
        {
            Load();
            if (!_points.TryGetValue(code, out var series) || series.Count == 0)
                return new StockService.MinuteResult([], 0, _date, now, null);
            var points = series.Select(kv => new object[] { kv.Key, kv.Value }).ToList();
            return new StockService.MinuteResult(points, _prevClose.GetValueOrDefault(code), _date, now, null);
        }
    }

    /// <summary>Writes the day to the file (called after a poll that changed something).</summary>
    public void Save()
    {
        if (path is null) return;
        string json;
        lock (_gate) json = JsonSerializer.Serialize(new Day(_date, _points.ToDictionary(kv => kv.Key, kv => new Dictionary<string, double>(kv.Value)), _prevClose));
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, json);
            File.Move(tmp, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private void Load()
    {
        if (_loaded) return;
        _loaded = true;
        if (path is null || !File.Exists(path)) return;
        try
        {
            var day = JsonSerializer.Deserialize<Day>(File.ReadAllText(path));
            if (day is null) return;
            _date = day.Date;
            _points = day.Points.ToDictionary(kv => kv.Key, kv => new SortedDictionary<string, double>(kv.Value, StringComparer.Ordinal));
            _prevClose = day.PrevClose;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { }
    }

    private sealed record Day(string Date, Dictionary<string, Dictionary<string, double>> Points, Dictionary<string, double> PrevClose);

    private static readonly TimeZoneInfo Taipei = FindTaipei();

    private static TimeZoneInfo FindTaipei()
    {
        foreach (var id in new[] { "Asia/Taipei", "Taipei Standard Time" })
            try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
            catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException) { }
        return TimeZoneInfo.CreateCustomTimeZone("UTC+8", TimeSpan.FromHours(8), "UTC+8", "UTC+8");
    }

    internal static DateTime TaipeiNow(DateTimeOffset utc) => TimeZoneInfo.ConvertTime(utc, Taipei).DateTime;

    internal static string TaipeiDate(DateTimeOffset utc) => TaipeiNow(utc).ToString("yyyyMMdd", CultureInfo.InvariantCulture);

    /// <summary>True on a weekday between 08:55 and 13:35 Taipei time (holidays are not known here).</summary>
    internal static bool InSession(DateTimeOffset utc)
    {
        var t = TaipeiNow(utc);
        if (t.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) return false;
        var minutes = t.Hour * 60 + t.Minute;
        return minutes is >= 8 * 60 + 55 and <= 13 * 60 + 35;
    }
}
