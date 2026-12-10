namespace FanCenter.Core.Hardware.Nvidia;

/// <summary>
/// 一個電源政策項目（NVAPI 未公開格式；欄位意義依實測推定）。
/// </summary>
/// <param name="Domain">項目編號（0–255；每張卡的編號不同，不能寫死）。</param>
/// <param name="Type">類型：0＝板卡總功耗、3＝供電輸入功耗、4＝供電輸入電流（其他類型不使用）。</param>
/// <param name="Channel">量測通道；同一路輸入的功耗與電流項目通道相同。</param>
/// <param name="Unit">單位：0＝功耗（mW）、1＝電流（mA）。</param>
/// <param name="DefaultLimit">預設上限（mW 或 mA）。</param>
/// <param name="MaxLimit">最高上限（mW 或 mA）；1001000 以上代表不設限。</param>
internal sealed record PowerPolicy(int Domain, int Type, int Channel, int Unit, int DefaultLimit, int MaxLimit);

/// <summary>一路供電輸入（PCIe 插槽、8-pin 等）。</summary>
/// <param name="Name">顯示名稱，例如「PCIe 插槽」「8-pin #1」。</param>
/// <param name="Channel">量測通道。</param>
/// <param name="PowerDomain">功耗項目編號。</param>
/// <param name="CurrentDomain">電流項目編號；沒有對應的電流項目時為 null。</param>
/// <param name="DefaultLimitWatts">驅動的預設功耗上限（W），用來判斷接頭種類。</param>
internal sealed record PowerRail(string Name, int Channel, int PowerDomain, int? CurrentDomain, double DefaultLimitWatts)
{
    /// <summary>PCIe 插槽（不是線材接頭）。</summary>
    public bool IsSlot => DefaultLimitWatts <= GpuPowerRails.SlotMaxWatts;

    /// <summary>額定電流（A）：預設功耗上限 ÷ 12 V。</summary>
    public double RatedAmps => DefaultLimitWatts / 12.0;
}

/// <summary>一路供電輸入的最新讀數。</summary>
internal sealed class PowerRailReading
{
    public PowerRailReading(PowerRail rail)
    {
        Rail = rail;
    }

    public PowerRail Rail { get; }

    public double? Watts { get; set; }

    public double? Amps { get; set; }

    /// <summary>電壓（V）：驅動沒有回報，用功耗除以電流推算。</summary>
    public double? Volts => GpuPowerRails.Voltage(Watts, Amps);
}

/// <summary>
/// NVIDIA 顯示卡各供電輸入（PCIe 插槽、6／8／16-pin）的功耗與電流。
/// <para>
/// 資料來源是 NVAPI 未公開的電源政策查詢（過電流保護）：<c>NvAPI_GPU_ClientOcInfoGetStatus</c> 讀項目定義，
/// <c>NvAPI_GPU_ClientOcMeasurementGetStatus</c> 讀即時量測。ID、資料格式與欄位位置取自 LibreHardwareMonitor
/// 未合併的 PR #2594（作者反組譯驅動得到，在 ASUS Astral RTX 5090 上測試）；判斷規則是在 RTX 3090 Founders Edition 上實測整理的。
/// </para>
/// <para>
/// 因為是未公開介面，只供顯示，不參與控溫。啟動時讀一次，各路功耗加總要和板卡總功耗一致，才建立感測器；
/// 對不上就代表這張卡的資料和這裡的判斷不同，寧可不顯示。
/// </para>
/// </summary>
internal sealed class GpuPowerRails
{
    internal const int InfoStride = 10604;
    internal const int MeasurementStride = 14184;
    internal const int MaskOffset = 4;
    internal const int MaskLength = 32;
    internal const int DomainCount = 256;

    /// <summary>上限達到這個值代表不設限（例如核心晶片的合計功耗），這類項目不是實際的供電輸入。</summary>
    internal const int Uncapped = 1001000;

    internal const int TypeBoard = 0;
    internal const int TypeInputPower = 3;
    internal const int TypeInputCurrent = 4;
    internal const int UnitPower = 0;
    internal const int UnitCurrent = 1;

    /// <summary>預設上限在這個值（W）以下的是 PCIe 插槽（12 V 為 66 W）。</summary>
    internal const double SlotMaxWatts = 70;

    /// <summary>電流低於此值（A）時不推算電壓，避免除以接近 0 的數字。</summary>
    internal const double MinAmpsForVoltage = 0.05;

    // 項目定義紀錄裡的欄位位置（位元組）
    private const int InfoType = 0;
    private const int InfoChannel = 4;
    private const int InfoUnit = 8;
    private const int InfoDefault = 16;
    private const int InfoMax = 20;

    // 量測紀錄裡的欄位位置（位元組）
    private const int MeasurementType = 0;
    private const int MeasurementValue = 8;

    /// <summary>資料格式（依驅動版本不同）：版本值、結構大小與第一筆紀錄的位置。</summary>
    internal sealed record Layout(uint InfoVersion, int InfoSize, int InfoBase, uint MeasurementVersion, int MeasurementSize, int MeasurementBase)
    {
        public int InfoBufferSize => Math.Max(InfoSize, InfoBase + (InfoStride * DomainCount));

