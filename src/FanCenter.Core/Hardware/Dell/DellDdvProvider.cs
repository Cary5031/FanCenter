using System.Management;
using System.Runtime.InteropServices;
using FanCenter.Core.Diagnostics;
using FanCenter.Core.Model;

namespace FanCenter.Core.Hardware.Dell;

/// <summary>
/// Dell 電腦的風扇轉速，讀自 BIOS 的 DDV WMI 介面（<see cref="DellDdvWmi"/>）。
/// Dell 的風扇由自家 EC 與 BIOS 管理、不經過 Super I/O 晶片，LibreHardwareMonitor 讀不到。
/// DDV 沒有控制風扇的方法：每個風扇是一個轉速感測器加一個「僅監控」的風扇通道，掛在主機板裝置下。
/// </summary>
public sealed class DellDdvProvider : IHardwareProvider
{
    /// <summary>和 ACPI 熱區相同：韌體讀數（經過 EC）不需要每週期讀取；仍在感測器的新鮮期限（至少 5 秒）內。</summary>
    internal static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(2);

    /// <summary>支援的介面版本，與 Linux dell-wmi-ddv 驅動相同。</summary>
    internal const uint MinVersion = 2;

    internal const uint MaxVersion = 3;

    internal const string ReadOnlyText = "Dell BIOS 的 DDV 介面只提供轉速讀數，沒有提供由軟體控制風扇的方法。";

    /// <summary>FanSensorInformation 每個風扇佔的位元組數：類型 1 位元組、轉速 2 位元組（little-endian）。</summary>
    private const int FanEntrySize = 3;

    /// <summary>風扇資料的結尾位元組。</summary>
    private const byte Terminator = 0xFF;

    private readonly ILogSink _log;
    private readonly Func<IDellDdv>? _factory;
    private readonly List<DellDdvFanChannel> _fans = new();
    private IDellDdv? _ddv;
    private DateTime _lastPoll = DateTime.MinValue;
    private string _status = "尚未啟動";

    public DellDdvProvider(ILogSink log)
    {
        _log = log;
    }

    /// <summary>測試用：注入 DDV 介面，略過 WMI。</summary>
    internal DellDdvProvider(ILogSink log, Func<IDellDdv> factory)
        : this(log)
    {
        _factory = factory;
    }

    public string Name => "Dell BIOS (DDV)";

    public string Status => _status;

    public bool IsActive => _ddv is not null && _fans.Count > 0;

    public void Open(HardwareRegistry registry)
    {
        var reason = string.Empty;
        IDellDdv? ddv = _factory is null ? DellDdvWmi.TryCreate(out reason) : _factory();
        if (ddv is null)
        {
            _status = reason;
            return;
        }

        var keep = false;
        try
        {
            var version = ddv.ReadVersion();
            if (version is < MinVersion or > MaxVersion)
            {
                _status = $"Dell DDV 介面版本 {version} 未經驗證（只支援 {MinVersion}、{MaxVersion}），不讀取";
                return;
            }

            var (rawSize, rawData) = ddv.ReadFanSensors();
            var entries = ParseFanEntries(rawSize, rawData);
            if (entries is null)
            {
                _status = "Dell DDV 回傳的風扇資料格式不符，不讀取";
                return;
            }

            if (entries.Count == 0)
            {
                _status = "Dell DDV 介面沒有回報風扇";
                return;
            }

            var device = registry.FirstOfKind(DeviceKind.Motherboard) ?? registry.GetOrAdd("mb:dell", "Dell 主機板", DeviceKind.Motherboard);
            var names = FanNames(entries.Select(e => e.Type).ToList());
            for (var i = 0; i < entries.Count; i++)
            {
                var rpm = new Sensor($"{device.Id}/dell-ddv/fan{i}/rpm", names[i], SensorKind.Fan, device, Name);
                device.Sensors.Add(rpm);
                var fan = new DellDdvFanChannel($"{device.Id}/dell-ddv/fan{i}", names[i], device, rpm);
                device.Fans.Add(fan);
                _fans.Add(fan);
            }

            registry.MarkChanged();
            _ddv = ddv;
            keep = true;
            _lastPoll = DateTime.UtcNow;
            Apply(entries, _lastPoll);
            _status = $"{_fans.Count} 個風扇（{string.Join("、", names)}），介面版本 {version}，唯讀";
        }
        catch (Exception ex) when (ex is HardwareException or ManagementException or COMException or UnauthorizedAccessException)
        {
            _status = $"讀取 Dell DDV 介面失敗：{ex.Message}";
            _log.Warn($"[{Name}] {_status}");
        }
        finally
        {
            if (!keep)
            {
                ddv.Dispose();
            }
        }
    }

