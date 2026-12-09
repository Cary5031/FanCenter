using System.Management;
using System.Runtime.InteropServices;
using FanCenter.Core.Diagnostics;

namespace FanCenter.Core.Hardware.Windows;

/// <summary>
/// 列出實體網路卡（Win32_NetworkAdapter 的 PhysicalAdapter）。
/// LibreHardwareMonitor 會列出所有網路介面，包括 QoS／WFP 篩選器、Wi-Fi Direct、核心偵錯等虛擬介面，
/// 用這份清單只保留真正的網路卡。
/// </summary>
public static class PhysicalNetworkAdapters
{
    /// <summary>介面 GUID → 介面卡型號；WMI 查詢失敗時傳回 null。</summary>
    public static IReadOnlyDictionary<Guid, string>? Query(ILogSink log)
    {
        try
        {
            using var searcher = new ManagementObjectSearcher("SELECT GUID, Name, PNPDeviceID FROM Win32_NetworkAdapter WHERE PhysicalAdapter = TRUE");
            var result = new Dictionary<Guid, string>();
            foreach (var mo in searcher.Get().Cast<ManagementObject>())
            {
                using (mo)
                {
                    if (!IsVirtual(mo["PNPDeviceID"] as string) && Guid.TryParse(mo["GUID"] as string, out var guid))
                    {
                        result[guid] = (mo["Name"] as string)?.Trim() ?? string.Empty;
                    }
                }
            }

            return result;
        }
        catch (Exception ex) when (ex is ManagementException or COMException or UnauthorizedAccessException or InvalidOperationException)
        {
            log.Debug($"查詢實體網路卡失敗，不顯示網路感測器：{ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// 標示為實體、但其實不是網路卡的介面：藍牙個人區域網路（BTH）、軟體列舉的虛擬裝置（ROOT、SWD）。
    /// </summary>
    internal static bool IsVirtual(string? pnpDeviceId) =>
        string.IsNullOrEmpty(pnpDeviceId)
        || pnpDeviceId.StartsWith("BTH", StringComparison.OrdinalIgnoreCase)
        || pnpDeviceId.StartsWith(@"ROOT\", StringComparison.OrdinalIgnoreCase)
        || pnpDeviceId.StartsWith(@"SWD\", StringComparison.OrdinalIgnoreCase);
}
