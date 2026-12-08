using System.Text.Json;
using System.Text.Json.Serialization;

namespace PhoneBox.Agent;

/// <summary>Settings for the fork's Taiwan features (price alerts, holdings, air quality, earthquakes, weather
/// warnings, fuel prices), kept in <c>taiwan.json</c> next to config.json so the settings page, which rewrites
/// config.json, never drops them. The file is re-read when it changes; a broken file keeps the last good one.</summary>
public sealed class TaiwanExtras
{
    public List<PriceAlert> Alerts { get; set; } = [];
    public List<Holding> Holdings { get; set; } = [];
    /// <summary>"red-up" (Taiwan/China colours, the default) or "green-up", for the holdings list.</summary>
    public string Colours { get; set; } = "red-up";
    public AirOptions Air { get; set; } = new();
    public QuakeOptions Quake { get; set; } = new();
    public WarningOptions Warnings { get; set; } = new();
    public FuelOptions Fuel { get; set; } = new();
    /// <summary>The 氣象署 open data key (opendata.cwa.gov.tw), for Taiwan's own earthquake reports and warnings.</summary>
    public string CwaKey { get; set; } = "";
    /// <summary>The 環境部 open data key (data.moenv.gov.tw), for the air quality of a monitoring station.</summary>
    public string MoenvKey { get; set; } = "";

    public sealed class PriceAlert
    {
        public string Code { get; set; } = "";
        /// <summary>Notify when the price reaches or passes this.</summary>
        public double? Above { get; set; }
        /// <summary>Notify when the price falls to or under this.</summary>
        public double? Below { get; set; }
        /// <summary>Notify when the day's change reaches ±this percent.</summary>
        public double? ChangePct { get; set; }
    }

    public sealed class Holding
    {
        public string Code { get; set; } = "";
        /// <summary>Shares held (a Taiwan lot, 1 張, is 1000 shares).</summary>
        public double Shares { get; set; }
        /// <summary>Average cost per share.</summary>
        public double Cost { get; set; }
    }

    public sealed class AirOptions
    {
        public bool Enabled { get; set; } = true;
        /// <summary>The station's name (e.g. 中山), used with <see cref="MoenvKey"/>.</summary>
        public string Station { get; set; } = "中山";
        /// <summary>Where to ask Open-Meteo's model when there is no key (Taipei by default).</summary>
        public double Latitude { get; set; } = 25.0330;
        public double Longitude { get; set; } = 121.5654;
        /// <summary>Notify when the AQI reaches this; 0 turns it off.</summary>
        public int NotifyAt { get; set; } = 151;
    }

    public sealed class QuakeOptions
    {
        public bool Enabled { get; set; } = true;
        public double MinMagnitude { get; set; } = 4.5;
        public bool Notify { get; set; } = true;
    }

    public sealed class WarningOptions
    {
        /// <summary>Weather warnings (typhoon, heavy rain…) need <see cref="CwaKey"/>.</summary>
        public bool Enabled { get; set; } = true;
        public bool Notify { get; set; } = true;
    }

    public sealed class FuelOptions
    {
        public bool Enabled { get; set; } = true;
    }

    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>Codes normalized the way the watchlist is; entries with a bad code are dropped.</summary>
    internal TaiwanExtras Normalized()
    {
        Alerts = Alerts.Select(a => { a.Code = StockService.NormalizeCode(a.Code) ?? ""; return a; }).Where(a => a.Code != "").ToList();
        Holdings = Holdings.Select(h => { h.Code = StockService.NormalizeCode(h.Code) ?? ""; return h; })
            .Where(h => h.Code != "" && h.Shares != 0).ToList();
        return this;
    }
}

/// <summary>Reads <c>taiwan.json</c>, writing a starter file the first time.</summary>
public sealed class TaiwanExtrasStore(string path, ILogger<TaiwanExtrasStore> log)
{
    private readonly Lock _gate = new();
    private TaiwanExtras _current = new();
    private DateTime _stamp = DateTime.MinValue;

    public TaiwanExtrasStore(ILogger<TaiwanExtrasStore> log) : this(System.IO.Path.Combine(AppPaths.ConfigDir, "taiwan.json"), log) { }

    public string FilePath => path;

    public TaiwanExtras Get()
    {
        lock (_gate)
        {
            try
            {
                if (!File.Exists(path))
                {
                    Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
                    File.WriteAllText(path, JsonSerializer.Serialize(new TaiwanExtras(), TaiwanExtras.Json));
                }
                var stamp = File.GetLastWriteTimeUtc(path);
                if (stamp != _stamp)
                {
                    _stamp = stamp;
                    _current = (JsonSerializer.Deserialize<TaiwanExtras>(File.ReadAllText(path), TaiwanExtras.Json) ?? new()).Normalized();
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                log.LogWarning("taiwan.json not read, keeping the last good settings: {Error}", ex.Message);
            }
            return _current;
        }
    }
}
