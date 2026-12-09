using System.Text;
using FanCenter.Core.Model;

namespace FanCenter.Core.Hardware;

/// <summary>
/// 硬體提供者（provider）介面。<see cref="Open"/> 與 <see cref="Update"/> 只在控制引擎執行緒呼叫。
/// </summary>
public interface IHardwareProvider : IDisposable
{
    string Name { get; }

    /// <summary>給使用者看的狀態說明。</summary>
    string Status { get; }

    bool IsActive { get; }

    void Open(HardwareRegistry registry);

    void Update(DateTime nowUtc);
}

/// <summary>可選：provider 內部各元件的讀取耗時（診斷用，只在控制執行緒讀取）。</summary>
public interface IProviderBreakdown
{
    IReadOnlyList<(string Name, double AverageMilliseconds, double MaxMilliseconds)> Breakdown { get; }
}

/// <summary>
/// 可選：provider 自己發現、要讓使用者知道的狀況（例如其他程式改動了它管理的硬體設定）。
/// 引擎每個週期讀取一次（控制執行緒），交給警示去彈跳處理。
/// </summary>
public interface IProviderAlerts
{
    IEnumerable<ProviderAlert> Alerts { get; }
}

/// <param name="StickySeconds">條件消失後警示還要保留多久（秒）。</param>
public sealed record ProviderAlert(Engine.EngineAlert Alert, double StickySeconds = 30);

/// <summary>所有 provider 共用的裝置登錄表。</summary>
public sealed class HardwareRegistry
{
    private readonly List<Device> _devices = new();
    private readonly Dictionary<string, Device> _byId = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<Device> Devices => _devices;

    /// <summary>結構變動時遞增（新增裝置／感測器／通道）。</summary>
    public int Version { get; private set; }

    public Device GetOrAdd(string id, string name, DeviceKind kind)
    {
        if (_byId.TryGetValue(id, out var existing))
        {
            return existing;
        }

        var device = new Device(id, name, kind);
        _byId[id] = device;
        _devices.Add(device);
        Version++;
        return device;
    }

    public Device? Find(string id) => _byId.GetValueOrDefault(id);

    public Device? FirstOfKind(DeviceKind kind) => _devices.FirstOrDefault(d => d.Kind == kind);

    public IEnumerable<Device> OfKind(DeviceKind kind) => _devices.Where(d => d.Kind == kind);

    public IEnumerable<Sensor> Sensors => _devices.SelectMany(d => d.Sensors);

    public IEnumerable<IFanChannel> Fans => _devices.SelectMany(d => d.Fans);

    public IEnumerable<IPowerLimitChannel> PowerLimits => _devices.SelectMany(d => d.PowerLimits);

    public IEnumerable<IPowerModeChannel> PowerModes => _devices.SelectMany(d => d.PowerModes);

    public void MarkChanged() => Version++;
}

public static class DeviceKeys
{
    public static string Slug(string name)
    {
        var lower = name.ToLowerInvariant()
            .Replace("(r)", string.Empty, StringComparison.Ordinal)
            .Replace("(tm)", string.Empty, StringComparison.Ordinal)
            .Replace("®", string.Empty, StringComparison.Ordinal)
            .Replace("™", string.Empty, StringComparison.Ordinal);
        var sb = new StringBuilder(lower.Length);
        var dash = false;
        foreach (var c in lower)
        {
            if (char.IsLetterOrDigit(c))
            {
                sb.Append(c);
                dash = false;
            }
            else if (!dash && sb.Length > 0)
            {
                sb.Append('-');
                dash = true;
            }
        }

        return sb.ToString().TrimEnd('-');
    }

    public static string Gpu(string name, int ordinal) => $"gpu:{Slug(name)}#{ordinal}";

    public static string Cpu(string name, int ordinal) => $"cpu:{Slug(name)}#{ordinal}";

    /// <summary>為同名裝置配發序號（0, 1, 2…）。</summary>
    public static int NextOrdinal(Dictionary<string, int> counters, string slug)
    {
        counters.TryGetValue(slug, out var n);
        counters[slug] = n + 1;
        return n;
    }
}
