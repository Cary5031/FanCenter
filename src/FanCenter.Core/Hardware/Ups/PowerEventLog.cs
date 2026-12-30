using System.Text.Json;
using System.Text.Json.Serialization;
using FanCenter.Core.Diagnostics;

namespace FanCenter.Core.Hardware.Ups;

public enum PowerEventKind
{
    /// <summary>市電電壓驟降或偏低（還沒改用電池）。</summary>
    Sag,

    /// <summary>市電電壓偏高（還沒改用電池）。</summary>
    Swell,

    /// <summary>UPS 改用電池供電：停電，或市電超出 UPS 的允許範圍。</summary>
    Outage,

    /// <summary>接在 UPS 上的設備超過 UPS 的容量。</summary>
    Overload,
}

/// <summary>一次供電異常。</summary>
/// <param name="EndUtc">null＝還在發生。</param>
/// <param name="LastSeenUtc">最後一次確認還在發生的時間。</param>
/// <param name="Interrupted">結束前就讀不到 UPS（關機、睡眠、拔除 USB），所以實際結束時間不明，<paramref name="EndUtc"/> 是最後一次看到的時間。</param>
public sealed record PowerEvent(
    PowerEventKind Kind,
    DateTime StartUtc,
    DateTime? EndUtc,
    DateTime LastSeenUtc,
    double? MinVolts = null,
    double? MaxVolts = null,
    double? MaxLoadPercent = null,
    bool Interrupted = false)
{
    /// <summary>市電電壓低於這個值就當作停電；高於它代表還有電、只是超出 UPS 的允許範圍。</summary>
    internal const double DeadVolts = 50;

    [JsonIgnore]
    public string Title => Kind switch
    {
        PowerEventKind.Sag => "電壓偏低",
        PowerEventKind.Swell => "電壓偏高",
        PowerEventKind.Overload => "UPS 過載",
        _ => MinVolts is null or < DeadVolts ? "停電" : "改用電池供電",
    };

    [JsonIgnore]
    public TimeSpan Duration => (EndUtc ?? LastSeenUtc) - StartUtc;

    /// <summary>最能說明這次異常的數值，例如「最低 92 V」。</summary>
    [JsonIgnore]
    public string? Extreme => Kind switch
    {
        PowerEventKind.Overload => MaxLoadPercent is double load ? $"最高 {load:0}%" : null,
        PowerEventKind.Swell => MaxVolts is double max ? $"最高 {max:0} V" : null,
        _ => MinVolts is double min ? $"最低 {min:0} V" : null,
    };

    /// <summary>UPS 約 2 秒讀一次，所以長度是約略值。</summary>
    [JsonIgnore]
    public string DurationText
    {
        get
        {
            var d = Duration;
            var text = d.TotalMinutes < 1 ? $"{(int)d.TotalSeconds} 秒"
                : d.TotalHours < 1 ? $"{(int)d.TotalMinutes} 分 {d.Seconds} 秒"
                : $"{(int)d.TotalHours} 小時 {d.Minutes} 分";
            var brief = d.TotalSeconds < 2;
            return EndUtc is null ? (brief ? "剛開始" : $"進行中，已約 {text}")
                : Interrupted ? (brief ? "結束時間不明" : $"至少 {text}，結束時間不明")
                : brief ? "2 秒內" : $"約 {text}";
        }
    }
}

/// <summary>可選：provider 記錄的供電異常，最新的在最前面。會從控制執行緒讀取，必須傳回不可變的清單。</summary>
public interface IPowerEventSource
{
    IReadOnlyList<PowerEvent> PowerEvents { get; }
}

/// <summary>
/// 由 UPS 讀數判斷供電異常並存檔（%AppData%\FanCenter\ups-events.json）。
/// 只在讀取 UPS 的執行緒呼叫 <see cref="Add"/>；<see cref="Events"/> 任何執行緒都可以讀。
/// </summary>
internal sealed class PowerEventLog
{
    internal const int MaxEvents = 100;

    private const double MarginVolts = UpsProvider.NearLimitVolts;

    /// <summary>比平常的電壓低（或高）超過這個比例就算驟降（或驟升），即使離門檻還遠。</summary>
    internal const double RelativeChange = 0.1;

