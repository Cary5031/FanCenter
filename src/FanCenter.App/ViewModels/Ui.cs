using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows.Media;
using FanCenter.App.Controls;
using FanCenter.Core.Config;
using FanCenter.Core.Engine;
using FanCenter.Core.Model;

namespace FanCenter.App.ViewModels;

/// <summary>頁面 ViewModel 的共同介面。</summary>
public interface IPage
{
    /// <summary>硬體結構改變（含第一次）：重建項目並載入設定。</summary>
    void Rebuild(HardwareLayout layout, AppConfig config);

    /// <summary>引擎採用新設定；<paramref name="reload"/> 代表要重新載入編輯欄位。</summary>
    void ApplyConfig(AppConfig config, bool reload);

    /// <summary>新的狀態快照（UI 執行緒，約每 250 ms）。</summary>
    void Update(EngineSnapshot snapshot);
}

/// <summary>介面用的格式化與配色。</summary>
public static class Ui
{
    public static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static readonly Color HotSpotColor = Color.FromRgb(0xFF, 0x8A, 0x4C);
    public static readonly Color MemoryColor = Color.FromRgb(0x9B, 0x7C, 0xFF);
    public static readonly Color CoreColor = Color.FromRgb(0x00, 0xE5, 0xFF);
    public static readonly Color CpuColor = Color.FromRgb(0x00, 0xFF, 0xC6);
    public static readonly Color SystemColor = Color.FromRgb(0x5A, 0xB4, 0xFF);
    public static readonly Color ModuleColor = Color.FromRgb(0xF4, 0x72, 0xD0);
    public static readonly Color StorageColor = Color.FromRgb(0xA3, 0xE6, 0x35);
    public static readonly Color DutyColor = Color.FromRgb(0xC9, 0xDD, 0xEE);
    public static readonly Color DemandColor = Color.FromRgb(0x00, 0xFF, 0xC6);
    public static readonly Color PowerColor = Color.FromRgb(0xFF, 0xB5, 0x47);
    public static readonly Color LimitColor = Color.FromRgb(0xFF, 0x4D, 0x6D);

    public static string Num(double? value, string format = "0") =>
        value is double v && double.IsFinite(v) ? v.ToString(format, Inv) : "--";

    /// <summary>容量換算成 GB（感測器的單位可能是 MB 或 GB）。</summary>
    public static double? Gigabytes(double? value, string? unit) =>
        value is double v && double.IsFinite(v) ? (string.Equals(unit, "MB", StringComparison.OrdinalIgnoreCase) ? v / 1024 : v) : null;

    public static string ProfileName(AcousticProfile profile) => profile switch
    {
        AcousticProfile.Quiet => "靜音",
        AcousticProfile.Performance => "效能",
        _ => "平衡",
    };

    public static string ModeName(FanControlMode mode) => mode switch
    {
        FanControlMode.Manual => "手動",
        FanControlMode.Curve => "曲線",
        FanControlMode.Smart => "智慧",
        _ => "自動",
    };

    public static Tone ModeTone(FanControlMode mode, bool controlled, bool emergency) =>
        emergency ? Tone.Red
        : !controlled && mode != FanControlMode.Auto ? Tone.Mute
        : mode switch
        {
            FanControlMode.Smart => Tone.Teal,
            FanControlMode.Manual => Tone.Amber,
            FanControlMode.Curve => Tone.Violet,
            _ => Tone.Mute,
        };

    public static string PowerModeName(PowerLimitMode mode) => mode switch
    {
        PowerLimitMode.Manual => "固定上限",
        PowerLimitMode.Smart => "智慧調節",
        _ => "不管理",
    };

    public static Color RoleColor(SensorRole role) => role switch
    {
        SensorRole.GpuHotSpotTemperature => HotSpotColor,
        SensorRole.GpuMemoryTemperature => MemoryColor,
        SensorRole.GpuCoreTemperature => CoreColor,
        SensorRole.CpuTemperature => CpuColor,
        SensorRole.SystemTemperature => SystemColor,
        SensorRole.MemoryModuleTemperature => ModuleColor,
        SensorRole.StorageTemperature => StorageColor,
        _ => Color.FromRgb(0x7F, 0xD8, 0xFF),
    };

    public static string RoleShort(SensorRole role) => role switch
    {
        SensorRole.GpuHotSpotTemperature => "熱點",
        SensorRole.GpuMemoryTemperature => "記憶體接面",
        SensorRole.GpuCoreTemperature => "核心",
        SensorRole.CpuTemperature => "CPU",
        SensorRole.MemoryModuleTemperature => "記憶體",
        SensorRole.StorageTemperature => "SSD",
        _ => SensorRoleNames.Of(role),
    };

    /// <summary>精簡裝置名稱（去掉廠牌前綴）。</summary>
    /// <summary>PnP 電源狀態（0＝D0 … 3＝D3）的顯示文字。</summary>
    public static string PowerStateText(double state) => (int)Math.Round(state) switch
    {
        0 => "運作 (D0)",
        3 => "休眠 (D3)",
        var d => $"D{d}",
    };

