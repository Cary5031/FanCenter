using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using FanCenter.Core.Diagnostics;
using FanCenter.Core.Engine;
using FanCenter.Core.Model;
using Microsoft.Win32.SafeHandles;

namespace FanCenter.Core.Hardware.Windows;

/// <summary>
/// 儲存裝置的溫度、健康與使用狀況，直接用 Windows 的唯讀 IOCTL 讀取：
/// <list type="bullet">
/// <item>溫度：NVMe 的 SMART／Health 記錄頁（複合溫度＋各感測器）；其他磁碟（含 USB 外接碟）用 Windows 的溫度描述。讀不到溫度的磁碟仍然列出，只有使用狀況。</item>
/// <item>健康：剩餘壽命、可用備用空間、累計讀寫量、通電時數、不安全關機、媒體錯誤、嚴重警告。</item>
/// <item>使用狀況：使用率（活動時間）、讀寫速度、已用空間。</item>
/// </list>
/// 取代 LibreHardwareMonitor 的儲存裝置功能（DiskInfoToolkit）：它列舉磁碟時偶爾會讓整個行程當掉
/// （AccessViolationException，無法攔截，X1Pro-FanControl 遇過），對常駐的風扇控制程式風險太大。
/// </summary>
public sealed class NvmeStorageProvider : IHardwareProvider, IProviderAlerts
{
    private const uint IoctlStorageQueryProperty = 0x2D1400;
    private const uint IoctlDiskPerformance = 0x70020;
    private const uint IoctlVolumeGetDiskExtents = 0x560000;
    private const int StorageDeviceProperty = 0;
    private const int StorageDeviceProtocolSpecificProperty = 50;
    private const int StorageDeviceTemperatureProperty = 52;
    private const int ProtocolTypeNvme = 3;
    private const int NvmeDataTypeLogPage = 2;
    private const int NvmeLogPageHealthInfo = 2;
    private const int HealthLogSize = 512;
    private const int HealthDataOffset = 8 + 40; // STORAGE_PROTOCOL_DATA_DESCRIPTOR 的標頭＋STORAGE_PROTOCOL_SPECIFIC_DATA
    private const int MaxDisks = 32;

    private static readonly TimeSpan HealthInterval = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan IdleHealthInterval = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan SpaceInterval = TimeSpan.FromSeconds(60);

    private readonly ILogSink _log;
    private readonly bool _watchDisplay;
    private readonly List<Disk> _disks = new();
    private DisplayStateMonitor? _display;
    private bool _displayWasOff;
    private DateTime _lastSpace = DateTime.MinValue;
    private string _status = "尚未啟動";

    /// <param name="watchDisplay">螢幕關閉、而且溫度沒被控溫使用時，降低 SMART 記錄的讀取頻率（讀取會喚醒省電中的 SSD）。</param>
    public NvmeStorageProvider(ILogSink log, bool watchDisplay = true)
    {
        _log = log;
        _watchDisplay = watchDisplay;
    }

    public string Name => "Windows 儲存裝置 (NVMe)";

    public string Status => _status;

    public bool IsActive => _disks.Count > 0;

    public void Open(HardwareRegistry registry)
    {
        var ordinals = new Dictionary<string, int>();
        for (var number = 0; number < MaxDisks; number++)
        {
            using var handle = OpenDisk(number);
            if (handle is null)
            {
                continue;
            }

            try
            {
                if (Probe(number, handle, registry, ordinals) is { } disk)
                {
                    _disks.Add(disk);
                }
            }
            catch (Exception ex) when (ex is Win32Exception or IOException)
            {
                _log.Debug($"[{Name}] 磁碟 {number}：{ex.Message}");
            }
        }

        if (_disks.Count == 0)
        {
            _status = DescribeDisks([]);
            return;
        }

        registry.MarkChanged();
        Update(DateTime.UtcNow);
        _status = DescribeDisks(_disks.Select(d => (d.Device.Name, d.IsNvme, d.Composite is not null)).ToList());
        if (_watchDisplay)
        {
            _display = new DisplayStateMonitor();
        }
    }

