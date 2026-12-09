using System.Text.Json;
using System.Text.Json.Serialization;
using FanCenter.Core.Model;

namespace FanCenter.Core.Config;

public enum FanControlMode
{
    /// <summary>交還硬體／驅動程式自動控制。</summary>
    Auto,

    /// <summary>固定百分比。</summary>
    Manual,

    /// <summary>單一感測器的溫度曲線。</summary>
    Curve,

    /// <summary>智慧控溫（多目標預測控制）。</summary>
    Smart,
}

public enum AcousticProfile
{
    Quiet,
    Balanced,
    Performance,
}

public enum PowerLimitMode
{
    /// <summary>不管理（維持硬體目前設定）。</summary>
    Unmanaged,

    /// <summary>固定功耗上限。</summary>
    Manual,

    /// <summary>智慧功耗調節：風扇到上限仍超溫時自動降低功耗上限。</summary>
    Smart,
}

public sealed class AppConfig
{
    public static readonly JsonSerializerOptions JsonOptions = CreateJsonOptions();

    public int Version { get; set; } = 1;

    /// <summary>控制迴圈週期（毫秒）。</summary>
    public int PollIntervalMs { get; set; } = 1000;

    /// <summary>環境（進風）溫度估計值，熱模型以此為基準。</summary>
    public double AmbientTemperature { get; set; } = 26;

    /// <summary>結束程式時把功耗上限與效能模式還原為啟動時的值。</summary>
    public bool RestorePowerOnExit { get; set; } = true;

    /// <summary>啟用實驗性 MSI 筆電 EC 風扇／效能模式控制（需重新啟動）。</summary>
    public bool EnableMsiEcControl { get; set; }

    /// <summary>智慧控溫線上學習熱模型。</summary>
    public bool LearningEnabled { get; set; } = true;

    public bool MinimizeToTray { get; set; } = true;

    public bool StartMinimized { get; set; }

    /// <summary>使用者在啟動時選擇不安裝 PawnIO：之後不再詢問（仍可在設定頁安裝）。</summary>
    public bool PawnIoPromptDismissed { get; set; }

    /// <summary>停止輪詢的裝置 Id（例如筆電獨顯，避免把它喚醒）。</summary>
    public List<string> DisabledDevices { get; set; } = new();

    public Dictionary<string, FanConfig> Fans { get; set; } = new();

    /// <summary>共用散熱模組的雙風扇同步（筆電 CPU／GPU 風扇）。</summary>
    public FanSyncConfig FanSync { get; set; } = new();

    public Dictionary<string, PowerLimitConfig> PowerLimits { get; set; } = new();

    /// <summary>效能模式通道 Id → 選項 Key。未列出的通道不管理。</summary>
    public Dictionary<string, string> PowerModes { get; set; } = new();

    public AppConfig Clone() =>
        JsonSerializer.Deserialize<AppConfig>(JsonSerializer.Serialize(this, JsonOptions), JsonOptions)!;

    public FanConfig GetFan(string fanId) => Fans.TryGetValue(fanId, out var cfg) ? cfg : new FanConfig();

    private static JsonSerializerOptions CreateJsonOptions()
    {
        var options = new JsonSerializerOptions
        {
            WriteIndented = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        };
        options.Converters.Add(new JsonStringEnumConverter());
        return options;
    }
}

public sealed class FanConfig
{
    public FanControlMode Mode { get; set; } = FanControlMode.Auto;

    public double ManualPercent { get; set; } = 50;

    /// <summary>使用者設定的最低轉速（%）。</summary>
    public double MinPercent { get; set; }

    /// <summary>使用者設定的最高轉速（%），也就是「噪音上限」。</summary>
    public double MaxPercent { get; set; } = 100;

    public CurveConfig Curve { get; set; } = new();

    public SmartConfig Smart { get; set; } = new();
}