    /// <summary>回到範圍內這麼多伏特才算恢復，免得在門檻附近反覆開始又結束。</summary>
    private const double HysteresisVolts = 2;

    /// <summary>恢復正常後持續這麼久才結束，把幾秒內的連續跳動併成一次。</summary>
    internal static readonly TimeSpan SettleTime = TimeSpan.FromSeconds(4);

    /// <summary>超過這麼久沒有讀數，就不知道中間發生什麼事。</summary>
    internal static readonly TimeSpan GapTime = TimeSpan.FromSeconds(30);

    /// <summary>中斷這麼久以內而且異常還在，視為同一次。</summary>
    internal static readonly TimeSpan ResumeTime = TimeSpan.FromMinutes(10);

    private static readonly TimeSpan SaveInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan BaselineTime = TimeSpan.FromMinutes(10);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Converters = { new JsonStringEnumConverter() },
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly ILogSink _log;
    private readonly string? _path;
    private readonly List<PowerEvent> _closed = new();
    private PowerEvent? _mains;
    private PowerEvent? _overload;
    private DateTime? _mainsNormalSince;
    private DateTime? _overloadNormalSince;
    private double? _baseline;
    private DateTime _lastTime;
    private DateTime _lastSave;
    private bool _changed;
    private bool _saveFailed;
    private volatile IReadOnlyList<PowerEvent> _events = Array.Empty<PowerEvent>();

    /// <param name="path">存檔位置；null 表示不讀也不寫（命令列工具）。</param>
    public PowerEventLog(ILogSink log, string? path)
    {
        _log = log;
        _path = path;
        Load();
        Publish();
    }

    /// <summary>最新的在最前面。</summary>
    public IReadOnlyList<PowerEvent> Events => _events;

    public void Add(UpsReading r, DateTime nowUtc)
    {
        _changed = false;
        Track(ref _mains, ref _mainsNormalSince, MainsKind(r), r, nowUtc);
        Track(ref _overload, ref _overloadNormalSince, r.Overload == true ? PowerEventKind.Overload : null, r, nowUtc);
        UpdateBaseline(r, nowUtc);
        _lastTime = nowUtc;

        var open = _mains is not null || _overload is not null;
        if (_changed || open)
        {
            Publish();
        }

        // 停電時電腦隨時可能斷電，所以開始時立刻存，之後定時更新
        if (_changed || (open && nowUtc - _lastSave >= SaveInterval))
        {
            Save(nowUtc);
        }
    }

    private PowerEventKind? MainsKind(UpsReading r)
    {
        if (r.AcPresent == false || (r.AcPresent is null && r.InputVoltage is 0))
        {
            return PowerEventKind.Outage;
        }

        if (r.InputVoltage is not (> 0 and double v))
        {
            return null;
        }

        var low = Highest(r.LowTransfer + MarginVolts, _baseline * (1 - RelativeChange));
        var high = Lowest(r.HighTransfer - MarginVolts, _baseline * (1 + RelativeChange));
        var slack = _mains is null ? 0 : HysteresisVolts;
        return v <= low + slack ? PowerEventKind.Sag : v >= high - slack ? PowerEventKind.Swell : null;
    }

    /// <summary>
    /// 平常的市電電壓（約 10 分鐘的平均）。電壓只是換到另一個安全的位準時也會慢慢跟上，不會一直算成異常；
    /// 停電或接近門檻時不更新。
    /// </summary>
    private void UpdateBaseline(UpsReading r, DateTime nowUtc)
    {
        if (r.AcPresent == false || r.InputVoltage is not (> 0 and double v)
            || v <= r.LowTransfer + MarginVolts || v >= r.HighTransfer - MarginVolts)
        {
            return;
        }

        var weight = Math.Clamp((nowUtc - _lastTime) / BaselineTime, 0, GapTime / BaselineTime);
        _baseline = _baseline is double b ? b + ((v - b) * weight) : v;
    }