    private Disk? Probe(int number, SafeFileHandle handle, HardwareRegistry registry, Dictionary<string, int> ordinals)
    {
        var descriptor = QueryProperty(handle, StorageDeviceProperty, 1024);
        if (descriptor is null || descriptor.Length < 36)
        {
            return null;
        }

        var bus = BitConverter.ToInt32(descriptor, 28);
        var isNvme = bus == 17;
        if (!IsListedBus(bus))
        {
            return null;
        }

        var vendor = AsciiAt(descriptor, BitConverter.ToInt32(descriptor, 12));
        var product = AsciiAt(descriptor, BitConverter.ToInt32(descriptor, 16));
        var firmware = AsciiAt(descriptor, BitConverter.ToInt32(descriptor, 20));
        var model = string.Join(" ", new[] { vendor, product }.Where(s => s.Length > 0));
        if (model.Length == 0)
        {
            model = $"磁碟 {number}";
        }

        // 溫度：NVMe 讀健康記錄頁，其他磁碟（含 USB 外接碟）試讀一次 Windows 的溫度描述。
        // 都讀不到的磁碟仍然列出，只有使用狀況（使用率、讀寫速度、已用空間）
        var temperature = QueryProperty(handle, StorageDeviceTemperatureProperty, 1024);
        byte[]? health = isNvme ? ReadHealth(handle) : null;

        var slug = DeviceKeys.Slug(model);
        var ordinal = DeviceKeys.NextOrdinal(ordinals, slug);
        var device = registry.GetOrAdd($"storage:{slug}#{ordinal}", model, DeviceKind.Storage);
        device.Detail = $"{(isNvme ? "NVMe" : BusName(bus))} · 磁碟 {number}{(firmware.Length > 0 ? $" · 韌體 {firmware}" : string.Empty)}";
        var disk = new Disk(number, model, isNvme, device);

        if (health is not null || temperature is not null)
        {
            disk.Composite = Add(disk, "temp", isNvme ? "複合溫度 (Composite)" : "溫度", SensorKind.Temperature, SensorRole.StorageTemperature, 1);
        }

        if (temperature is { Length: >= 24 })
        {
            var critical = BitConverter.ToInt16(temperature, 8);
            var warning = BitConverter.ToInt16(temperature, 10);
            if (warning is > 0 and < 150)
            {
                disk.WarningTemperature = warning;
                disk.Thresholds.Add((Add(disk, "warning-temp", "警告溫度 (WCTEMP)", SensorKind.Temperature, SensorRole.None, 10), warning));
            }

            if (critical is > 0 and < 150)
            {
                disk.CriticalTemperature = critical;
                disk.Thresholds.Add((Add(disk, "critical-temp", "臨界溫度 (CCTEMP)", SensorKind.Temperature, SensorRole.None, 10), critical));
            }
        }

        if (health is not null)
        {
            for (var i = 0; i < disk.Extra.Length; i++)
            {
                if (BitConverter.ToUInt16(health, 200 + (2 * i)) != 0)
                {
                    disk.Extra[i] = Add(disk, $"temp{i + 1}", $"溫度感測器 {i + 1}", SensorKind.Temperature, SensorRole.None, 10);
                }
            }

            disk.Life = Add(disk, "life", "剩餘壽命", SensorKind.Level, SensorRole.None, 10);
            disk.Spare = Add(disk, "spare", "可用備用空間", SensorKind.Level, SensorRole.None, 10);
            disk.DataRead = Add(disk, "data-read", "累計讀取", SensorKind.Data, SensorRole.None, 10, "TB");
            disk.DataWritten = Add(disk, "data-written", "累計寫入", SensorKind.Data, SensorRole.None, 10, "TB");
            disk.PowerOnHours = Add(disk, "power-on-hours", "通電時數", SensorKind.Other, SensorRole.None, 10, "小時");
            disk.UnsafeShutdowns = Add(disk, "unsafe-shutdowns", "不安全關機", SensorKind.Other, SensorRole.None, 10, "次");
            disk.MediaErrors = Add(disk, "media-errors", "媒體錯誤", SensorKind.Other, SensorRole.None, 10, "次");
        }

        if (ReadPerformance(handle) is not null)
        {
            disk.Activity = Add(disk, "activity", "使用率（活動時間）", SensorKind.Load, SensorRole.None, 10);
            disk.ReadRate = Add(disk, "read-rate", "讀取速度", SensorKind.Throughput, SensorRole.None, 10, "MB/s");
            disk.WriteRate = Add(disk, "write-rate", "寫入速度", SensorKind.Throughput, SensorRole.None, 10, "MB/s");
        }

        disk.UsedSpace = Add(disk, "used-space", "已用空間", SensorKind.Load, SensorRole.None, 10);
        return disk;
    }