        public int MeasurementBufferSize(int maxDomain) => Math.Max(MeasurementSize, MeasurementBase + (MeasurementStride * (maxDomain + 1)) + 16);

        public int InfoOffset(int domain) => InfoBase + (InfoStride * domain);

        public int MeasurementOffset(int domain) => MeasurementBase + (MeasurementStride * domain);
    }

    /// <summary>依序嘗試：較舊的格式（RTX 3090、驅動 621 系列實測可用）與較新的格式（PR #2594 在 RTX 5090 上使用）。</summary>
    internal static readonly Layout[] Layouts =
    [
        new(0x000F4BF4, 0x00054BF4, 1088, 0x000B00B8, 0x000B00B8, 4536),
        new(0x002BA030, 0x002BA030, 1200, 0x004B3850, 0x00493850, 4664),
    ];

    private readonly IntPtr _gpu;
    private readonly Layout _layout;
    private readonly byte[] _mask;
    private readonly int _maxDomain;
    private readonly byte[] _buffer;
    private readonly Dictionary<int, int> _expectedTypes;

    private GpuPowerRails(IntPtr gpu, Layout layout, int boardDomain, IReadOnlyList<PowerRail> rails, Dictionary<int, int> expectedTypes)
    {
        _gpu = gpu;
        _layout = layout;
        BoardDomain = boardDomain;
        Readings = rails.Select(r => new PowerRailReading(r)).ToList();
        _expectedTypes = expectedTypes;
        _maxDomain = expectedTypes.Keys.Max();
        _mask = new byte[MaskLength];
        foreach (var domain in expectedTypes.Keys)
        {
            _mask[domain >> 3] |= (byte)(1 << (domain & 7));
        }

        _buffer = new byte[layout.MeasurementBufferSize(_maxDomain)];
    }

    public int BoardDomain { get; }

    public IReadOnlyList<PowerRailReading> Readings { get; }

    /// <summary>最近一次讀到的板卡總功耗（W）。</summary>
    public double? BoardWatts { get; private set; }

    /// <summary>
    /// 探測一張 GPU：讀項目定義、判斷各路供電輸入、讀一次量測並檢查加總。
    /// 不支援或檢查不通過時回傳 null，<paramref name="reason"/> 說明原因。
    /// </summary>
    public static GpuPowerRails? TryCreate(IntPtr gpu, out string reason)
    {
        if (!NvApiNative.TryInitialize())
        {
            reason = "NVAPI 不可用";
            return null;
        }

        foreach (var layout in Layouts)
        {
            var info = new byte[layout.InfoBufferSize];
            WriteHeader(info, layout.InfoVersion, AllDomains());
            if (NvApiNative.OcInfo(gpu, info) != NvApiNative.Ok)
            {
                continue;
            }

            var policies = ParseInfo(info, layout);
            var (board, rails) = Classify(policies);
            if (board is null || rails.Count == 0)
            {
                reason = "沒有可判斷的供電輸入";
                return null;
            }

            var expected = new Dictionary<int, int> { [board.Value] = TypeBoard };
            foreach (var rail in rails)
            {
                expected[rail.PowerDomain] = TypeInputPower;
                if (rail.CurrentDomain is int c)
                {
                    expected[c] = TypeInputCurrent;
                }
            }

            var reader = new GpuPowerRails(gpu, layout, board.Value, rails, expected);
            if (!reader.Read())
            {
                reason = "量測查詢失敗";
                return null;
            }

            var railWatts = reader.Readings.Select(r => r.Watts ?? 0).ToList();
            if (reader.BoardWatts is not double boardWatts || !IsConsistent(boardWatts, railWatts))
            {
                reason = $"各路加總 {railWatts.Sum():0.0} W 與板卡總功耗 {reader.BoardWatts ?? 0:0.0} W 對不上";
                return null;
            }

            reason = string.Empty;
            return reader;
        }

        reason = "驅動不支援電源政策查詢";
        return null;
    }

    /// <summary>讀一次即時量測；失敗或資料格式不符時所有讀數設為 null 並回傳 false。</summary>
    public bool Read()
    {
        Array.Clear(_buffer, 0, Math.Min(_buffer.Length, _layout.MeasurementOffset(_maxDomain + 1)));
        WriteHeader(_buffer, _layout.MeasurementVersion, _mask);
        var ok = NvApiNative.OcMeasurement(_gpu, _buffer) == NvApiNative.Ok
                 && _expectedTypes.All(e => ReadInt(_buffer, _layout.MeasurementOffset(e.Key) + MeasurementType) == e.Value);

        BoardWatts = ok ? Milli(ReadMeasurement(_buffer, _layout, BoardDomain)) : null;
        foreach (var reading in Readings)
        {
            reading.Watts = ok ? Milli(ReadMeasurement(_buffer, _layout, reading.Rail.PowerDomain)) : null;
            reading.Amps = ok && reading.Rail.CurrentDomain is int c ? Milli(ReadMeasurement(_buffer, _layout, c)) : null;
        }

        return ok;
    }

