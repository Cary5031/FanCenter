using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace FanCenter.Core.Hardware.Ups;

/// <summary>UPS 的一次讀數；裝置沒有提供的項目是 null。</summary>
internal sealed record UpsReading
{
    public double? InputVoltage { get; init; }

    public double? OutputVoltage { get; init; }

    public double? BatteryVoltage { get; init; }

    /// <summary>負載（額定容量的百分比）。</summary>
    public double? LoadPercent { get; init; }

    public double? ActivePower { get; init; }

    public double? RatedPower { get; init; }

    public double? ChargePercent { get; init; }

    public double? RuntimeSeconds { get; init; }

    /// <summary>有市電；false＝正在用電池供電。</summary>
    public bool? AcPresent { get; init; }

    /// <summary>市電低於這個電壓，UPS 就改用電池（使用者在 UPS 上的設定）。</summary>
    public double? LowTransfer { get; init; }

    /// <summary>市電高於這個電壓，UPS 就改用電池。</summary>
    public double? HighTransfer { get; init; }

    public bool? Overload { get; init; }

    /// <summary>正在把偏高的市電降壓輸出（AVR）。</summary>
    public bool? Buck { get; init; }

    /// <summary>正在把偏低的市電升壓輸出（AVR）。</summary>
    public bool? Boost { get; init; }

    public bool IsEmpty => InputVoltage is null && OutputVoltage is null && LoadPercent is null && ActivePower is null;
}

/// <summary>一台 UPS（測試可以換成假的）。讀取失敗時丟出 <see cref="IOException"/> 或 <see cref="Win32Exception"/>。</summary>
internal interface IUpsDevice : IDisposable
{
    string Name { get; }

    UpsReading Read();
}

internal enum UpsField
{
    InputVoltage,
    OutputVoltage,
    BatteryVoltage,
    LoadPercent,
    ActivePower,
    RatedPower,
    ChargePercent,
    RuntimeSeconds,
    LowTransfer,
    HighTransfer,
}

/// <summary>UPS 的開關狀態。</summary>
internal enum UpsFlag
{
    AcPresent,
    Overload,
    Buck,
    Boost,
}

/// <summary>
/// USB HID 電源裝置（HID Power Device Class 1.0，用途頁 0x84／0x85）的 UPS。
/// 只送出讀取用的 HidD_GetFeature，不寫入任何設定；開啟時也不要求讀寫權限，不影響 Windows 或廠商軟體使用同一台 UPS。
/// </summary>
internal sealed class HidUps : IUpsDevice
{
    internal const ushort PowerPage = 0x84;
    internal const ushort BatteryPage = 0x85;
    private const ushort UsageUps = 0x04;
    private const int HidpFeature = 2;
    private const int HidpSuccess = 0x00110000;
    private const int CapsSize = 72;

    private readonly SafeFileHandle _handle;
    private readonly int _reportLength;
    private readonly Dictionary<UpsField, ValueCap> _fields = new();
    private readonly Dictionary<UpsFlag, ButtonCap> _flags = new();
    private readonly byte[] _reportIds;
    private IntPtr _preparsed;

    private HidUps(SafeFileHandle handle, IntPtr preparsed, byte[] caps)
    {
        _handle = handle;
        _preparsed = preparsed;
        _reportLength = BitConverter.ToUInt16(caps, 8);
        Name = ProductName(handle);

        foreach (var cap in ValueCaps(BitConverter.ToUInt16(caps, 60)))
        {
            if (Classify(cap.LinkPage, cap.LinkUsage, cap.Page, cap.Usage) is { } field)
            {
                _fields.TryAdd(field, cap);
            }
        }

        FindFlags(BitConverter.ToUInt16(caps, 58));
        _reportIds = _fields.Values.Select(f => f.ReportId)
            .Concat(_flags.Values.Select(f => f.ReportId))
            .Distinct()
            .ToArray();
    }

    public string Name { get; }