    private Sensor Add(Disk disk, string key, string name, SensorKind kind, SensorRole role, int priority, string? unit = null)
    {
        var sensor = new Sensor($"{disk.Device.Id}/disk/{key}", name, kind, disk.Device, Name)
        {
            Role = role,
            RolePriority = priority,
            CustomUnit = unit,
        };
        disk.Device.Sensors.Add(sensor);
        return sensor;
    }

    public void Update(DateTime nowUtc)
    {
        var displayOff = _display?.IsOff == true;
        var displayCameOn = _displayWasOff && !displayOff;
        _displayWasOff = displayOff;
        Dictionary<int, (double Used, double Total)>? space = null;
        if (nowUtc - _lastSpace >= SpaceInterval)
        {
            _lastSpace = nowUtc;
            space = ReadVolumeSpace();
        }

        foreach (var disk in _disks)
        {
            if (!disk.Device.PollingEnabled)
            {
                continue;
            }

            // 固定值與慢速更新的值每個週期重新發佈，畫面上才不會被當成過期資料
            foreach (var (sensor, value) in disk.Thresholds)
            {
                sensor.SetValue(value, nowUtc);
            }

            if (space is not null)
            {
                disk.UsedPercent = space.TryGetValue(disk.Number, out var s) && s.Total > 0 ? 100.0 * s.Used / s.Total : null;
            }

            disk.UsedSpace?.SetValue(disk.UsedPercent, nowUtc);

            using var handle = OpenDisk(disk.Number);
            if (handle is null)
            {
                SetMissing(disk, nowUtc);
                continue;
            }

            // 使用狀況：分割區管理員的計數器，不會喚醒磁碟，每個週期都讀
            if (disk.Activity is not null && ReadPerformance(handle) is { } perf)
            {
                if (disk.LastPerf is { } last && perf.QueryTime > last.QueryTime)
                {
                    var elapsed = perf.QueryTime - last.QueryTime;
                    var seconds = elapsed / 1e7;
                    disk.Activity.SetValue(Math.Clamp(100.0 * (1 - ((double)(perf.IdleTime - last.IdleTime) / elapsed)), 0, 100), nowUtc);
                    disk.ReadRate!.SetValue(Math.Max(0, perf.BytesRead - last.BytesRead) / seconds / 1e6, nowUtc);
                    disk.WriteRate!.SetValue(Math.Max(0, perf.BytesWritten - last.BytesWritten) / seconds / 1e6, nowUtc);
                }

                disk.LastPerf = perf;
            }

            // 讀不到溫度的磁碟只有使用狀況：不再查溫度與健康記錄，也不累計讀取失敗
            if (disk.Composite is null)
            {
                continue;
            }

            // 溫度與健康：平常每 3 秒讀一次；螢幕關閉而且沒被控溫使用時每分鐘一次（讀取會喚醒省電中的 SSD），螢幕一亮就補讀
            var essential = disk.Device.Sensors.Any(x => x.UsedByControl);
            var interval = displayOff && !essential ? IdleHealthInterval : HealthInterval;
            if (nowUtc - disk.LastHealth < interval && !displayCameOn)
            {
                continue;
            }

            disk.LastHealth = nowUtc;
            if (disk.IsNvme)
            {
                UpdateHealth(disk, ReadHealth(handle), nowUtc);
            }
            else
            {
                var temperature = QueryProperty(handle, StorageDeviceTemperatureProperty, 1024);
                double? t = temperature is { Length: >= 40 } && BitConverter.ToUInt16(temperature, 12) > 0 ? BitConverter.ToInt16(temperature, 26) : null;
                disk.Composite?.SetValue(t is > 0 and < 150 ? t : null, nowUtc);
                CountFailure(disk, t is null);
            }
        }
    }

