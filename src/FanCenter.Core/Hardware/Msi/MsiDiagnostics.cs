using System.Text;

namespace FanCenter.Core.Hardware.Msi;

/// <summary>MSI EC 診斷傾印（唯讀）：WMI 版本、韌體、風扇表、模式旗標與 EC 位址值。</summary>
public static class MsiDiagnostics
{
    public static void Dump(TextWriter writer, bool fullEcDump)
    {
        using var wmi = MsiWmiClient.TryCreate(out var reason);
        if (wmi is null)
        {
            writer.WriteLine($"MSI WMI 介面不可用：{reason}");
            return;
        }

        var version = wmi.InvokeOutOnly("Get_WMI");
        var ec = wmi.InvokeOutOnly("Get_EC");
        var firmware = Encoding.ASCII.GetString(ec, 2, 28).TrimEnd('\0', ' ');
        var profile = MsiEcProfile.ForFirmware(firmware.Length >= 12 ? firmware[..12] : firmware);
        writer.WriteLine($"WMI 介面版本 : {version[1]}.{version[2]}");
        writer.WriteLine($"EC 韌體      : {firmware}");
        writer.WriteLine($"對應設定檔   : {profile.Name}（控制{(profile.ControlValidated ? "已驗證" : "未驗證")}）");
        writer.WriteLine();

        var fans = wmi.Call("Get_Fan", 0);
        writer.WriteLine($"Get_Fan(0)   : {Hex(fans)}");
        writer.WriteLine($"  CPU 風扇   : {MsiEcProvider.DecodeRpm(fans, 0)?.ToString("0") ?? "-"} RPM");
        writer.WriteLine($"  GPU 風扇   : {MsiEcProvider.DecodeRpm(fans, 1)?.ToString("0") ?? "-"} RPM");
        for (byte sub = 1; sub <= 2; sub++)
        {
            var table = wmi.Call("Get_Fan", sub);
            writer.WriteLine($"Get_Fan({sub})   : {Hex(table)}");
            writer.WriteLine($"  {(sub == 1 ? "CPU" : "GPU")} 曲線表  : 即時 {table[1]}%，7 段 [{string.Join(", ", table.Skip(2).Take(profile.FanTableLength))}]");
        }

        var ap = wmi.Call("Get_AP", 1);
        writer.WriteLine($"Get_AP(1)    : {Hex(ap)}");
        writer.WriteLine($"  風扇模式旗標 0x{ap[1]:X2}（bit7 Advanced={(ap[1] & 0x80) != 0}）");
        writer.WriteLine();

        writer.WriteLine($"EC 0x{profile.CpuTempAddress:X2} CPU 溫度     : {wmi.ReadEc(profile.CpuTempAddress)} °C");
        writer.WriteLine($"EC 0x{profile.GpuTempAddress:X2} 獨顯溫度     : {wmi.ReadEc(profile.GpuTempAddress)} °C");
        writer.WriteLine($"EC 0x{profile.CpuFanDutyAddress:X2} CPU 風扇 %   : {wmi.ReadEc(profile.CpuFanDutyAddress)}");
        writer.WriteLine($"EC 0x{profile.GpuFanDutyAddress:X2} GPU 風扇 %   : {wmi.ReadEc(profile.GpuFanDutyAddress)}");
        var shift = wmi.ReadEc(profile.ShiftModeAddress);
        var mode = profile.ShiftModes.FirstOrDefault(m => m.Value == shift);
        writer.WriteLine($"EC 0x{profile.ShiftModeAddress:X2} Shift 模式   : 0x{shift:X2}（{mode?.Name ?? "未知"}）");

        if (!fullEcDump)
        {
            return;
        }

        writer.WriteLine();
        writer.WriteLine("EC RAM（唯讀傾印）：");
        writer.WriteLine("      " + string.Join(" ", Enumerable.Range(0, 16).Select(i => $"{i:X2}")));
        for (var row = 0; row < 16; row++)
        {
            var bytes = Enumerable.Range(0, 16).Select(col => wmi.ReadEc((byte)((row * 16) + col)));
            writer.WriteLine($"  {row * 16:X2}: " + string.Join(" ", bytes.Select(b => $"{b:X2}")));
        }
    }

    private static string Hex(byte[] data) => string.Join(" ", data.Take(16).Select(b => $"{b:X2}")) + " …";
}