    /// <summary>
    /// 開啟一個 HID 介面；不是 UPS（或開不了）時傳回 null。
    /// </summary>
    public static HidUps? TryOpen(string path)
    {
        var handle = CreateFile(path, 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
        var preparsed = IntPtr.Zero;
        HidUps? ups = null;
        try
        {
            if (handle.IsInvalid || !HidD_GetPreparsedData(handle, out preparsed))
            {
                return null;
            }

            var caps = new byte[64];
            if (HidP_GetCaps(preparsed, caps) != HidpSuccess
                || BitConverter.ToUInt16(caps, 0) != UsageUps
                || BitConverter.ToUInt16(caps, 2) != PowerPage
                || BitConverter.ToUInt16(caps, 8) == 0)
            {
                return null;
            }

            ups = new HidUps(handle, preparsed, caps);
            return ups;
        }
        finally
        {
            if (ups is null)
            {
                if (preparsed != IntPtr.Zero)
                {
                    HidD_FreePreparsedData(preparsed);
                }

                handle.Dispose();
            }
        }
    }

    /// <summary>目前接著的所有 HID 介面路徑。</summary>
    public static IReadOnlyList<string> InterfacePaths()
    {
        HidD_GetHidGuid(out var guid);
        if (CM_Get_Device_Interface_List_Size(out var length, ref guid, null, 0) != 0 || length <= 1)
        {
            return Array.Empty<string>();
        }

        var buffer = new char[length];
        return CM_Get_Device_Interface_List(ref guid, null, buffer, length, 0) != 0
            ? Array.Empty<string>()
            : new string(buffer).Split('\0', StringSplitOptions.RemoveEmptyEntries);
    }

    public UpsReading Read()
    {
        var reports = new Dictionary<byte, byte[]>();
        var error = 0;
        foreach (var id in _reportIds)
        {
            var report = new byte[_reportLength];
            report[0] = id;
            if (HidD_GetFeature(_handle, report, report.Length))
            {
                reports[id] = report;
            }
            else
            {
                error = Marshal.GetLastWin32Error();
            }
        }

        if (reports.Count == 0)
        {
            throw new Win32Exception(error);
        }

        double? Value(UpsField field, double max)
        {
            if (!_fields.TryGetValue(field, out var cap) || !reports.TryGetValue(cap.ReportId, out var report)
                || HidP_GetUsageValue(HidpFeature, cap.Page, cap.LinkCollection, cap.Usage, out var raw, _preparsed, report, (uint)report.Length) != HidpSuccess)
            {
                return null;
            }

            var value = raw * Scale(cap.Unit, cap.UnitExponent);
            return value >= 0 && value <= max ? value : null;
        }

        return new UpsReading
        {
            InputVoltage = Value(UpsField.InputVoltage, 1000),
            OutputVoltage = Value(UpsField.OutputVoltage, 1000),
            BatteryVoltage = Value(UpsField.BatteryVoltage, 1000),
            LoadPercent = Value(UpsField.LoadPercent, 250),
            ActivePower = Value(UpsField.ActivePower, 100_000),
            RatedPower = Value(UpsField.RatedPower, 100_000),
            ChargePercent = Value(UpsField.ChargePercent, 100),
            RuntimeSeconds = Value(UpsField.RuntimeSeconds, 7 * 86400),
            LowTransfer = Value(UpsField.LowTransfer, 1000),
            HighTransfer = Value(UpsField.HighTransfer, 1000),
            AcPresent = ReadFlag(UpsFlag.AcPresent, reports),
            Overload = ReadFlag(UpsFlag.Overload, reports),
            Buck = ReadFlag(UpsFlag.Buck, reports),
            Boost = ReadFlag(UpsFlag.Boost, reports),
        };
    }

    /// <summary>
    /// 依「所在的集合＋用途」判斷是哪個數值；用不到的傳回 null。
    /// 同樣是「電壓」，在 Input 是市電、Output 是輸出、Battery／PowerSummary 是電池。
    /// </summary>
    internal static UpsField? Classify(ushort linkPage, ushort linkUsage, ushort page, ushort usage) => (page, usage) switch
    {
        (PowerPage, 0x30) when linkPage == PowerPage => linkUsage switch
        {
            0x1A => UpsField.InputVoltage,
            0x1C => UpsField.OutputVoltage,
            0x12 or 0x24 => UpsField.BatteryVoltage,
            _ => null,
        },
        (PowerPage, 0x35) => UpsField.LoadPercent,
        (PowerPage, 0x34) => UpsField.ActivePower,
        (PowerPage, 0x44) => UpsField.RatedPower,
        (PowerPage, 0x53) => UpsField.LowTransfer,
        (PowerPage, 0x54) => UpsField.HighTransfer,
        (BatteryPage, 0x66) => UpsField.ChargePercent,
        (BatteryPage, 0x68) => UpsField.RuntimeSeconds,
        _ => null,
    };

    /// <summary>
    /// 原始值換算成 V、W、秒的倍率。HID 的電壓與功率以 CGS 為底，1 V、1 W 都是 10^7；
    /// 指數是 4 位元有號數（8–15 代表 −8 到 −1），有些裝置會寫成一般的負數。
    /// </summary>
    internal static double Scale(uint unit, int exponent)
    {
        var exp = exponent is >= 8 and <= 15 ? exponent - 16 : exponent;
        return Math.Pow(10, unit is 0x00F0D121 or 0x0000D121 ? exp - 7 : exp);
    }

    private bool? ReadFlag(UpsFlag flag, Dictionary<byte, byte[]> reports)
    {
        if (!_flags.TryGetValue(flag, out var cap) || !reports.TryGetValue(cap.ReportId, out var report))
        {
            return null;
        }

        var usages = new ushort[64];
        var count = (uint)usages.Length;
        return HidP_GetUsages(HidpFeature, cap.Page, cap.LinkCollection, usages, ref count, _preparsed, report, (uint)report.Length) == HidpSuccess
            ? Array.IndexOf(usages, cap.Usage, 0, (int)count) >= 0
            : null;
    }

    private IEnumerable<ValueCap> ValueCaps(ushort count)
    {
        var raw = new byte[count * CapsSize];
        if (count == 0 || HidP_GetValueCaps(HidpFeature, raw, ref count, _preparsed) != HidpSuccess)
        {
            yield break;
        }

        for (var o = 0; o < count * CapsSize; o += CapsSize)
        {
            yield return new ValueCap(
                raw[o + 2],
                BitConverter.ToUInt16(raw, o),
                BitConverter.ToUInt16(raw, o + 56),
                BitConverter.ToUInt16(raw, o + 6),
                BitConverter.ToUInt16(raw, o + 10),
                BitConverter.ToUInt16(raw, o + 8),
                BitConverter.ToUInt32(raw, o + 36),
                BitConverter.ToInt32(raw, o + 32));
        }
    }

    private static readonly (UpsFlag Flag, ushort Page, ushort Usage)[] FlagUsages =
    {
        (UpsFlag.AcPresent, BatteryPage, 0xD0),
        (UpsFlag.Overload, PowerPage, 0x65),
        (UpsFlag.Boost, PowerPage, 0x6B),
        (UpsFlag.Buck, PowerPage, 0x6E),
    };

    private void FindFlags(ushort count)
    {
        var raw = new byte[count * CapsSize];
        if (count == 0 || HidP_GetButtonCaps(HidpFeature, raw, ref count, _preparsed) != HidpSuccess)
        {
            return;
        }

        for (var o = 0; o < count * CapsSize; o += CapsSize)
        {
            var page = BitConverter.ToUInt16(raw, o);
            var first = BitConverter.ToUInt16(raw, o + 56);
            var last = raw[o + 12] != 0 ? BitConverter.ToUInt16(raw, o + 58) : first;
            foreach (var f in FlagUsages)
            {
                if (page == f.Page && f.Usage >= first && f.Usage <= last)
                {
                    _flags.TryAdd(f.Flag, new ButtonCap(raw[o + 2], page, f.Usage, BitConverter.ToUInt16(raw, o + 6)));
                }
            }
        }
    }

    private static string ProductName(SafeFileHandle handle)
    {
        var buffer = new char[126];
        var name = HidD_GetProductString(handle, buffer, buffer.Length * sizeof(char)) ? new string(buffer).Split('\0')[0].Trim() : string.Empty;
        return name.Length > 0 ? name : "UPS";
    }

    public void Dispose()
    {
        var preparsed = Interlocked.Exchange(ref _preparsed, IntPtr.Zero);
        if (preparsed != IntPtr.Zero)
        {
            HidD_FreePreparsedData(preparsed);
        }

        _handle.Dispose();
    }

    private readonly record struct ValueCap(byte ReportId, ushort Page, ushort Usage, ushort LinkCollection, ushort LinkPage, ushort LinkUsage, uint Unit, int UnitExponent);

    private readonly record struct ButtonCap(byte ReportId, ushort Page, ushort Usage, ushort LinkCollection);

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("hid.dll")]
    private static extern void HidD_GetHidGuid(out Guid guid);

