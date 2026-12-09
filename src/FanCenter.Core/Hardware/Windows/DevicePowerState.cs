using System.Runtime.InteropServices;

namespace FanCenter.Core.Hardware.Windows;

/// <summary>
/// 讀取顯示卡 PnP 裝置目前的電源狀態（D0 運作／D3 休眠）。
/// 資料來自 PnP 管理員的快取（等同裝置管理員「電源資料」），讀取不會喚醒裝置，
/// 用來判斷筆電獨顯是否處於執行期休眠（RTD3），避免監控程式反覆把它叫醒。
/// </summary>
public static class DevicePowerState
{
    private const int CrSuccess = 0;
    private const uint CmGetIdListFilterPresent = 0x00000100;
    private const uint CmGetIdListFilterClass = 0x00000200;
    private const string DisplayClassGuid = "{4d36e968-e325-11ce-bfc1-08002be10318}";

    // devpkey.h：{a45c254e-df1c-4efd-8020-67d146a850e0}
    private static readonly Guid DevicePropertySet = new("a45c254e-df1c-4efd-8020-67d146a850e0");
    private const uint PidBusNumber = 23;
    private const uint PidAddress = 30;
    private const uint PidPowerData = 32;

    /// <summary>依 PCI 位址（NVML 的 bus id，例如 00000000:01:00.0）找出顯示卡的 PnP 節點；找不到傳回 null。</summary>
    public static uint? FindDisplayAdapter(string pciBusId)
    {
        if (!TryParseBusId(pciBusId, out var bus, out var device, out var function))
        {
            return null;
        }

        try
        {
            if (CM_Get_Device_ID_List_SizeW(out var length, DisplayClassGuid, CmGetIdListFilterClass | CmGetIdListFilterPresent) != CrSuccess || length == 0)
            {
                return null;
            }

            var buffer = new char[length];
            if (CM_Get_Device_ID_ListW(DisplayClassGuid, buffer, length, CmGetIdListFilterClass | CmGetIdListFilterPresent) != CrSuccess)
            {
                return null;
            }

            foreach (var id in new string(buffer).Split('\0', StringSplitOptions.RemoveEmptyEntries))
            {
                if (CM_Locate_DevNodeW(out var node, id, 0) != CrSuccess)
                {
                    continue;
                }

                // PCI 的 Address 屬性 = (裝置號 << 16) | 功能號
                if (ReadUInt32(node, PidBusNumber) == bus && ReadUInt32(node, PidAddress) is uint address
                    && address >> 16 == device && (address & 0xFFFF) == function)
                {
                    return node;
                }
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            // 非 Windows 或 API 不可用：無法判斷，視為永遠醒著
        }

        return null;
    }

    /// <summary>目前的 D 狀態：0＝D0（運作）… 3＝D3（休眠）；讀不到傳回 null。</summary>
    public static int? Read(uint node)
    {
        var buffer = new byte[64];
        var size = (uint)buffer.Length;
        var key = new DevPropKey { Fmtid = DevicePropertySet, Pid = PidPowerData };
        if (CM_Get_DevNode_PropertyW(node, ref key, out _, buffer, ref size, 0) != CrSuccess || size < 8)
        {
            return null;
        }

        // CM_POWER_DATA.PD_MostRecentPowerState：PowerDeviceD0 = 1 … PowerDeviceD3 = 4（0＝未指定）
        var state = BitConverter.ToUInt32(buffer, 4);
        return state is >= 1 and <= 4 ? (int)state - 1 : null;
    }

    /// <summary>解析 NVML bus id：「domain:bus:device.function」（十六進位）。</summary>
    public static bool TryParseBusId(string busId, out uint bus, out uint device, out uint function)
    {
        bus = device = function = 0;
        var parts = busId.Trim().Split(':');
        if (parts.Length < 3)
        {
            return false;
        }

        var tail = parts[^1].Split('.');
        return tail.Length == 2
               && uint.TryParse(parts[^2], System.Globalization.NumberStyles.HexNumber, null, out bus)
               && uint.TryParse(tail[0], System.Globalization.NumberStyles.HexNumber, null, out device)
               && uint.TryParse(tail[1], System.Globalization.NumberStyles.HexNumber, null, out function);
    }

    private static uint? ReadUInt32(uint node, uint pid)
    {
        var buffer = new byte[4];
        var size = (uint)buffer.Length;
        var key = new DevPropKey { Fmtid = DevicePropertySet, Pid = pid };
        return CM_Get_DevNode_PropertyW(node, ref key, out _, buffer, ref size, 0) == CrSuccess && size == 4
            ? BitConverter.ToUInt32(buffer, 0)
            : null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DevPropKey
    {
        public Guid Fmtid;
        public uint Pid;
    }

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern int CM_Get_Device_ID_List_SizeW(out uint length, string? filter, uint flags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern int CM_Get_Device_ID_ListW(string? filter, [Out] char[] buffer, uint length, uint flags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern int CM_Locate_DevNodeW(out uint node, string deviceId, uint flags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern int CM_Get_DevNode_PropertyW(uint node, ref DevPropKey key, out uint propertyType, [Out] byte[] buffer, ref uint bufferSize, uint flags);
}