    /// <summary>解析項目定義：遮罩標示驅動支援的項目，每個項目一筆固定長度的紀錄。</summary>
    internal static List<PowerPolicy> ParseInfo(byte[] info, Layout layout)
    {
        var policies = new List<PowerPolicy>();
        for (var domain = 0; domain < DomainCount; domain++)
        {
            if ((info[MaskOffset + (domain >> 3)] & (1 << (domain & 7))) == 0)
            {
                continue;
            }

            var o = layout.InfoOffset(domain);
            if (o + InfoMax + sizeof(int) > info.Length)
            {
                break;
            }

            policies.Add(new PowerPolicy(
                domain,
                ReadInt(info, o + InfoType),
                ReadInt(info, o + InfoChannel),
                ReadInt(info, o + InfoUnit),
                ReadInt(info, o + InfoDefault),
                ReadInt(info, o + InfoMax)));
        }

        return policies;
    }

    /// <summary>
    /// 從項目定義找出板卡總功耗與各路供電輸入：
    /// 只看上限有效的項目；板卡總功耗是類型 0 的功耗，供電輸入是類型 3 的功耗，
    /// 再依通道編號配對類型 4 的電流；依預設上限判斷接頭種類並命名。
    /// </summary>
    internal static (int? BoardDomain, List<PowerRail> Rails) Classify(IEnumerable<PowerPolicy> policies)
    {
        var valid = policies.Where(p => p.MaxLimit > 0 && p.MaxLimit < Uncapped).ToList();
        var board = valid.FirstOrDefault(p => p.Type == TypeBoard && p.Unit == UnitPower)?.Domain;
        var inputs = valid
            .Where(p => p.Type == TypeInputPower && p.Unit == UnitPower)
            .GroupBy(p => p.Channel)
            .Select(g => g.First())
            .OrderBy(p => p.Channel)
            .ToList();
        var currents = valid.Where(p => p.Type == TypeInputCurrent && p.Unit == UnitCurrent).ToList();

        var kinds = inputs.Select(p => ConnectorKind(p.DefaultLimit / 1000.0)).ToList();
        var rails = new List<PowerRail>();
        for (var i = 0; i < inputs.Count; i++)
        {
            var kind = kinds[i];
            var name = kinds.Count(k => k == kind) > 1 ? $"{kind} #{kinds.Take(i + 1).Count(k => k == kind)}" : kind;
            var current = currents.FirstOrDefault(c => c.Channel == inputs[i].Channel);
            rails.Add(new PowerRail(name, inputs[i].Channel, inputs[i].Domain, current?.Domain, inputs[i].DefaultLimit / 1000.0));
        }

        return (board, rails);
    }

    /// <summary>
    /// 依預設功耗上限判斷接頭種類：PCIe 插槽的 12 V 是 66 W（5.5 A），6-pin 75 W，8-pin 150 W。
    /// 16-pin（12VHPWR／12V-2x6）依線材是 150–600 W；150 W 的 16-pin 和 8-pin 分不出來，所以只把 300 W 以上當成 16-pin。
    /// </summary>
    internal static string ConnectorKind(double defaultWatts) => defaultWatts switch
    {
        <= SlotMaxWatts => "PCIe 插槽",
        <= 80 => "6-pin",
        <= 160 => "8-pin",
        >= 300 => "16-pin",
        _ => "供電輸入",
    };

    /// <summary>各路功耗加總和板卡總功耗相差 10%（至少容許 5 W）以內，才算判斷正確。</summary>
    internal static bool IsConsistent(double boardWatts, IReadOnlyCollection<double> railWatts) =>
        boardWatts > 0 && railWatts.Count > 0 && Math.Abs(railWatts.Sum() - boardWatts) <= Math.Max(5, boardWatts * 0.1);

    /// <summary>功耗除以電流推算電壓；電流太小時不推算。</summary>
    internal static double? Voltage(double? watts, double? amps) =>
        watts is double w && amps is double a && a >= MinAmpsForVoltage ? w / a : null;

    internal static int ReadMeasurement(byte[] buffer, Layout layout, int domain) =>
        ReadInt(buffer, layout.MeasurementOffset(domain) + MeasurementValue);

    internal static void WriteHeader(byte[] buffer, uint version, byte[] mask)
    {
        BitConverter.GetBytes(version).CopyTo(buffer, 0);
        Buffer.BlockCopy(mask, 0, buffer, MaskOffset, MaskLength);
    }

    private static byte[] AllDomains()
    {
        var mask = new byte[MaskLength];
        Array.Fill(mask, (byte)0xFF);
        return mask;
    }

    private static double? Milli(int value) => value >= 0 ? value / 1000.0 : null;

    private static int ReadInt(byte[] buffer, int offset) =>
        offset >= 0 && offset + sizeof(int) <= buffer.Length ? BitConverter.ToInt32(buffer, offset) : 0;
}
