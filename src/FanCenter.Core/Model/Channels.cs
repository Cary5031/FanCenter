namespace FanCenter.Core.Model;

/// <summary>一個可監看（且可能可控制）的風扇通道。所有方法只能在控制引擎執行緒呼叫。</summary>
public interface IFanChannel
{
    string Id { get; }

    string Name { get; }

    Device Device { get; }

    bool CanControl { get; }

    /// <summary>硬體接受的最低非零工作週期（例如 NVIDIA 30%）。</summary>
    double MinPercent { get; }

    double MaxPercent { get; }

    /// <summary>軟體是否可以讓風扇停轉（0%）。</summary>
    bool AllowsZero { get; }

    Sensor? RpmSensor { get; }

    Sensor? DutySensor { get; }

    bool IsSoftwareControlled { get; }

    double? LastCommandedPercent { get; }

    void SetPercent(double percent);

    /// <summary>交還給硬體／驅動程式的自動控制。</summary>
    void Release();
}

/// <summary>連續可調的功耗上限（例如 NVIDIA GPU 功耗牆）。</summary>
public interface IPowerLimitChannel
{
    string Id { get; }

    string Name { get; }

    Device Device { get; }

    bool CanControl { get; }

    double MinWatts { get; }

    double MaxWatts { get; }

    double DefaultWatts { get; }

    double? CurrentLimitWatts { get; }

    /// <summary>程式啟動時讀到的值，用於還原。</summary>
    double? StartupLimitWatts { get; }

    /// <summary>目前耗電量。</summary>
    Sensor? PowerSensor { get; }

    void SetLimit(double watts);
}

public sealed record PowerModeOption(string Key, string Name, string? Description = null);

/// <summary>離散的效能／功耗模式（例如 MSI Shift 模式、CPU 加速策略）。</summary>
public interface IPowerModeChannel
{
    string Id { get; }

    string Name { get; }

    Device Device { get; }

    bool CanControl { get; }

    IReadOnlyList<PowerModeOption> Options { get; }

    string? CurrentKey { get; }

    string? StartupKey { get; }

    string? Description { get; }

    /// <summary>無法切換（<see cref="CanControl"/> 為 false）時告訴使用者原因與如何開啟；可切換時為 null。</summary>
    string? ReadOnlyReason => null;

    void SetMode(string key);
}

public sealed class HardwareException : Exception
{
    public HardwareException(string message) : base(message)
    {
    }

    public HardwareException(string message, Exception inner) : base(message, inner)
    {
    }
}