    private void UpdateHealth(Disk disk, byte[]? log, DateTime nowUtc)
    {
        CountFailure(disk, log is null);
        if (log is null)
        {
            disk.Composite?.SetValue(null, nowUtc);
            return;
        }

        disk.CriticalWarning = log[0];
        disk.Composite?.SetValue(Kelvin(BitConverter.ToUInt16(log, 1)), nowUtc);
        for (var i = 0; i < disk.Extra.Length; i++)
        {
            disk.Extra[i]?.SetValue(Kelvin(BitConverter.ToUInt16(log, 200 + (2 * i))), nowUtc);
        }

        disk.Spare?.SetValue(log[3] <= 100 ? log[3] : null, nowUtc);
        disk.Life?.SetValue(Math.Max(0, 100 - log[5]), nowUtc);

        // 資料單位：1000 個 512 位元組（128 位元，只取低 64 位元）
        disk.DataRead?.SetValue(BitConverter.ToUInt64(log, 32) * 512_000.0 / 1e12, nowUtc);
        disk.DataWritten?.SetValue(BitConverter.ToUInt64(log, 48) * 512_000.0 / 1e12, nowUtc);
        disk.PowerOnHours?.SetValue(BitConverter.ToUInt64(log, 128), nowUtc);
        disk.UnsafeShutdowns?.SetValue(BitConverter.ToUInt64(log, 144), nowUtc);
        disk.MediaErrors?.SetValue(BitConverter.ToUInt64(log, 160), nowUtc);
    }

    private void CountFailure(Disk disk, bool failed)
    {
        if (!failed)
        {
            disk.Failures = 0;
            return;
        }

        if (++disk.Failures == 3)
        {
            _log.Warn($"[{Name}] {disk.Model} 連續 {disk.Failures} 次讀不到溫度");
        }
    }

    private static void SetMissing(Disk disk, DateTime nowUtc)
    {
        foreach (var sensor in disk.Device.Sensors.Where(s => disk.Thresholds.All(t => t.Sensor != s)))
        {
            sensor.SetValue(null, nowUtc);
        }
    }

    private static double? Kelvin(ushort kelvin) => kelvin is > 200 and < 420 ? kelvin - 273 : null;

    public IEnumerable<ProviderAlert> Alerts
    {
        get
        {
            foreach (var disk in _disks)
            {
                if (disk.CriticalWarning != 0)
                {
                    var bits = disk.CriticalWarning;
                    var thermalOnly = bits == 0x02;
                    yield return new ProviderAlert(
                        new EngineAlert($"nvme-critical:{disk.Device.Id}", thermalOnly ? AlertSeverity.Warning : AlertSeverity.Critical,
                            thermalOnly ? "SSD 溫度超過門檻" : "SSD 回報嚴重警告",
                            $"{disk.Model}：{DescribeCriticalWarning(bits)}。", disk.Device.Id),
                        StickySeconds: 30);
                }
                else if (disk.WarningTemperature is int warning && disk.Composite?.Value is double t && t >= warning)
                {
                    yield return new ProviderAlert(
                        new EngineAlert($"nvme-hot:{disk.Device.Id}", AlertSeverity.Warning, "SSD 溫度超過警告值",
                            $"{disk.Model} 複合溫度 {t:0}°C ≥ 警告值 {warning}°C，SSD 可能開始自行降速。", disk.Device.Id),
                        StickySeconds: 30);
                }
            }
        }
    }

    internal static string DescribeCriticalWarning(byte bits)
    {
        var parts = new List<string>();
        if ((bits & 0x01) != 0) parts.Add("可用備用空間低於門檻");
        if ((bits & 0x02) != 0) parts.Add("溫度超過門檻");
        if ((bits & 0x04) != 0) parts.Add("可靠度下降（媒體或內部錯誤過多）");
        if ((bits & 0x08) != 0) parts.Add("已進入唯讀模式");
        if ((bits & 0x10) != 0) parts.Add("揮發性記憶體備援失效");
        if ((bits & 0x20) != 0) parts.Add("持久記憶體區唯讀");
        return parts.Count > 0 ? string.Join("、", parts) : $"警告位元 0x{bits:X2}";
    }

