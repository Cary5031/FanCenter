namespace FanCenter.Core.Model;

/// <summary>
/// 邏輯裝置（CPU、某張 GPU、主機板、筆電 EC…）。不同 provider 可把感測器與控制通道
/// 掛到同一個裝置上（例如 LHM 提供 GPU 溫度、NVML 提供同一張 GPU 的功耗上限）。
/// </summary>
public sealed class Device
{
    public Device(string id, string name, DeviceKind kind)
    {
        Id = id;
        Name = name;
        Kind = kind;
    }

    public string Id { get; }

    public string Name { get; set; }

    public DeviceKind Kind { get; }

    /// <summary>補充說明（韌體版本、PCI 位址等）。</summary>
    public string? Detail { get; set; }

    /// <summary>是否輪詢此裝置（使用者設定）。</summary>
    public bool PollingEnabled { get; set; } = true;

    /// <summary>
    /// 這個週期暫停輪詢（自動判斷，例如筆電獨顯正在休眠，查詢會把它叫醒）。
    /// 由擁有電源狀態資訊的 provider 設定，所有讀取同一裝置的 provider 都要遵守。只在控制執行緒存取。
    /// </summary>
    public bool PollPaused { get; set; }

    public List<Sensor> Sensors { get; } = new();

    public List<IFanChannel> Fans { get; } = new();

    public List<IPowerLimitChannel> PowerLimits { get; } = new();

    public List<IPowerModeChannel> PowerModes { get; } = new();

    public Sensor? FindByRole(SensorRole role) =>
        Sensors.Where(s => s.Role == role).OrderBy(s => s.RolePriority).FirstOrDefault();

    public Sensor? FindFreshByRole(SensorRole role, DateTime nowUtc, TimeSpan maxAge) =>
        Sensors.Where(s => s.Role == role && s.IsFresh(nowUtc, maxAge))
               .OrderBy(s => s.RolePriority)
               .FirstOrDefault();

    public override string ToString() => $"{Kind}: {Name}";
}