    [DllImport("hid.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool HidD_GetPreparsedData(SafeFileHandle handle, out IntPtr preparsed);

    [DllImport("hid.dll")]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool HidD_FreePreparsedData(IntPtr preparsed);

    [DllImport("hid.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool HidD_GetFeature(SafeFileHandle handle, byte[] report, int length);

    [DllImport("hid.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool HidD_GetProductString(SafeFileHandle handle, [Out] char[] buffer, int bytes);

    [DllImport("hid.dll")]
    private static extern int HidP_GetCaps(IntPtr preparsed, byte[] caps);

    [DllImport("hid.dll")]
    private static extern int HidP_GetValueCaps(int type, byte[] caps, ref ushort count, IntPtr preparsed);

    [DllImport("hid.dll")]
    private static extern int HidP_GetButtonCaps(int type, byte[] caps, ref ushort count, IntPtr preparsed);

    [DllImport("hid.dll")]
    private static extern int HidP_GetUsageValue(int type, ushort page, ushort link, ushort usage, out uint value, IntPtr preparsed, byte[] report, uint length);

    [DllImport("hid.dll")]
    private static extern int HidP_GetUsages(int type, ushort page, ushort link, [Out] ushort[] usages, ref uint count, IntPtr preparsed, byte[] report, uint length);

    [DllImport("cfgmgr32.dll", EntryPoint = "CM_Get_Device_Interface_List_SizeW", CharSet = CharSet.Unicode)]
    private static extern int CM_Get_Device_Interface_List_Size(out uint length, ref Guid guid, string? deviceId, uint flags);

    [DllImport("cfgmgr32.dll", EntryPoint = "CM_Get_Device_Interface_ListW", CharSet = CharSet.Unicode)]
    private static extern int CM_Get_Device_Interface_List(ref Guid guid, string? deviceId, [Out] char[] buffer, uint length, uint flags);
}