    /// <summary>來源狀態：列出各磁碟。NVMe 以外只有溫度的標示「只有溫度」，讀不到溫度的標示「讀不到溫度」。</summary>
    internal static string DescribeDisks(IReadOnlyList<(string Name, bool IsNvme, bool HasTemperature)> disks)
    {
        if (disks.Count == 0)
        {
            return "找不到磁碟";
        }

        var names = disks.Select(d => d.Name + (!d.HasTemperature ? "，讀不到溫度" : d.IsNvme ? string.Empty : "，只有溫度"));
        return $"{disks.Count} 個磁碟（{string.Join("、", names)}），唯讀查詢";
    }

    // ───────────────────────────── IOCTL ─────────────────────────────

    private static SafeFileHandle? OpenDisk(int number)
    {
        // 存取權限 0：只做查詢，不需要讀寫權限、不會影響磁碟
        var handle = CreateFile($@"\\.\PhysicalDrive{number}", 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            handle.Dispose();
            return null;
        }

        return handle;
    }

    private static byte[]? QueryProperty(SafeFileHandle handle, int propertyId, int outputSize)
    {
        var query = new byte[12];
        BitConverter.GetBytes(propertyId).CopyTo(query, 0); // QueryType 0 = PropertyStandardQuery
        var output = new byte[outputSize];
        return DeviceIoControl(handle, IoctlStorageQueryProperty, query, query.Length, output, output.Length, out var returned, IntPtr.Zero) && returned > 0
            ? output
            : null;
    }

    /// <summary>NVMe SMART／Health 記錄頁（0x02，512 位元組）。</summary>
    private static byte[]? ReadHealth(SafeFileHandle handle)
    {
        var buffer = new byte[HealthDataOffset + HealthLogSize];
        BitConverter.GetBytes(StorageDeviceProtocolSpecificProperty).CopyTo(buffer, 0);
        BitConverter.GetBytes(0).CopyTo(buffer, 4);                         // PropertyStandardQuery
        BitConverter.GetBytes(ProtocolTypeNvme).CopyTo(buffer, 8);          // STORAGE_PROTOCOL_SPECIFIC_DATA 從這裡開始
        BitConverter.GetBytes(NvmeDataTypeLogPage).CopyTo(buffer, 12);
        BitConverter.GetBytes(NvmeLogPageHealthInfo).CopyTo(buffer, 16);   // ProtocolDataRequestValue：記錄頁編號
        BitConverter.GetBytes(0).CopyTo(buffer, 20);                        // ProtocolDataRequestSubValue：記錄頁位移（低 32 位元）
        BitConverter.GetBytes(40).CopyTo(buffer, 24);                       // ProtocolDataOffset（相對於 STORAGE_PROTOCOL_SPECIFIC_DATA）
        BitConverter.GetBytes(HealthLogSize).CopyTo(buffer, 28);            // ProtocolDataLength
        if (!DeviceIoControl(handle, IoctlStorageQueryProperty, buffer, buffer.Length, buffer, buffer.Length, out var returned, IntPtr.Zero)
            || returned < HealthDataOffset + 6)
        {
            return null;
        }

        var log = new byte[HealthLogSize];
        Buffer.BlockCopy(buffer, HealthDataOffset, log, 0, HealthLogSize);
        return BitConverter.ToUInt16(log, 1) == 0 ? null : log;
    }

    private static PerfSample? ReadPerformance(SafeFileHandle handle)
    {
        var output = new byte[88];
        if (!DeviceIoControl(handle, IoctlDiskPerformance, null, 0, output, output.Length, out var returned, IntPtr.Zero) || returned < 64)
        {
            return null;
        }

        return new PerfSample(
            BitConverter.ToInt64(output, 0),
            BitConverter.ToInt64(output, 8),
            BitConverter.ToInt64(output, 32),
            BitConverter.ToInt64(output, 56));
    }

