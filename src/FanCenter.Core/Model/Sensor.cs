namespace FanCenter.Core.Model;

/// <summary>
/// 一個感測器。數值只由控制引擎執行緒寫入；UI 透過 <see cref="Engine.EngineSnapshot"/> 讀取。
/// </summary>
public sealed class Sensor
{
    public Sensor(string id, string name, SensorKind kind, Device device, string source)
    {
        Id = id;
        Name = name;
        Kind = kind;
        Device = device;
        Source = source;
    }

    /// <summary>穩定的唯一識別碼（設定檔以此參照感測器）。</summary>
    public string Id { get; }

    public string Name { get; }

    public SensorKind Kind { get; }

    public Device Device { get; }

    /// <summary>資料來源（provider 名稱）。</summary>
    public string Source { get; }

    public SensorRole Role { get; set; }

    /// <summary>同一裝置上有多個同角色感測器時，數字越小越優先。</summary>
    public int RolePriority { get; set; } = 10;

    /// <summary>自訂單位（例如 SmallData 用 MB）。</summary>
    public string? CustomUnit { get; init; }

    /// <summary>
    /// 這個感測器正被控制使用（受控風扇的轉速／溫度條件／曲線／功耗／負載來源、受管理功耗上限所守的溫度）。
    /// 由控制引擎在每個週期結束時更新，供 provider 判斷能否降低輪詢頻率（例如螢幕關閉時）。只在控制執行緒存取。
    /// </summary>
    public bool UsedByControl { get; set; }

    public double? Value { get; private set; }

    public double? Min { get; private set; }

    public double? Max { get; private set; }

    public DateTime LastUpdateUtc { get; private set; }

    /// <summary>
    /// 最後一筆有效讀值（<see cref="LastUpdateUtc"/> 那一刻的值）。漏讀一次時 <see cref="Value"/> 立刻變成 null，
    /// 控制則沿用這個值到新鮮時限為止，不會因為一次讀取失敗就放開風扇。
    /// </summary>
    public double? LastValid { get; private set; }

    public string Unit => CustomUnit ?? SensorUnits.Of(Kind);

    public void SetValue(double? value, DateTime nowUtc)
    {
        if (value is double v && (double.IsNaN(v) || double.IsInfinity(v)))
        {
            value = null;
        }

        Value = value;
        if (value is double x)
        {
            LastUpdateUtc = nowUtc;
            LastValid = x;
            Min = Min is null ? x : Math.Min(Min.Value, x);
            Max = Max is null ? x : Math.Max(Max.Value, x);
        }
    }

    public void ResetMinMax()
    {
        Min = Value;
        Max = Value;
    }

    public bool IsFresh(DateTime nowUtc, TimeSpan maxAge) =>
        Value.HasValue && nowUtc - LastUpdateUtc <= maxAge;

    public override string ToString() =>
        $"{Device.Name} / {Name} = {Value?.ToString("0.##") ?? "-"} {Unit}";
}
