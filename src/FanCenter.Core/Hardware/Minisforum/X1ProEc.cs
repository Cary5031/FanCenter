namespace FanCenter.Core.Hardware.Minisforum;

/// <summary>
/// EC 記憶體裡的一張風扇溫度表：每段 3 個位元組（轉速 %、升段溫度、降段溫度）。
/// EC 依它自己的某個溫度選段，再用那一段的轉速。FanCenter 只改轉速位元組，門檻溫度不動，
/// 門檻（主風扇再加上 0x2F 的 CPU 風扇設定檔）同時是「簽章」：和已知配置不同就拒絕寫入（BIOS 改版的防呆）。
/// </summary>
internal sealed class EcFanTable
{
    public required string Key { get; init; }

    public required string Name { get; init; }

    /// <summary>各段轉速（%）所在的位置。</summary>
    public required byte[] DutyRegisters { get; init; }

    /// <summary>BIOS 1.08 的預設轉速，交還控制時寫回。</summary>
    public required byte[] DefaultDuties { get; init; }

    public required byte[] SignatureRegisters { get; init; }

    public required byte[] Signature { get; init; }

    /// <summary>各段從幾 °C 起（只用來推估 EC 目前在哪一段，不會寫入）。</summary>
    public required double[] StageFrom { get; init; }

    /// <summary>EC 依哪個位置的溫度選段（推估用）。</summary>
    public required byte SelectorRegister { get; init; }

    /// <summary>選段溫度來源是否經過驗證（未驗證時推估值只供參考）。</summary>
    public required bool SelectorVerified { get; init; }

    public bool IsDefault(IReadOnlyList<byte> duties) => duties.SequenceEqual(DefaultDuties);

    public bool MatchesSignature(IReadOnlyList<byte> values) => values.SequenceEqual(Signature);

    /// <summary>溫度 <paramref name="temperature"/> 時 EC 所在的段（0 起算）。</summary>
    public int Segment(double temperature)
    {
        var segment = 0;
        for (var i = 1; i < StageFrom.Length; i++)
        {
            if (temperature >= StageFrom[i])
            {
                segment = i;
            }
        }

        return segment;
    }

    public static string Format(IReadOnlyList<byte> duties) => string.Join("/", duties) + "%";
}

/// <summary>
/// Minisforum AI X1 Pro（主機板 F8BAC、BIOS 1.08、ACPI EC）的已驗證 EC 配置。
/// 來源與驗證過程見 X1Pro-FanControl 的 AI-HANDOFF.md 第 5 節：兩張表的轉速位元組都在使用者同意下實測可寫，
/// 使用者以耳朵確認風扇有反應；門檻溫度、0x2F、OEM 指令都沒有寫過，這裡也不寫。
/// </summary>
internal static class X1ProEc
{
    public const string Board = "F8BAC";

    /// <summary>CPU 溫度（DSDT 的 DIEH，濾波過的 SB-TSI 溫度）：EC 用它選主風扇的段。</summary>
    public const byte CpuTemperature = 0x09;

    /// <summary>主機板熱敏電阻（Linux 的 UM780 XTX 驅動記為系統風扇的控制溫度）。</summary>
    public const byte SystemTemperature = 0x05;

    /// <summary>用途未確認：隨負載快速變化（55–68）。</summary>
    public const byte Unknown04 = 0x04;

    /// <summary>用途未確認：31–40，很穩定。</summary>
    public const byte Unknown06 = 0x06;

    /// <summary>
    /// 副風扇（吹記憶體與 SSD）：四段。EC 選段用的不是記憶體溫度（很可能是 0x05），
    /// 所以要控制它必須把四段寫成同一個值；只寫第一段時機器一熱 EC 就跳到後面的段。
    /// </summary>
    public static readonly EcFanTable Aux = new()
    {
        Key = "aux",
        Name = "副風扇",
        DutyRegisters = [0x30, 0x33, 0x36, 0x39],
        DefaultDuties = [14, 18, 22, 41],
        SignatureRegisters = [0x31, 0x32, 0x34, 0x35, 0x37, 0x38, 0x3A, 0x3B],
        Signature = [38, 0, 48, 38, 91, 48, 100, 90],
        StageFrom = [0, 38, 48, 91],
        SelectorRegister = SystemTemperature,
        SelectorVerified = false,
    };

    /// <summary>
    /// 主風扇（CPU）：八段，EC 依 CPU 溫度（0x09）選段。BIOS 預設 96°C 以上也只到 51%。
    /// 只能調高：每段不低於 BIOS 預設、也不比前一段低；選段仍交給 EC，程式當掉時風扇照樣跟著 CPU 溫度走。
    /// </summary>
    public static readonly EcFanTable Main = new()
    {
        Key = "cpu",
        Name = "主風扇",
        DutyRegisters = [0x10, 0x13, 0x16, 0x19, 0x1C, 0x1F, 0x22, 0x25],
        DefaultDuties = [0, 18, 22, 28, 32, 36, 41, 51],
        SignatureRegisters = [0x11, 0x12, 0x14, 0x15, 0x17, 0x18, 0x1A, 0x1B, 0x1D, 0x1E, 0x20, 0x21, 0x23, 0x24, 0x26, 0x27, 0x2F],
        Signature = [25, 0, 45, 25, 54, 45, 66, 54, 80, 66, 87, 80, 96, 87, 100, 96, 0xB2],
        StageFrom = [0, 25, 45, 54, 66, 80, 87, 96],
        SelectorRegister = CpuTemperature,
        SelectorVerified = true,
    };

    /// <summary>副風扇的硬體下限（低於 14% 沒有測過）。</summary>
    public const int AuxMinimum = 14;

    public const int Maximum = 100;

    /// <summary>副風扇：四段寫成同一個值，不論 EC 選到哪一段都是這個轉速。</summary>
    public static byte[] AuxUniform(int duty)
    {
        var value = (byte)Math.Clamp(duty, AuxMinimum, Maximum);
        return [value, value, value, value];
    }

    /// <summary>
    /// 主風扇保底：每段取 max(BIOS 預設, 保底)。結果一定不低於預設、而且逐段不遞減（預設本身遞增），
    /// 高溫時 EC 仍會依自己的表往上加；保底 0 就是 BIOS 預設。
    /// </summary>
    public static byte[] MainFloor(int floor)
    {
        var value = (byte)Math.Clamp(floor, 0, Maximum);
        return Main.DefaultDuties.Select(d => Math.Max(d, value)).ToArray();
    }

    /// <summary>EC 溫度位置的合理範圍（0 代表沒有讀值）。</summary>
    public static double? ValidTemperature(byte value) => value is > 0 and < 125 ? value : null;
}