    /// <summary>各磁碟上的磁碟區已用／總容量（位元組），以有磁碟機代號的固定磁碟區計算。</summary>
    private static Dictionary<int, (double Used, double Total)> ReadVolumeSpace()
    {
        var result = new Dictionary<int, (double Used, double Total)>();
        foreach (var drive in DriveInfo.GetDrives())
        {
            try
            {
                if (drive.DriveType != DriveType.Fixed || !drive.IsReady)
                {
                    continue;
                }

                using var volume = CreateFile($@"\\.\{drive.Name.TrimEnd('\\')}", 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
                if (volume.IsInvalid)
                {
                    continue;
                }

                var output = new byte[8 + (24 * 4)];
                if (!DeviceIoControl(volume, IoctlVolumeGetDiskExtents, null, 0, output, output.Length, out var returned, IntPtr.Zero) || returned < 32)
                {
                    continue;
                }

                // 跨多個磁碟的磁碟區（少見）算在第一個磁碟
                var diskNumber = BitConverter.ToInt32(output, 8);
                var total = (double)drive.TotalSize;
                var used = total - drive.TotalFreeSpace;
                var previous = result.GetValueOrDefault(diskNumber);
                result[diskNumber] = (previous.Used + used, previous.Total + total);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        return result;
    }

    private static string AsciiAt(byte[] buffer, int offset)
    {
        if (offset <= 0 || offset >= buffer.Length)
        {
            return string.Empty;
        }

        var end = Array.IndexOf(buffer, (byte)0, offset);
        if (end < 0)
        {
            end = buffer.Length;
        }

        return Encoding.ASCII.GetString(buffer, offset, end - offset).Trim();
    }

    /// <summary>
    /// 要列出的匯流排（STORAGE_BUS_TYPE）：內接磁碟 1 SCSI、3 ATA、8 RAID、10 SAS、11 SATA、17 NVMe、18 SCM，
    /// 以及 7 USB 外接磁碟。虛擬磁碟（14、15）、儲存空間（16）等不是實體磁碟，不列。
    /// </summary>
    internal static bool IsListedBus(int bus) => bus is 1 or 3 or 7 or 8 or 10 or 11 or 17 or 18;

    internal static string BusName(int bus) => bus switch
    {
        1 => "SCSI",
        3 => "ATA",
        7 => "USB",
        8 => "RAID",
        10 => "SAS",
        11 => "SATA",
        18 => "SCM",
        _ => $"匯流排 {bus}",
    };

    public void Dispose()
    {
        _display?.Dispose();
        _display = null;
    }

    private readonly record struct PerfSample(long BytesRead, long BytesWritten, long IdleTime, long QueryTime);

    private sealed class Disk
    {
        public Disk(int number, string model, bool isNvme, Device device)
        {
            Number = number;
            Model = model;
            IsNvme = isNvme;
            Device = device;
        }

        public int Number { get; }

        public string Model { get; }

        public bool IsNvme { get; }

        public Device Device { get; }

        public Sensor? Composite { get; set; }

        public Sensor?[] Extra { get; } = new Sensor?[8];

        public Sensor? Life { get; set; }

        public Sensor? Spare { get; set; }

        public Sensor? DataRead { get; set; }

        public Sensor? DataWritten { get; set; }

        public Sensor? PowerOnHours { get; set; }

        public Sensor? UnsafeShutdowns { get; set; }

        public Sensor? MediaErrors { get; set; }

        public Sensor? Activity { get; set; }

        public Sensor? ReadRate { get; set; }

        public Sensor? WriteRate { get; set; }

        public Sensor? UsedSpace { get; set; }

        public double? UsedPercent { get; set; }

        /// <summary>磁碟回報的固定門檻（WCTEMP、CCTEMP）。</summary>
        public List<(Sensor Sensor, double Value)> Thresholds { get; } = new();

        public int? WarningTemperature { get; set; }

        public int? CriticalTemperature { get; set; }

        public byte CriticalWarning { get; set; }

        public PerfSample? LastPerf { get; set; }

        public DateTime LastHealth { get; set; } = DateTime.MinValue;

        public int Failures { get; set; }
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint code, byte[]? input, int inputSize, byte[]? output, int outputSize, out int returned, IntPtr overlapped);
}