/// <summary>
/// 共用散熱模組的雙風扇同步。筆電的 CPU 與 GPU 風扇吹的是同一組熱導管與散熱鰭片：
/// CPU 或 GPU 任一溫度過高時，讓兩個風扇以相同（較高的）轉速一起運轉，比只靠一個風扇拚全速更有效。
/// 只影響非自動模式的風扇；同步只會提高轉速，也不超過各風扇的最高轉速。
/// </summary>
public sealed class FanSyncConfig
{
    public bool Enabled { get; set; } = true;

    /// <summary>CPU 溫度達到此值（°C）時同步。</summary>
    public double CpuThreshold { get; set; } = 85;

    /// <summary>GPU 溫度（風扇監看的 GPU 溫度中最高者，通常是熱點）達到此值（°C）時同步。</summary>
    public double GpuThreshold { get; set; } = 85;

    /// <summary>CPU 與 GPU 都降到「門檻 − 此值」以下才解除同步（°C）。</summary>
    public double Hysteresis { get; set; } = 5;
}

public sealed record CurvePoint(double Temperature, double Percent);

public sealed class CurveConfig
{
    public string? SensorId { get; set; }

    public List<CurvePoint> Points { get; set; } = new()
    {
        new CurvePoint(40, 30),
        new CurvePoint(60, 45),
        new CurvePoint(75, 70),
        new CurvePoint(85, 100),
    };

    /// <summary>降溫時的遲滯（°C），避免在門檻附近來回切換。</summary>
    public double Hysteresis { get; set; } = 3;
}

public sealed class SmartConfig
{
    public AcousticProfile Profile { get; set; } = AcousticProfile.Balanced;

    public List<ThermalConstraintConfig> Constraints { get; set; } = new();

    /// <summary>升速率（%/秒）；null 依聲學設定檔。</summary>
    public double? RampUpPerSecond { get; set; }

    /// <summary>降速率（%/秒）；null 依聲學設定檔。</summary>
    public double? RampDownPerSecond { get; set; }

    /// <summary>需求下降後延遲多久才開始降速（秒）；null 依聲學設定檔。</summary>
    public double? SpinDownDelaySeconds { get; set; }

    /// <summary>
    /// 依系統總熱負載（GPU＋CPU 功耗）提高最低轉速。適合機殼風扇：機殼內空氣溫升約與
    /// 「熱量 ÷ 風量」成正比，先把熱空氣排出去，顯示卡與 CPU 風扇就不必轉那麼快。
    /// </summary>
    public bool HeatLoadAssist { get; set; }
}

/// <summary>一個溫度限制條件：讓某個感測器維持在目標溫度以下。</summary>
public sealed class ThermalConstraintConfig
{
    public string SensorId { get; set; } = string.Empty;

    public SensorRole Role { get; set; }

    public string? Label { get; set; }

    public double Target { get; set; } = 80;

    public double Critical { get; set; } = 95;

    /// <summary>相對於聲學設定檔預設目標的偏移（切換設定檔時保留使用者的調整）。</summary>
    public double TargetOffset { get; set; }

    public bool Enabled { get; set; } = true;

    /// <summary>
    /// 是否使用學習模型做前饋。輔助型限制（例如機殼風扇顧 GPU 溫度）設為 false，
    /// 因為它對該溫度的影響與主要風扇混在一起，無法可靠辨識。
    /// </summary>
    public bool UseModel { get; set; } = true;

    /// <summary>熱源功耗感測器（前饋用）。</summary>
    public string? PowerSensorId { get; set; }

    /// <summary>記憶體控制器負載感測器（記憶體溫度前饋用）。</summary>
    public string? LoadSensorId { get; set; }
}

public sealed class PowerLimitConfig
{
    public PowerLimitMode Mode { get; set; } = PowerLimitMode.Unmanaged;

    /// <summary>手動功耗上限，或智慧模式的上界（null＝預設值）。</summary>
    public double? LimitWatts { get; set; }

    /// <summary>智慧模式可降到的最低功耗（null＝預設值的 65%）。</summary>
    public double? SmartMinWatts { get; set; }

    /// <summary>智慧模式額外容許的溫度餘裕（°C）：超過「目標＋餘裕」才降功耗。</summary>
    public double SmartBand { get; set; } = 1.5;
}
