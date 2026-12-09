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

    /// <summary>無法控制（<see cref="CanControl"/> 為 false）時告訴使用者原因；null 時顯示一般說明。</summary>
    string? ReadOnlyReason => null;

    /// <summary>
    /// 這顆風扇負責散熱的溫度角色（依重要性排序），用來產生預設的智慧控溫條件與溫度極限保護。
    /// null＝依裝置種類推斷（顯示卡風扇顧 GPU、CPU 風扇顧 CPU…）。
    /// </summary>
    IReadOnlyList<SensorRole>? CoolingRoles => null;

    /// <summary>
    /// 指令為 <paramref name="commanded"/>% 時風扇實際的工作週期。有些通道的指令只是「下限」
    /// （例如 EC 轉速表的保底值），硬體會再依自己的溫度往上調；熱模型學習要用實際值。null＝與指令相同。
    /// </summary>
    double? EffectivePercent(double commanded) => null;

    /// <summary>
    /// 智慧控溫／曲線讀不到溫度時改用的安全轉速（%）。null＝交還硬體自動控制。
    /// 硬體自己的自動控制不可靠時才需要（例如 AI X1 Pro 的副風扇：BIOS 預設表顧不住記憶體，約 6 分鐘就熱到降頻）。
    /// 有值也表示「自動」模式顧不到它負責的溫度：自動模式下溫度到達極限時，引擎會暫時接手全速，降溫後再交還。
    /// </summary>
    double? FailsafePercent => null;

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

    /// <summary>補充說明（這個上限實際調整的是什麼）；null 時不顯示。</summary>
    string? Description => null;

    /// <summary>無法調整（<see cref="CanControl"/> 為 false）時告訴使用者原因；null 時顯示一般說明。</summary>
    string? ReadOnlyReason => null;

    /// <summary>
    /// 硬體目前是否已經是這個上限。一個通道背後有多個上限（例如 CPU 的 STAPM／Fast／Slow）時，
    /// <see cref="CurrentLimitWatts"/> 只是代表值，要全部相符才算；null＝用 <see cref="CurrentLimitWatts"/> 比較。
    /// </summary>
    bool? IsAt(double watts) => null;

    void SetLimit(double watts);

    /// <summary>
    /// 還原為 <paramref name="watts"/> 所代表的原始設定（<see cref="StartupLimitWatts"/> 或當機前記錄的值）。
    /// 多個上限的通道會還原當初各自的值，而不是全部設成同一個數字。
    /// </summary>
    void Restore(double watts) => SetLimit(watts);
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