    private void Track(ref PowerEvent? open, ref DateTime? normalSince, PowerEventKind? kind, UpsReading r, DateTime nowUtc)
    {
        if (open is { } old)
        {
            var gap = nowUtc - old.LastSeenUtc;
            if (gap > ResumeTime || (kind is null && normalSince is null && gap > GapTime))
            {
                Close(old with { EndUtc = old.LastSeenUtc, Interrupted = true });
                open = null;
                normalSince = null;
            }
        }

        if (kind is null)
        {
            if (open is not null)
            {
                normalSince ??= nowUtc;
                if (nowUtc - normalSince >= SettleTime)
                {
                    Close(open with { EndUtc = normalSince });
                    open = null;
                    normalSince = null;
                }
            }

            return;
        }

        normalSince = null;
        var overload = kind == PowerEventKind.Overload;
        var announce = false;
        if (open is null)
        {
            open = new PowerEvent(kind.Value, nowUtc, null, nowUtc);
            _changed = announce = true;
        }
        else if (kind == PowerEventKind.Outage && open.Kind != PowerEventKind.Outage)
        {
            // 電壓先下降、後來才改用電池：是同一次異常
            open = open with { Kind = PowerEventKind.Outage };
            _changed = announce = true;
        }

        open = open with
        {
            LastSeenUtc = nowUtc,
            MinVolts = overload ? null : Lowest(open.MinVolts, r.InputVoltage),
            MaxVolts = overload ? null : Highest(open.MaxVolts, r.InputVoltage),
            MaxLoadPercent = Highest(open.MaxLoadPercent, r.LoadPercent),
        };
        if (announce)
        {
            _log.Warn($"[UPS] {open.Title}{(open.Extreme is { } x ? $"（{x}）" : string.Empty)}");
        }
    }

    private void Close(PowerEvent e)
    {
        _closed.Insert(0, e);
        if (_closed.Count > MaxEvents)
        {
            _closed.RemoveRange(MaxEvents, _closed.Count - MaxEvents);
        }

        _changed = true;
        _log.Info($"[UPS] {e.Title}結束：{e.DurationText}{(e.Extreme is { } x ? $"，{x}" : string.Empty)}");
    }

    private void Publish() => _events = new[] { _mains, _overload }.OfType<PowerEvent>().Concat(_closed)
        .OrderByDescending(e => e.StartUtc).Take(MaxEvents).ToArray();

    private void Load()
    {
        if (_path is null || !File.Exists(_path))
        {
            return;
        }

        try
        {
            var stored = JsonSerializer.Deserialize<List<PowerEvent?>>(File.ReadAllText(_path), JsonOptions) ?? new();
            foreach (var e in stored.OfType<PowerEvent>().OrderByDescending(e => e.StartUtc).Take(MaxEvents))
            {
                // 上次結束時還沒結束的：由第一筆讀數決定是延續還是中斷
                if (e.EndUtc is not null)
                {
                    _closed.Add(e);
                }
                else if (e.Kind == PowerEventKind.Overload && _overload is null)
                {
                    _overload = e;
                }
                else if (e.Kind != PowerEventKind.Overload && _mains is null)
                {
                    _mains = e;
                }
                else
                {
                    _closed.Add(e with { EndUtc = e.LastSeenUtc, Interrupted = true });
                }
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            _log.Warn($"[UPS] 讀不到供電異常紀錄，重新開始記錄：{ex.Message}");
        }
    }

    /// <summary>先寫暫存檔並確實寫入磁碟，再取代原檔：存檔時最可能剛好斷電。</summary>
    private void Save(DateTime nowUtc)
    {
        _lastSave = nowUtc;
        if (_path is null)
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var tmp = _path + ".tmp";
            using (var file = File.Create(tmp))
            {
                JsonSerializer.Serialize(file, _events, JsonOptions);
                file.Flush(flushToDisk: true);
            }

            File.Move(tmp, _path, overwrite: true);
            _saveFailed = false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (!_saveFailed)
            {
                _saveFailed = true;
                _log.Warn($"[UPS] 無法儲存供電異常紀錄：{ex.Message}");
            }
        }
    }

    private static double? Lowest(double? a, double? b) => a is null ? b : b is null ? a : Math.Min(a.Value, b.Value);

    private static double? Highest(double? a, double? b) => a is null ? b : b is null ? a : Math.Max(a.Value, b.Value);
}
