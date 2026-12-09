using System.Diagnostics;
using FanCenter.Core.Diagnostics;
using FanCenter.Core.Model;

namespace FanCenter.Core.Hardware.Windows;

/// <summary>
/// Windows 內建的「Energy Meter」效能計數器（Intel RAPL／AMD 等透過 EMI 暴露）。
/// 不需要核心驅動程式即可取得 CPU 封裝功耗（單位 mW）。
/// </summary>
public sealed class EnergyMeterProvider : IHardwareProvider
{
    private const string Category = "Energy Meter";
    private readonly ILogSink _log;
    private readonly List<(PerformanceCounter Counter, Sensor Sensor)> _counters = new();
    private string _status = "尚未啟動";

    public EnergyMeterProvider(ILogSink log)
    {
        _log = log;
    }

    public string Name => "Windows Energy Meter (RAPL)";

    public string Status => _status;

    public bool IsActive => _counters.Count > 0;

    public void Open(HardwareRegistry registry)
    {
        try
        {
            if (!PerformanceCounterCategory.Exists(Category))
            {
                _status = "此系統沒有 Energy Meter 計數器";
                return;
            }

            var instances = new PerformanceCounterCategory(Category).GetInstanceNames();
            var cpu = registry.FirstOfKind(DeviceKind.Cpu) ?? registry.GetOrAdd("cpu:rapl#0", "CPU", DeviceKind.Cpu);
            foreach (var instance in instances.OrderBy(i => i, StringComparer.OrdinalIgnoreCase))
            {
                var lower = instance.ToLowerInvariant();
                (string Key, string Label, SensorRole Role)? spec = lower switch
                {
                    _ when lower.EndsWith("_pkg", StringComparison.Ordinal) => ("pkg", "CPU 封裝功耗 (RAPL)", SensorRole.CpuPower),
                    _ when lower.EndsWith("_pp0", StringComparison.Ordinal) => ("pp0", "CPU 核心功耗 (RAPL)", SensorRole.None),
                    _ when lower.EndsWith("_pp1", StringComparison.Ordinal) => ("pp1", "內建顯示功耗 (RAPL)", SensorRole.None),
                    _ when lower.EndsWith("_dram", StringComparison.Ordinal) => ("dram", "記憶體功耗 (RAPL)", SensorRole.None),
                    _ => null,
                };
                if (spec is null)
                {
                    continue;
                }

                var counter = new PerformanceCounter(Category, "Power", instance, readOnly: true);
                counter.NextValue();
                var sensor = new Sensor($"{cpu.Id}/rapl/{spec.Value.Key}", spec.Value.Label, SensorKind.Power, cpu, Name)
                {
                    Role = spec.Value.Role,
                    RolePriority = 1,
                };
                cpu.Sensors.Add(sensor);
                _counters.Add((counter, sensor));
            }

            registry.MarkChanged();
            _status = _counters.Count > 0 ? $"{_counters.Count} 個 RAPL 功耗計數器" : "找不到 RAPL 計數器";
        }
        catch (Exception ex) when (ex is InvalidOperationException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            _status = $"Energy Meter 不可用：{ex.Message}";
            _log.Debug(_status);
        }
    }

    public void Update(DateTime nowUtc)
    {
        foreach (var (counter, sensor) in _counters)
        {
            if (!sensor.Device.PollingEnabled)
            {
                continue;
            }

            var milliwatts = counter.NextValue();
            sensor.SetValue(milliwatts is >= 0 and < 2_000_000 ? milliwatts / 1000.0 : null, nowUtc);
        }
    }

    public void Dispose()
    {
        foreach (var (counter, _) in _counters)
        {
            counter.Dispose();
        }

        _counters.Clear();
    }
}
