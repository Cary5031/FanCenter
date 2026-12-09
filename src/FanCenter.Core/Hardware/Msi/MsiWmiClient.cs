using System.Management;
using System.Runtime.InteropServices;
using FanCenter.Core.Model;

namespace FanCenter.Core.Hardware.Msi;

/// <summary>
/// MSI 筆電 BIOS 提供的 ACPI-WMI 介面（root\WMI:MSI_ACPI，WMI2）。
/// 每個方法接收 32 位元組：[0]=子功能（或 EC 位址），其餘為資料；
/// 回傳 32 位元組：[0]=狀態（1 成功），其餘為資料。
/// 韌體的 ACPI 方法不是執行緒安全的，所以所有呼叫都必須序列化。
/// 參考：Linux 核心 msi-wmi-platform 驅動與 msi-ec 專案。
/// </summary>
internal sealed class MsiWmiClient : IDisposable
{
    private readonly object _gate = new();
    private readonly ManagementObject _acpi;
    private readonly ManagementClass _packageClass;

    private MsiWmiClient(ManagementObject acpi, ManagementClass packageClass)
    {
        _acpi = acpi;
        _packageClass = packageClass;
    }

    public static MsiWmiClient? TryCreate(out string reason)
    {
        try
        {
            var scope = new ManagementScope(@"\\.\root\WMI");
            scope.Connect();
            using var searcher = new ManagementObjectSearcher(scope, new ObjectQuery("SELECT * FROM MSI_ACPI"));
            ManagementObject? active = null;
            foreach (var item in searcher.Get())
            {
                var mo = (ManagementObject)item;
                if (active is null && mo["Active"] is bool isActive && isActive)
                {
                    active = mo;
                }
                else
                {
                    mo.Dispose();
                }
            }

            if (active is null)
            {
                reason = "此系統沒有啟用中的 MSI_ACPI WMI 介面";
                return null;
            }

            var package = new ManagementClass(scope, new ManagementPath("Package_32"), null);
            reason = string.Empty;
            return new MsiWmiClient(active, package);
        }
        catch (ManagementException ex)
        {
            reason = $"MSI WMI 介面不可用（{ex.ErrorCode}）";
        }
        catch (UnauthorizedAccessException)
        {
            reason = "存取 MSI WMI 介面需要系統管理員權限";
        }
        catch (COMException ex)
        {
            reason = $"MSI WMI 介面不可用（0x{ex.HResult:X8}）";
        }

        return null;
    }

    public byte[] Invoke(string method, byte[] input)
    {
        if (input.Length != 32)
        {
            throw new ArgumentException("MSI WMI 輸入必須為 32 位元組", nameof(input));
        }

        lock (_gate)
        {
            using var package = _packageClass.CreateInstance();
            package["Bytes"] = input;
            using var inParams = _acpi.GetMethodParameters(method);
            inParams["Data"] = package;
            using var outParams = _acpi.InvokeMethod(method, inParams, null);
            return Extract(outParams, method);
        }
    }

    public byte[] InvokeOutOnly(string method)
    {
        lock (_gate)
        {
            using var outParams = _acpi.InvokeMethod(method, null, null);
            return Extract(outParams, method);
        }
    }

    public byte[] Call(string method, byte subFeature, params byte[] payload)
    {
        var buffer = new byte[32];
        buffer[0] = subFeature;
        payload.AsSpan(0, Math.Min(payload.Length, 31)).CopyTo(buffer.AsSpan(1));
        return Invoke(method, buffer);
    }

    /// <summary>讀取 EC 記憶體一個位元組（Get_Data，位址放在 [0]）。</summary>
    public byte ReadEc(byte address) => Call("Get_Data", address)[1];

    /// <summary>寫入 EC 記憶體一個位元組（Set_Data）。</summary>
    public void WriteEc(byte address, byte value) => Call("Set_Data", address, value);

    private static byte[] Extract(ManagementBaseObject? outParams, string method)
    {
        if (outParams?["Data"] is not ManagementBaseObject data || data["Bytes"] is not byte[] bytes || bytes.Length < 32)
        {
            throw new HardwareException($"MSI WMI {method} 回傳格式錯誤");
        }

        if (bytes[0] == 0)
        {
            throw new HardwareException($"MSI WMI {method} 回報失敗");
        }

        return bytes;
    }

    public void Dispose()
    {
        _acpi.Dispose();
        _packageClass.Dispose();
    }
}

/// <summary>EC 位址配置。目前只在已驗證的韌體家族上開放寫入。</summary>
internal sealed class MsiEcProfile
{
    private static readonly string[] ValidatedFirmwarePrefixes =
    {
        "15A1EMS1", // Prestige 16 AI Evo B1MG（msi-ec CONF_G2_3）
        "15A2EMS1", // Prestige 16 AI Studio B1VxG（本機實測）
        "15A3EMS1", // Prestige 16 AI+ Evo
    };

    public required string Name { get; init; }

    public bool ControlValidated { get; init; }

    public byte CpuTempAddress { get; init; } = 0x68;

    public byte GpuTempAddress { get; init; } = 0x80;

    public byte CpuFanDutyAddress { get; init; } = 0x71;

    public byte GpuFanDutyAddress { get; init; } = 0x89;

    public byte ShiftModeAddress { get; init; } = 0xD2;

    public int FanTableLength { get; init; } = 7;

    public IReadOnlyList<MsiShiftMode> ShiftModes { get; init; } = new[]
    {
        new MsiShiftMode("turbo", "極致效能", "EC 提高 CPU／GPU 功耗上限（MSI Center「極致效能」）", 0xC4),
        new MsiShiftMode("comfort", "平衡", "預設的平衡功耗（MSI Center「平衡」）", 0xC1),
        new MsiShiftMode("eco", "節能安靜", "降低功耗上限，較安靜、省電（MSI Center「靜音／省電」）", 0xC2),
    };

    public static MsiEcProfile ForFirmware(string firmware)
    {
        var validated = ValidatedFirmwarePrefixes.Any(p => firmware.StartsWith(p, StringComparison.OrdinalIgnoreCase));
        return new MsiEcProfile
        {
            Name = validated ? "MSI WMI2 / EC G2（已驗證）" : "MSI WMI2（未驗證韌體，僅監控）",
            ControlValidated = validated,
        };
    }
}

internal sealed record MsiShiftMode(string Key, string Name, string Description, byte Value);
