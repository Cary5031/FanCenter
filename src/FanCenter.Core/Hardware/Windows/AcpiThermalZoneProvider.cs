using System.Diagnostics;
using FanCenter.Core.Diagnostics;
using FanCenter.Core.Model;

namespace FanCenter.Core.Hardware.Windows;

/// <summary>
/// ACPI 熱區溫度（Windows 內建「Thermal Zone Information」效能計數器，等同 WMI MSAcpi_ThermalZoneTemperature）。
/// 由主機板韌體回報，不需要驅動程式；只供顯示，不設定角色、不參與控溫。
/// </summary>
public sealed class AcpiThermalZoneProvider : IHardwareProvider
{
    private const string Category = "Thermal Zone Information";

    /// <summary>熱區讀數由韌體（常經過 EC）提供、變化緩慢，不需要每週期讀取；仍在感測器的新鮮期限（至少 5 秒）內。</summary>
    internal static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(2);

    private readonly ILogSink _log;
    private readonly List<Zone> _zones = new();
    private DateTime _lastPoll = DateTime.MinValue;
    private string _status = "尚未啟動";

    public AcpiThermalZoneProvider(ILogSink log)
    {
        _log = log;
    }

    public string Name => "ACPI 熱區";

    public string Status => _status;

    public bool IsActive => _zones.Count > 0;

    public void Open(HardwareRegistry registry)
    {
        try
        {
            if (!PerformanceCounterCategory.Exists(Category))
            {
                _status = "此系統沒有 ACPI 熱區計數器";
                return;
            }

            var category = new PerformanceCounterCategory(Category);
            var instances = category.GetInstanceNames().OrderBy(i => i, StringComparer.OrdinalIgnoreCase).ToList();
            if (instances.Count == 0)
            {
                _status = "韌體沒有提供 ACPI 熱區";
                return;
            }

            // 「High Precision Temperature」單位為 0.1 K（Windows 10 起），舊版只有整數 K 的「Temperature」
            var precise = category.CounterExists("High Precision Temperature");
            var device = registry.FirstOfKind(DeviceKind.Motherboard) ?? registry.GetOrAdd("mb:acpi", "主機板", DeviceKind.Motherboard);
            foreach (var instance in instances)
            {
                var counter = new PerformanceCounter(Category, precise ? "High Precision Temperature" : "Temperature", instance, readOnly: true);
                var label = ZoneLabel(instance);
                var sensor = new Sensor($"{device.Id}/acpi/{DeviceKeys.Slug(label)}", $"ACPI 熱區 {label}", SensorKind.Temperature, device, Name);
                device.Sensors.Add(sensor);
                _zones.Add(new Zone(counter, sensor, precise ? 10 : 1));
            }

            registry.MarkChanged();
            Update(DateTime.UtcNow);
            _status = $"{_zones.Count} 個 ACPI 熱區（只供顯示）";
        }
        catch (Exception ex) when (ex is InvalidOperationException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            _status = $"ACPI 熱區不可用：{ex.Message}";
            _log.Debug(_status);
        }
    }

    /// <summary>計數器執行個體名稱（例如 <c>\_TZ.THRM</c>）去掉 ACPI 命名空間前綴，留下熱區名稱。</summary>
    internal static string ZoneLabel(string instance)
    {
        var name = instance.Trim();
        var dot = name.LastIndexOf('.');
        if (dot >= 0)
        {
            name = name[(dot + 1)..];
        }

        name = name.Trim('\\', '_', ' ');
        return name.Length == 0 ? instance.Trim() : name.ToUpperInvariant();
    }

    /// <summary>計數器讀數（K 或 0.1 K）換算成攝氏；明顯不合理的值（未實作的熱區常回報 0 K 或固定極端值）傳回 null。</summary>
    internal static double? ToCelsius(double raw, double scale)
    {
        var celsius = (raw / scale) - 273.15;
        return celsius is > 0 and < 150 ? celsius : null;
    }

    public void Update(DateTime nowUtc)
    {
        if (_zones.Count == 0 || nowUtc - _lastPoll < PollInterval)
        {
            return;
        }

        _lastPoll = nowUtc;
        foreach (var zone in _zones)
        {
            if (!zone.Sensor.Device.PollingEnabled)
            {
                continue;
            }

            zone.Sensor.SetValue(ToCelsius(zone.Counter.NextValue(), zone.Scale), nowUtc);
        }
    }

    public void Dispose()
    {
        foreach (var zone in _zones)
        {
            zone.Counter.Dispose();
        }

        _zones.Clear();
    }

    private sealed record Zone(PerformanceCounter Counter, Sensor Sensor, double Scale);
}