    public static string ShortDevice(string name)
    {
        var s = name
            .Replace("NVIDIA GeForce ", string.Empty, StringComparison.OrdinalIgnoreCase)
            .Replace("AMD Radeon ", string.Empty, StringComparison.OrdinalIgnoreCase)
            .Replace("模擬 GPU · ", string.Empty, StringComparison.Ordinal)
            .Replace("模擬 CPU · ", string.Empty, StringComparison.Ordinal)
            .Replace("(R)", string.Empty, StringComparison.OrdinalIgnoreCase)
            .Replace("(TM)", string.Empty, StringComparison.OrdinalIgnoreCase);

        // 處理器只留型號（Core Ultra 9 185H、Ryzen 9 7945HX），卡片標題才放得下狀態標籤
        foreach (var vendor in new[] { "Intel ", "AMD " })
        {
            if (s.StartsWith(vendor, StringComparison.OrdinalIgnoreCase) && s.Length > vendor.Length + 4)
            {
                s = s[vendor.Length..];
            }
        }

        // APU 名稱後面的內顯（Ryzen AI 9 HX 370 w/ Radeon 890M、Ryzen 7 5800H with Radeon Graphics）：內顯有自己的卡片
        foreach (var marker in new[] { " w/ Radeon", " with Radeon" })
        {
            var at = s.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (at > 4)
            {
                s = s[..at];
            }
        }

        return s.Trim();
    }

    /// <summary>
    /// 裝置的顯示順序（總覽、感測器頁一致）：GPU → CPU → 筆電 → 主機板 → 散熱器 → 記憶體 → 儲存 → UPS → 電池 → 網路；
    /// 同類中 FanCenter 能實際控制的（風扇、功耗上限）在前，其次是有記憶體溫度的卡（記憶體類則是有溫度感測器的模組），其餘維持偵測順序。
    /// </summary>
    public static IEnumerable<DeviceInfo> DisplayOrder(IEnumerable<DeviceInfo> devices) => devices
        .OrderBy(d => d.Kind switch
        {
            DeviceKind.Gpu => 0,
            DeviceKind.Cpu => 1,
            DeviceKind.Laptop => 2,
            DeviceKind.Motherboard => 3,
            DeviceKind.Cooler => 4,
            DeviceKind.Memory => 5,
            DeviceKind.Storage => 6,
            DeviceKind.Ups => 7,
            DeviceKind.Battery => 8,
            DeviceKind.Network => 9,
            _ => 10,
        })
        .ThenByDescending(d => d.Fans.Any(f => f.CanControl))
        .ThenByDescending(d => d.PowerLimits.Any(p => p.CanControl))
        .ThenByDescending(d => d.Role(SensorRole.GpuMemoryTemperature) is not null || d.Role(SensorRole.MemoryModuleTemperature) is not null);

    public static string KindCode(DeviceKind kind) => kind switch
    {
        DeviceKind.Cpu => "CPU",
        DeviceKind.Gpu => "GPU",
        DeviceKind.Motherboard => "MB",
        DeviceKind.Laptop => "EC",
        DeviceKind.Memory => "RAM",
        DeviceKind.Storage => "SSD",
        DeviceKind.Cooler => "AIO",
        DeviceKind.Psu => "PSU",
        DeviceKind.Battery => "BAT",
        DeviceKind.Ups => "UPS",
        DeviceKind.Network => "NET",
        _ => "DEV",
    };

    public static string KindName(DeviceKind kind) => kind switch
    {
        DeviceKind.Cpu => "處理器",
        DeviceKind.Gpu => "顯示卡",
        DeviceKind.Motherboard => "主機板",
        DeviceKind.Laptop => "筆電 EC",
        DeviceKind.Memory => "記憶體",
        DeviceKind.Storage => "儲存裝置",
        DeviceKind.Cooler => "散熱器",
        DeviceKind.Psu => "電源供應器",
        DeviceKind.Battery => "電池",
        DeviceKind.Ups => "不斷電系統",
        DeviceKind.Network => "網路",
        _ => "其他",
    };

    public static Tone SeverityTone(AlertSeverity severity) => severity switch
    {
        AlertSeverity.Critical => Tone.Red,
        AlertSeverity.Warning => Tone.Amber,
        _ => Tone.Cyan,
    };

    /// <summary>
    /// 依鍵值同步集合：保留既有項目（避免畫面閃爍與失去選取），新增缺少的、移除多餘的，並維持順序。
    /// </summary>
    public static void Sync<TItem, TSource>(ObservableCollection<TItem> target, IReadOnlyList<TSource> source, Func<TItem, string> itemKey, Func<TSource, string> sourceKey, Func<TSource, TItem> create, Action<TItem, TSource>? update = null)
    {
        var wanted = source.Select(sourceKey).ToList();
        for (var i = target.Count - 1; i >= 0; i--)
        {
            if (!wanted.Contains(itemKey(target[i])))
            {
                target.RemoveAt(i);
            }
        }

        for (var i = 0; i < source.Count; i++)
        {
            var key = wanted[i];
            var existing = -1;
            for (var j = i; j < target.Count; j++)
            {
                if (itemKey(target[j]) == key)
                {
                    existing = j;
                    break;
                }
            }

            TItem item;
            if (existing < 0)
            {
                item = create(source[i]);
                target.Insert(i, item);
            }
            else
            {
                if (existing != i)
                {
                    target.Move(existing, i);
                }

                item = target[i];
            }

            update?.Invoke(item, source[i]);
        }
    }
}

/// <summary>下拉選單用的感測器選項。</summary>
public sealed record SensorOption(string Id, string Name)
{
    public override string ToString() => Name;
}
