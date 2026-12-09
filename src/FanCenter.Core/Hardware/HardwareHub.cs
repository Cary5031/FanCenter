using FanCenter.Core.Diagnostics;
using FanCenter.Core.Model;

namespace FanCenter.Core.Hardware;

/// <summary>彙整所有 provider，提供以 Id 查詢感測器與控制通道的索引。</summary>
public sealed class HardwareHub : IDisposable
{
    private readonly List<IHardwareProvider> _providers;
    private readonly ILogSink _log;
    private readonly Dictionary<string, Sensor> _sensors = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, IFanChannel> _fans = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, IPowerLimitChannel> _powerLimits = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, IPowerModeChannel> _powerModes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<IHardwareProvider, (string Message, DateTime Time)> _lastErrors = new();
    private readonly Dictionary<IHardwareProvider, ProviderTiming> _timings = new();
    private int _indexedVersion = -1;

    /// <summary>單一 provider 讀取耗時超過此值（平均）就記錄警告：會明顯拖慢控制週期。</summary>
    public const double SlowProviderMilliseconds = 500;

    public HardwareHub(IEnumerable<IHardwareProvider> providers, ILogSink log)
    {
        _providers = providers.ToList();
        _log = log;
    }

    public HardwareRegistry Registry { get; } = new();

    public IReadOnlyList<IHardwareProvider> Providers => _providers;

    public IEnumerable<Sensor> Sensors => Registry.Sensors;

    public IEnumerable<IFanChannel> Fans => Registry.Fans;

    public IEnumerable<IPowerLimitChannel> PowerLimits => Registry.PowerLimits;

    public IEnumerable<IPowerModeChannel> PowerModes => Registry.PowerModes;

    public bool IsOpen { get; private set; }

    public void Open()
    {
        if (IsOpen)
        {
            return;
        }

        IsOpen = true;
        foreach (var provider in _providers)
        {
            try
            {
                provider.Open(Registry);
                _log.Info($"[{provider.Name}] {provider.Status}");
            }
            catch (Exception ex)
            {
                _log.Error($"[{provider.Name}] 初始化失敗", ex);
            }
        }

        EnsureIndex();
    }

    public void Update(DateTime nowUtc)
    {
        foreach (var provider in _providers)
        {
            if (!provider.IsActive)
            {
                continue;
            }

            var started = System.Diagnostics.Stopwatch.GetTimestamp();
            try
            {
                provider.Update(nowUtc);
            }
            catch (Exception ex)
            {
                // 同一錯誤每分鐘最多記錄一次，避免洗版
                var message = ex.Message;
                if (!_lastErrors.TryGetValue(provider, out var last) || last.Message != message || nowUtc - last.Time > TimeSpan.FromMinutes(1))
                {
                    _log.Warn($"[{provider.Name}] 更新失敗", ex);
                    _lastErrors[provider] = (message, nowUtc);
                }
            }
            finally
            {
                Record(provider, System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds, nowUtc);
            }
        }

        EnsureIndex();
    }

    /// <summary>各 provider 最近的讀取耗時（毫秒）：最後一次、平滑平均、最大值。</summary>
    public IReadOnlyList<ProviderTiming> Timings =>
        _providers.Where(_timings.ContainsKey).Select(p => _timings[p]).ToList();

    private void Record(IHardwareProvider provider, double ms, DateTime nowUtc)
    {
        var timing = _timings.GetValueOrDefault(provider) ?? (_timings[provider] = new ProviderTiming(provider.Name));
        timing.Add(ms);
        if (timing.Average >= SlowProviderMilliseconds && timing.Samples >= 5 && nowUtc - timing.WarnedAt > TimeSpan.FromMinutes(30))
        {
            timing.WarnedAt = nowUtc;
            _log.Warn($"[{provider.Name}] 讀取耗時平均 {timing.Average:0} ms（最大 {timing.Max:0} ms），會拖慢控制週期");
        }
    }

    public Sensor? FindSensor(string? id) => id is null ? null : _sensors.GetValueOrDefault(id);

    public IFanChannel? FindFan(string? id) => id is null ? null : _fans.GetValueOrDefault(id);

    public IPowerLimitChannel? FindPowerLimit(string? id) => id is null ? null : _powerLimits.GetValueOrDefault(id);

    public IPowerModeChannel? FindPowerMode(string? id) => id is null ? null : _powerModes.GetValueOrDefault(id);

    private void EnsureIndex()
    {
        if (_indexedVersion == Registry.Version)
        {
            return;
        }

        _sensors.Clear();
        _fans.Clear();
        _powerLimits.Clear();
        _powerModes.Clear();
        foreach (var device in Registry.Devices)
        {
            foreach (var s in device.Sensors)
            {
                if (!_sensors.TryAdd(s.Id, s))
                {
                    _log.Debug($"重複的感測器 Id：{s.Id}");
                }
            }

            foreach (var f in device.Fans)
            {
                _fans.TryAdd(f.Id, f);
            }

            foreach (var p in device.PowerLimits)
            {
                _powerLimits.TryAdd(p.Id, p);
            }

            foreach (var m in device.PowerModes)
            {
                _powerModes.TryAdd(m.Id, m);
            }
        }

        _indexedVersion = Registry.Version;
    }

    public void Dispose()
    {
        foreach (var provider in _providers)
        {
            try
            {
                provider.Dispose();
            }
            catch (Exception ex)
            {
                _log.Warn($"[{provider.Name}] 關閉時發生錯誤", ex);
            }
        }
    }
}

/// <summary>一個 provider 的讀取耗時統計（只在控制執行緒更新）。</summary>
public sealed class ProviderTiming
{
    public ProviderTiming(string name)
    {
        Name = name;
    }

    public string Name { get; }

    public int Samples { get; private set; }

    public double Last { get; private set; }

    /// <summary>指數平滑平均（約最近 10 次）。</summary>
    public double Average { get; private set; }

    public double Max { get; private set; }

    internal DateTime WarnedAt { get; set; } = DateTime.MinValue;

    internal void Add(double ms)
    {
        Samples++;
        Last = ms;
        Average = Samples == 1 ? ms : (Average * 0.9) + (ms * 0.1);
        Max = Math.Max(Max, ms);
    }
}