    public void Update(DateTime nowUtc)
    {
        if (_ddv is null || _fans.Count == 0 || nowUtc - _lastPoll < PollInterval || !_fans[0].Device.PollingEnabled)
        {
            return;
        }

        _lastPoll = nowUtc;
        IReadOnlyList<DellDdvFanEntry>? entries;
        try
        {
            var (rawSize, rawData) = _ddv.ReadFanSensors();
            entries = ParseFanEntries(rawSize, rawData);
        }
        catch
        {
            // 讀取失敗時轉速設為無資料；例外交給 HardwareHub 記錄（同一錯誤每分鐘最多一次）
            Apply(null, nowUtc);
            throw;
        }

        Apply(entries, nowUtc);
        if (entries is null)
        {
            throw new HardwareException("Dell DDV 回傳的風扇資料格式不符");
        }
    }

    /// <summary>把讀到的轉速寫進感測器；沒有資料（null）或回報的風扇比登錄的少時，缺的設為無資料。</summary>
    private void Apply(IReadOnlyList<DellDdvFanEntry>? entries, DateTime nowUtc)
    {
        for (var i = 0; i < _fans.Count; i++)
        {
            _fans[i].Rpm.SetValue(entries is not null && i < entries.Count ? entries[i].Rpm : null, nowUtc);
        }
    }

    public void Dispose()
    {
        _ddv?.Dispose();
        _ddv = null;
    }

    /// <summary>
    /// 解析 FanSensorInformation 的資料：每個風扇 3 個位元組，最後接一個 0xFF。
    /// <paramref name="rawSize"/> 是 DDV 宣告的長度（含結尾）；資料可以比宣告的長，多出的部分不看。
    /// 格式不符時傳回 null，不猜測數值：DDV 出錯時可能回傳不完整的資料（Linux dell-wmi-ddv 驅動文件）。
    /// </summary>
    internal static IReadOnlyList<DellDdvFanEntry>? ParseFanEntries(uint rawSize, byte[]? rawData)
    {
        if (rawData is null || rawSize == 0 || rawSize > rawData.Length
            || rawSize % FanEntrySize != 1 || rawData[rawSize - 1] != Terminator)
        {
            return null;
        }

        var count = (int)(rawSize / FanEntrySize);
        var entries = new List<DellDdvFanEntry>(count);
        for (var i = 0; i < count; i++)
        {
            var offset = i * FanEntrySize;
            entries.Add(new DellDdvFanEntry(rawData[offset], rawData[offset + 1] | (rawData[offset + 2] << 8)));
        }

        return entries;
    }

    /// <summary>風扇類型代碼的名稱（對照表取自 Linux dell-wmi-ddv 驅動）。</summary>
    internal static string FanLabel(byte type) => type switch
    {
        0x00 => "CPU 風扇",
        0x01 => "系統風扇",
        0x02 => "顯示卡風扇",
        0x03 => "電源供應器風扇",
        0x04 => "晶片組風扇",
        0x05 => "記憶體風扇",
        0x06 => "PCI 風扇",
        0x07 => "硬碟風扇",
        0x11 => "擴充座系統風扇",
        0x12 => "擴充座顯示卡風扇",
        0x13 => "擴充座電源供應器風扇",
        0x14 => "擴充座晶片組風扇",
        _ => $"風扇（類型 0x{type:X2}）",
    };

    /// <summary>依回報順序取名：只有一個的用原名，同名的全部加上序號（「系統風扇 1」「系統風扇 2」）。</summary>
    internal static IReadOnlyList<string> FanNames(IReadOnlyList<byte> types)
    {
        var labels = types.Select(FanLabel).ToList();
        var totals = labels.GroupBy(l => l).ToDictionary(g => g.Key, g => g.Count());
        var counters = new Dictionary<string, int>();
        return labels.Select(l => totals[l] > 1 ? $"{l} {DeviceKeys.NextOrdinal(counters, l) + 1}" : l).ToList();
    }
}

/// <summary>DDV 回報的一個風扇：類型代碼與轉速（RPM）。</summary>
internal readonly record struct DellDdvFanEntry(byte Type, int Rpm);

/// <summary>DDV 回報的風扇：只能看轉速，不能控制（<see cref="CanControl"/> 固定為 false）。</summary>
internal sealed class DellDdvFanChannel : IFanChannel
{
    public DellDdvFanChannel(string id, string name, Device device, Sensor rpm)
    {
        Id = id;
        Name = name;
        Device = device;
        Rpm = rpm;
    }

    public string Id { get; }

    public string Name { get; }

    public Device Device { get; }

    public Sensor Rpm { get; }

    public bool CanControl => false;

    public double MinPercent => 0;

    public double MaxPercent => 100;

    public bool AllowsZero => false;

    public Sensor? RpmSensor => Rpm;

    public Sensor? DutySensor => null;

    public bool IsSoftwareControlled => false;

    public double? LastCommandedPercent => null;

    public string? ReadOnlyReason => DellDdvProvider.ReadOnlyText;

    public void SetPercent(double percent) => throw new HardwareException("Dell DDV 介面不能控制風扇");

    public void Release()
    {
    }
}
