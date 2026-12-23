using System.Collections.Concurrent;
using FanCenter.Core.Diagnostics;
using FanCenter.Core.Hardware.Windows;
using FanCenter.Core.Model;
using LibreHardwareMonitor.Hardware;

namespace FanCenter.Core.Hardware.Lhm;

/// <summary>
/// 透過 LibreHardwareMonitorLib 取得 CPU／GPU／主機板 Super I/O／記憶體模組等感測器，
/// 以及 GPU 與主機板的風扇控制（IControl）。
/// <para>
/// 儲存裝置不經 LHM（它的 DiskInfoToolkit 列舉磁碟時偶爾會讓整個行程當掉），改由 <see cref="NvmeStorageProvider"/> 讀取。
/// 記憶體模組（DIMM／SODIMM 的 SPD 溫度）由 LHM 在背景偵測，可能在啟動幾秒後才出現，到時再於控制執行緒上加入。
/// </para>
/// </summary>
public sealed class LhmProvider : IHardwareProvider, IProviderBreakdown
{
    private readonly ILogSink _log;
    private readonly bool _watchDisplay;
    private readonly List<Binding> _bindings = new();
    private readonly ConcurrentQueue<IHardware> _added = new();
    private readonly HashSet<IHardware> _bound = new();
    private readonly Dictionary<string, int> _ordinals = new();
    private Computer? _computer;
    private HardwareRegistry? _registry;
    private DisplayStateMonitor? _display;
    private IReadOnlyDictionary<Guid, string>? _physicalNics;
    private bool _displayOff;
    private bool _pollAllNext;
    private string _status = "尚未啟動";

    /// <param name="watchDisplay">螢幕關閉時降低只供顯示元件的讀取頻率（常駐程式使用；一次性的命令列量測不需要）。</param>
    public LhmProvider(ILogSink log, bool watchDisplay = true)
    {
        _log = log;
        _watchDisplay = watchDisplay;
    }

    public string Name => "LibreHardwareMonitor";

    public string Status => _status;

    public bool IsActive => _computer is not null;

    public void Open(HardwareRegistry registry)
    {
        _registry = registry;
        var computer = new Computer
        {
            IsCpuEnabled = true,
            IsGpuEnabled = true,
            IsMotherboardEnabled = true,
            IsControllerEnabled = true,
            IsStorageEnabled = false,
            IsPsuEnabled = true,
            IsMemoryEnabled = true,
            IsNetworkEnabled = true,
            IsBatteryEnabled = true,
        };

        // 記憶體模組可能由 LHM 的背景工作在幾秒後才加入：事件在別的執行緒觸發，只排入佇列，由 Update 在控制執行緒處理
        computer.HardwareAdded += hw => _added.Enqueue(hw);
        computer.Open();
        _computer = computer;

        // LHM 的部分感測器要更新過才會「啟用」，先更新兩次再建立對應
        for (var i = 0; i < 2; i++)
        {
            foreach (var hw in computer.Hardware)
            {
                UpdateTree(hw);
            }
        }

        // LHM 會列出所有網路介面（含 QoS／WFP 篩選器、Wi-Fi Direct 等虛擬介面），只顯示實體網路卡
        _physicalNics = PhysicalNetworkAdapters.Query(_log);
        foreach (var hw in computer.Hardware)
        {
            BindTop(hw, registry);
        }

        Update(DateTime.UtcNow);
        _status = BuildStatus();

        // 沒有 PawnIO 驅動時 LHM 讀不到 CPU 內部暫存器（溫度、功耗）：在來源狀態說明，而不是每次都發警示
        var cpus = _bindings.Where(b => b.Hardware.HardwareType == HardwareType.Cpu).ToList();
        if (cpus.Count > 0 && !cpus.Any(b => b.Sensors.Any(p => p.Dst.Kind == SensorKind.Temperature && p.Dst.Value is not null)))
        {
            _status += "；讀不到 CPU 溫度（通常是未安裝 PawnIO 驅動，可在下方安裝），CPU 溫度改用筆電 EC 等其他來源";
        }

        if (_watchDisplay)
        {
            _display = new DisplayStateMonitor();
        }
    }

    private string BuildStatus()
    {
        var sensorCount = _bindings.Sum(b => b.Sensors.Count);
        var fanCount = _bindings.Sum(b => b.Device.Fans.Count(f => f is LhmFanChannel));
        var dimms = _bindings.Count(b => b.Sensors.Any(p => p.Dst.Role == SensorRole.MemoryModuleTemperature));
        return $"{_bindings.Count} 個硬體元件、{sensorCount} 個感測器、{fanCount} 個可控風扇"
               + (dimms > 0 ? $"、{dimms} 條記憶體模組有溫度感測器" : string.Empty);
    }

    private static void UpdateTree(IHardware hw)
    {
        hw.Update();
        foreach (var sub in hw.SubHardware)
        {
            UpdateTree(sub);
        }
    }

    private bool BindTop(IHardware hw, HardwareRegistry registry)
    {
        if (!ShouldBind(hw) || !_bound.Add(hw))
        {
            return false;
        }

        Bind(hw, null, registry);
        return true;
    }

    /// <summary>處理 LHM 在背景加入的硬體（例如稍後才偵測到的記憶體模組）。</summary>
    private void BindAdded()
    {
        if (_registry is null || _added.IsEmpty)
        {
            return;
        }

        var any = false;
        var nicsRefreshed = false;
        while (_added.TryDequeue(out var hw))
        {
            if (_bound.Contains(hw))
            {
                continue;
            }

            // 執行中才出現的網路介面（例如插上 USB 網卡）不在啟動時的實體網卡清單裡：每批最多重新查詢一次
            if (hw.HardwareType == HardwareType.Network && !nicsRefreshed
                && NicGuid(hw.Identifier.ToString()) is Guid guid && _physicalNics?.ContainsKey(guid) != true)
            {
                nicsRefreshed = true;
                _physicalNics = PhysicalNetworkAdapters.Query(_log) ?? _physicalNics;
            }

            if (!ShouldBind(hw))
            {
                continue;
            }

            try
            {
                UpdateTree(hw);
                UpdateTree(hw);
                if (BindTop(hw, _registry))
                {
                    any = true;
                    _log.Info($"[{Name}] 偵測到新的硬體：{hw.Name}（{hw.HardwareType}）");
                }
            }
            catch (Exception ex)
            {
                _log.Warn($"[{Name}] 加入 {hw.Name} 失敗", ex);
            }
        }

        if (any)
        {
            _status = BuildStatus();
        }
    }

    private void Bind(IHardware hw, Device? parentDevice, HardwareRegistry registry)
    {
        var device = parentDevice ?? CreateDevice(hw, registry, _ordinals);
        var scope = parentDevice is null ? string.Empty : DeviceKeys.Slug(hw.Name) + "/";
        var binding = new Binding(hw, device, scope);
        _bindings.Add(binding);
        BindSensors(binding);

        foreach (var sub in hw.SubHardware)
        {
            Bind(sub, device, registry);
        }
    }

    private void BindSensors(Binding binding)
    {
        var hw = binding.Hardware;
        var device = binding.Device;
        foreach (var s in hw.Sensors)
        {
            if (binding.Known.Contains(s) || !ShouldInclude(s, hw.HardwareType))
            {
                continue;
            }

            binding.Known.Add(s);

            // LHM 偶爾讓同類型的兩個感測器共用索引（例如 NVIDIA 的「GPU Bus」與「GPU Memory」負載）：後者加上名稱區分
            var id = UniqueSensorId(device, $"{device.Id}/{binding.Scope}{s.SensorType.ToString().ToLowerInvariant()}/{s.Index}", s.Name);
            var sensor = new Sensor(id, s.Name, MapKind(s.SensorType), device, Name)
            {
                CustomUnit = s.SensorType == SensorType.SmallData ? "MB" : null,
            };
            Classify(sensor, s, hw.HardwareType);
            device.Sensors.Add(sensor);
            binding.Sensors.Add((s, sensor));
        }

        // 風扇控制通道：每個帶有 IControl 的 Control 感測器
        foreach (var (src, dutySensor) in binding.Sensors.Where(p => p.Src.SensorType == SensorType.Control && p.Src.Control is not null).ToList())
        {
            var id = $"{device.Id}/fan/{binding.Scope}{src.Index}";
            if (device.Fans.Any(f => f.Id == id))
            {
                continue;
            }

            var rpmSensor = FindPairedFan(binding, src);
            device.Fans.Add(new LhmFanChannel(id, src.Name, device, src.Control!, rpmSensor, dutySensor));
        }

        _registry?.MarkChanged();
    }

    /// <summary>
    /// LHM 的索引只在同一種類、同一元件內大致唯一，偶爾會重複（例如 NVIDIA 的「GPU Bus」與「GPU Memory」負載都是 #3）。
    /// 先綁定的沿用原本的識別碼（設定檔已參照的不變），後來重複的加上名稱區分，連名稱都相同時再加序號。
    /// </summary>
    internal static string UniqueSensorId(Device device, string id, string name)
    {
        if (!device.Sensors.Any(x => string.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase)))
        {
            return id;
        }

        var baseId = $"{id}-{DeviceKeys.Slug(name)}";
        var candidate = baseId;
        for (var n = 2; device.Sensors.Any(x => string.Equals(x.Id, candidate, StringComparison.OrdinalIgnoreCase)); n++)
        {
            candidate = $"{baseId}-{n}";
        }

        return candidate;
    }

    /// <summary>
    /// 只綁定有意義的元件：虛擬記憶體（分頁檔）不列；網路只列實體網路卡（查不到清單時整類不列，避免出現數十個虛擬介面）。
    /// </summary>
    private bool ShouldBind(IHardware hw) => hw.HardwareType switch
    {
        HardwareType.Memory => !string.Equals(hw.Identifier.ToString(), "/vram", StringComparison.OrdinalIgnoreCase),
        HardwareType.Network => NicGuid(hw.Identifier.ToString()) is Guid guid && _physicalNics?.ContainsKey(guid) == true,
        _ => true,
    };

    /// <summary>LHM 網路元件識別碼（例如 <c>/nic/%7BF7C46F12-…%7D</c>）裡的介面 GUID。</summary>
    internal static Guid? NicGuid(string identifier)
    {
        var text = Uri.UnescapeDataString(identifier);
        var open = text.IndexOf('{');
        var close = open < 0 ? -1 : text.IndexOf('}', open);
        return close > open && Guid.TryParse(text.AsSpan(open, close - open + 1), out var guid) ? guid : null;
    }

    private static Sensor? FindPairedFan(Binding binding, ISensor control)
    {
        var fans = binding.Sensors.Where(p => p.Src.SensorType == SensorType.Fan).ToList();
        var byIndex = fans.FirstOrDefault(p => p.Src.Index == control.Index && string.Equals(p.Src.Name, control.Name, StringComparison.OrdinalIgnoreCase));
        if (byIndex.Dst is not null)
        {
            return byIndex.Dst;
        }

        var byName = fans.FirstOrDefault(p => string.Equals(p.Src.Name, control.Name, StringComparison.OrdinalIgnoreCase));
        if (byName.Dst is not null)
        {
            return byName.Dst;
        }

        return fans.FirstOrDefault(p => p.Src.Index == control.Index).Dst;
    }

    private Device CreateDevice(IHardware hw, HardwareRegistry registry, Dictionary<string, int> ordinals)
    {
        var slug = DeviceKeys.Slug(hw.Name);
        switch (hw.HardwareType)
        {
            case HardwareType.Cpu:
            {
                var ordinal = DeviceKeys.NextOrdinal(ordinals, "cpu:" + slug);
                return registry.GetOrAdd(DeviceKeys.Cpu(hw.Name, ordinal), hw.Name, DeviceKind.Cpu);
            }

            case HardwareType.GpuNvidia:
            case HardwareType.GpuAmd:
            case HardwareType.GpuIntel:
            {
                var ordinal = DeviceKeys.NextOrdinal(ordinals, "gpu:" + slug);
                var device = registry.GetOrAdd(DeviceKeys.Gpu(hw.Name, ordinal), hw.Name, DeviceKind.Gpu);
                device.Detail ??= hw.HardwareType switch
                {
                    HardwareType.GpuNvidia => "NVIDIA",
                    HardwareType.GpuAmd => "AMD",
                    _ => "Intel",
                };
                return device;
            }

            case HardwareType.Motherboard:
                return registry.GetOrAdd("mb:" + slug, hw.Name, DeviceKind.Motherboard);

            case HardwareType.Storage:
            {
                var ordinal = DeviceKeys.NextOrdinal(ordinals, "storage:" + slug);
                return registry.GetOrAdd($"storage:{slug}#{ordinal}", hw.Name, DeviceKind.Storage);
            }

            case HardwareType.Cooler:
            {
                var ordinal = DeviceKeys.NextOrdinal(ordinals, "cooler:" + slug);
                return registry.GetOrAdd($"cooler:{slug}#{ordinal}", hw.Name, DeviceKind.Cooler);
            }

            case HardwareType.Psu:
                return registry.GetOrAdd("psu:" + slug, hw.Name, DeviceKind.Psu);

            case HardwareType.Memory:
                return registry.GetOrAdd("memory:" + slug, hw.Name == "Total Memory" ? "系統記憶體" : hw.Name, DeviceKind.Memory);

            case HardwareType.Battery:
            {
                var ordinal = DeviceKeys.NextOrdinal(ordinals, "battery");
                var device = registry.GetOrAdd($"battery:{ordinal}", ordinal == 0 ? "電池" : $"電池 {ordinal + 1}", DeviceKind.Battery);
                device.Detail ??= hw.Name;
                return device;
            }

            case HardwareType.Network when NicGuid(hw.Identifier.ToString()) is Guid guid:
            {
                // 以介面 GUID 當識別碼：連線名稱（「乙太網路」「Wi-Fi」）是在地化、可改名的
                var device = registry.GetOrAdd($"network:{guid:D}", hw.Name, DeviceKind.Network);
                device.Detail ??= _physicalNics?.GetValueOrDefault(guid);
                return device;
            }

            default:
            {
                var ordinal = DeviceKeys.NextOrdinal(ordinals, "other:" + slug);
                return registry.GetOrAdd($"other:{slug}#{ordinal}", hw.Name, DeviceKind.Other);
            }
        }
    }

    private static bool ShouldInclude(ISensor s, HardwareType hwType)
    {
        switch (s.SensorType)
        {
            case SensorType.Throughput when hwType != HardwareType.Network:
            case SensorType.Factor:
                return false;
            case SensorType.SmallData or SensorType.Load when hwType == HardwareType.GpuNvidia && IsNvidiaMemoryTotal(s.Name):
                // 多張 NVIDIA 卡時 LHM 給的顯示記憶體總量／已用／可用全部是第一張卡的數值，改由 NVML 依 PCI 位址讀取
                return false;
            case SensorType.Load when s.Name.StartsWith("D3D", StringComparison.OrdinalIgnoreCase):
                return false;
            case SensorType.Temperature when s.Name.Contains("Distance to TjMax", StringComparison.OrdinalIgnoreCase):
                return false;
            case SensorType.Data or SensorType.SmallData when hwType == HardwareType.Storage:
                return false;

            // 記憶體模組 SPD 的固定設定值（解析度、下限）不是讀數，只留真正的溫度與上限
            case SensorType.Temperature when hwType == HardwareType.Memory
                                             && (s.Name.Contains("Resolution", StringComparison.OrdinalIgnoreCase)
                                                 || s.Name.Contains("Low Limit", StringComparison.OrdinalIgnoreCase)):
                return false;
        }

        var typeName = s.SensorType.ToString();
        return typeName is not ("TimeSpan" or "Timing");
    }

    /// <summary>LHM 的 NVIDIA 顯示記憶體容量感測器（「GPU Memory Free／Used／Total」與「GPU Memory」使用率）。</summary>
    internal static bool IsNvidiaMemoryTotal(string name) =>
        name.Trim().ToLowerInvariant() is "gpu memory" or "gpu memory free" or "gpu memory used" or "gpu memory total";

    /// <summary>
    /// 顯示卡記憶體用量感測器的角色。專用記憶體只認驅動回報的「GPU Memory Used／Total」
    /// （AMD 內顯就是 BIOS 劃出的 UMA 區；NVIDIA 的這組在多卡時不可靠，已排除並改用 NVML）。
    /// D3D 統計的專用記憶體不給角色：一張卡只留一個來源，桌面程式與狀態網頁才會取到同一組數值。
    /// 共用記憶體（從系統記憶體借用）只有 D3D 統計。
    /// </summary>
    internal static (SensorRole Role, int Priority)? GpuMemoryRole(string name) => name.Trim().ToLowerInvariant() switch
    {
        "gpu memory used" => (SensorRole.GpuMemoryUsed, 2),
        "gpu memory total" => (SensorRole.GpuMemoryTotal, 2),
        "d3d shared memory used" => (SensorRole.GpuSharedMemoryUsed, 1),
        "d3d shared memory total" => (SensorRole.GpuSharedMemoryTotal, 1),
        _ => null,
    };

    private static SensorKind MapKind(SensorType type)
    {
        switch (type)
        {
            case SensorType.Voltage: return SensorKind.Voltage;
            case SensorType.Current: return SensorKind.Current;
            case SensorType.Power: return SensorKind.Power;
            case SensorType.Clock: return SensorKind.Clock;
            case SensorType.Temperature: return SensorKind.Temperature;
            case SensorType.Load: return SensorKind.Load;
            case SensorType.Fan: return SensorKind.Fan;
            case SensorType.Control: return SensorKind.Control;
            case SensorType.Level: return SensorKind.Level;
            case SensorType.Data: return SensorKind.Data;
            case SensorType.SmallData: return SensorKind.Data;
            case SensorType.Energy: return SensorKind.Energy;
            case SensorType.Throughput: return SensorKind.Throughput;
        }

        return type.ToString() == "Frequency" ? SensorKind.Clock : SensorKind.Other;
    }

    /// <summary>依名稱判定感測器的語意角色。</summary>
    internal static void Classify(Sensor sensor, ISensor s, HardwareType hwType)
    {
        var n = s.Name.Trim().ToLowerInvariant();
        switch (hwType)
        {
            case HardwareType.Cpu:
                if (s.SensorType == SensorType.Temperature)
                {
                    if (n == "cpu package" || n.Contains("tctl") || n.Contains("tdie"))
                    {
                        Set(SensorRole.CpuTemperature, 1);
                    }
                    else if (n == "core max")
                    {
                        Set(SensorRole.CpuTemperature, 2);
                    }
                    else if (n == "core average")
                    {
                        Set(SensorRole.CpuTemperature, 4);
                    }
                    else if (n.StartsWith("cpu core", StringComparison.Ordinal))
                    {
                        Set(SensorRole.CpuTemperature, 5);
                    }
                }
                else if (s.SensorType == SensorType.Power && n == "cpu package")
                {
                    Set(SensorRole.CpuPower, 2);
                }
                else if (s.SensorType == SensorType.Load && n == "cpu total")
                {
                    Set(SensorRole.CpuLoad, 1);
                }

                break;

            case HardwareType.GpuNvidia:
            case HardwareType.GpuAmd:
            case HardwareType.GpuIntel:
                if (s.SensorType == SensorType.Temperature)
                {
                    if (n.Contains("hot spot") || n.Contains("hotspot"))
                    {
                        Set(SensorRole.GpuHotSpotTemperature, 1);
                    }
                    else if (n.Contains("memory"))
                    {
                        Set(SensorRole.GpuMemoryTemperature, n.Contains("junction") ? 1 : 2);
                    }
                    else if (n is "gpu core" or "gpu temperature" or "gpu")
                    {
                        Set(SensorRole.GpuCoreTemperature, 1);
                    }
                }
                else if (s.SensorType == SensorType.Power)
                {
                    if (n is "gpu package" or "gpu power" or "gpu board power" or "gpu total" or "gpu core")
                    {
                        Set(SensorRole.GpuPower, n == "gpu package" ? 2 : 3);
                    }
                }
                else if (s.SensorType == SensorType.Load)
                {
                    if (n == "gpu core")
                    {
                        Set(SensorRole.GpuLoad, 1);
                    }
                    else if (n == "gpu memory controller")
                    {
                        Set(SensorRole.GpuMemoryControllerLoad, 1);
                    }
                }
                else if (s.SensorType == SensorType.SmallData && GpuMemoryRole(n) is { } memory)
                {
                    Set(memory.Role, memory.Priority);
                }

                break;

            case HardwareType.Storage:
                if (s.SensorType == SensorType.Temperature && (n.Contains("composite") || n == "temperature"))
                {
                    Set(SensorRole.StorageTemperature, 1);
                }

                break;

            case HardwareType.Memory:
                // DIMM／SODIMM 的 SPD 溫度感測器（LHM 命名為「DIMM #n」）；其餘是 SPD 裡的固定門檻
                if (s.SensorType == SensorType.Temperature && n.StartsWith("dimm", StringComparison.Ordinal))
                {
                    Set(SensorRole.MemoryModuleTemperature, 1);
                }

                break;

            case HardwareType.Motherboard:
            case HardwareType.SuperIO:
            case HardwareType.EmbeddedController:
                if (s.SensorType == SensorType.Temperature && (n.Contains("system") || n.Contains("motherboard") || n.Contains("ambient")))
                {
                    Set(SensorRole.SystemTemperature, 1);
                }

                break;
        }

        void Set(SensorRole role, int priority)
        {
            sensor.Role = role;
            sensor.RolePriority = priority;
        }
    }

    private static double? Sanitize(ISensor src, Sensor dst)
    {
        if (src.Value is not float f)
        {
            return null;
        }

        double v = f;
        switch (dst.Kind)
        {
            case SensorKind.Temperature when v <= 0 || v >= 150:
                return null;
            case SensorKind.Power when dst.Role == SensorRole.CpuPower && v <= 0.01:
                // 沒有 Ring0 驅動（PawnIO）時 LHM 會回報 0 W
                return null;
            case SensorKind.Power when dst.Device.Kind == DeviceKind.Battery:
                // 電池充放電功率可能以負值表示放電
                return Math.Abs(v) > 3000 ? null : v;
            case SensorKind.Power when v < 0 || v > 3000:
                return null;
            case SensorKind.Fan when v < 0 || v > 30000:
                return null;
            case SensorKind.Throughput:
                // LHM 以 bytes/s 回報
                return v < 0 ? null : v / 1024;
        }

        return v;
    }

    /// <summary>
    /// 單次讀取平均超過此值、且本身沒有可控風扇的元件，降低輪詢頻率（每 2–3 個週期一次）。
    /// 筆電獨顯經由 NVAPI 讀取常要 0.5 秒以上，每週期都讀會讓整個控制週期被拖慢，
    /// 也會一直喚醒獨顯；延後一兩秒更新仍在控溫的新鮮期限（至少 5 秒）內。
    /// 有可控風扇的元件一律每週期讀取，所有讀寫都留在控制執行緒（NVAPI 不保證可多執行緒並行）。
    /// </summary>
    private const double SlowBindingMilliseconds = 200;

    private const int MaxPollDivisor = 3;

    /// <summary>
    /// 螢幕關閉時，沒有可控風扇、也沒被控制使用的元件（例如內顯）多久讀一次。
    /// 螢幕關閉後內顯會進入深度省電，每次讀取都要先喚醒它（實測一次約 0.3 秒、偶爾卡住數秒）。
    /// </summary>
    internal static readonly TimeSpan DisplayOffInterval = TimeSpan.FromSeconds(10);

    /// <summary>單次讀取超過此值就記錄是哪個元件，方便日後排查卡頓。</summary>
    private const double SlowReadMilliseconds = 1000;

    private static readonly TimeSpan SlowReadReportInterval = TimeSpan.FromMinutes(10);

    private long _updateCount;

    /// <summary>
    /// 這個週期是否讀取某個元件。控溫需要的元件（有可控風扇或被控制使用）螢幕關閉時也照常讀取；
    /// 慢速元件依 <paramref name="divisor"/> 每幾個週期讀一次，<paramref name="phase"/> 讓多個慢速元件錯開。
    /// </summary>
    internal static bool IsDue(bool displayOff, bool essential, int divisor, long phase, DateTime lastPolled, DateTime now) =>
        displayOff && !essential
            ? now - lastPolled >= DisplayOffInterval
            : divisor <= 1 || phase % divisor == 0;

    public void Update(DateTime nowUtc)
    {
        if (_computer is null)
        {
            return;
        }

        BindAdded();
        TrackDisplay();
        var pollAll = _pollAllNext;
        _pollAllNext = false;
        _updateCount++;
        for (var i = 0; i < _bindings.Count; i++)
        {
            var binding = _bindings[i];
            if (!binding.Device.PollingEnabled || binding.Device.PollPaused)
            {
                continue;
            }

            var essential = binding.HasControls || binding.UsedByControl;
            if (!pollAll && !IsDue(_displayOff, essential, binding.PollDivisor, _updateCount + i, binding.LastPolled, nowUtc))
            {
                continue;
            }

            ClearProtective(binding);
            var started = System.Diagnostics.Stopwatch.GetTimestamp();
            if (!TryUpdate(binding, nowUtc))
            {
                continue;
            }

            var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            binding.LastPolled = nowUtc;
            binding.Record(elapsed);
            ReportSlowRead(binding, elapsed, nowUtc);
            AdjustPollRate(binding);
            if (binding.Hardware.Sensors.Length != binding.LastSensorCount)
            {
                // LHM 會在執行期間動態啟用感測器
                binding.LastSensorCount = binding.Hardware.Sensors.Length;
                BindSensors(binding);
            }

            foreach (var (src, dst) in binding.Sensors)
            {
                var value = Sanitize(src, dst);
                if (value is null && IsProtective(dst))
                {
                    continue; // 這次沒讀到：保留上一次的值與時間，過了新鮮時限自然失效
                }

                dst.SetValue(value, nowUtc);
            }
        }
    }

    /// <summary>過熱保護用的溫度（有硬體極限的角色）。</summary>
    private static bool IsProtective(Sensor sensor) => double.IsFinite(Control.SmartTuningTable.HardLimit(sensor.Role));

    /// <summary>
    /// LHM 讀取失敗時會保留上一次的值，看起來和剛讀到的一模一樣（SMBus 讀不到記憶體溫度、NVAPI 讀不到熱點都是如此），
    /// 風扇就一直照著失敗前的溫度轉。過熱保護用的溫度在每次讀取前先清空，讀完仍是空的就是真的沒讀到。
    /// </summary>
    private void ClearProtective(Binding binding)
    {
        foreach (var (src, dst) in binding.Sensors)
        {
            if (!IsProtective(dst))
            {
                continue;
            }

            var type = src.GetType();
            if (!_valueSetters.TryGetValue(type, out var property))
            {
                // ISensor.Value 只能讀，實作類別（internal）才有 setter
                property = type.GetProperty(nameof(ISensor.Value)) is { CanWrite: true } writable ? writable : null;
                _valueSetters[type] = property;
            }

            property?.SetValue(src, null);
        }
    }

    private readonly Dictionary<Type, System.Reflection.PropertyInfo?> _valueSetters = new();

    /// <summary>
    /// 讀取一個元件。只供顯示的元件（網路、電池）讀取失敗時只略過它，不中斷這個週期其他元件的更新
    /// （例如網路卡被移除或停用時），數值隨後自然過期；其他元件的錯誤照常往上回報。
    /// </summary>
    private bool TryUpdate(Binding binding, DateTime nowUtc)
    {
        if (!binding.DisplayOnly)
        {
            binding.Hardware.Update();
            return true;
        }

        try
        {
            binding.Hardware.Update();
            return true;
        }
        catch (Exception ex)
        {
            if (nowUtc - binding.LastSlowReport >= SlowReadReportInterval)
            {
                binding.LastSlowReport = nowUtc;
                _log.Warn($"[{Name}] 讀取 {binding.Device.Name}（{binding.Hardware.HardwareType}）失敗：{ex.Message}");
            }

            return false;
        }
    }

    private void TrackDisplay()
    {
        var off = _display?.IsOff == true;
        if (off == _displayOff)
        {
            return;
        }

        _displayOff = off;
        if (off)
        {
            _log.Info($"[{Name}] 螢幕已關閉：只供顯示的元件改為每 {DisplayOffInterval.TotalSeconds:0} 秒讀取一次（控溫用到的元件照常每週期讀取）");
        }
        else
        {
            _pollAllNext = true; // 螢幕一亮就補讀所有元件，畫面不會停在舊數值
            _log.Info($"[{Name}] 螢幕已開啟：恢復正常讀取");
        }
    }

    private void ReportSlowRead(Binding binding, double elapsed, DateTime nowUtc)
    {
        if (elapsed < SlowReadMilliseconds)
        {
            return;
        }

        binding.SlowReads++;
        if (nowUtc - binding.LastSlowReport < SlowReadReportInterval)
        {
            return;
        }

        var display = _display?.State switch
        {
            DisplayPowerState.Off => "螢幕關閉",
            DisplayPowerState.Dimmed => "螢幕變暗",
            DisplayPowerState.On => "螢幕開啟",
            _ => "螢幕狀態未知",
        };
        var count = binding.SlowReads > 1 ? $"，過去 {SlowReadReportInterval.TotalMinutes:0} 分鐘內共 {binding.SlowReads} 次超過 {SlowReadMilliseconds / 1000:0} 秒" : string.Empty;
        _log.Warn($"[{Name}] {binding.Device.Name}（{binding.Hardware.HardwareType}）單次讀取 {elapsed:0} ms（{display}{count}）");
        binding.LastSlowReport = nowUtc;
        binding.SlowReads = 0;
    }

    private void AdjustPollRate(Binding binding)
    {
        // 只有帶可控風扇的元件強制每週期讀取；被控溫引用但很慢的元件（例如筆電獨顯）延後一兩秒仍在新鮮期限內
        var divisor = binding.HasControls || binding.Samples < 3
            ? 1
            : Math.Clamp((int)Math.Ceiling(binding.AverageMs / SlowBindingMilliseconds), 1, MaxPollDivisor);
        if (divisor == binding.PollDivisor)
        {
            return;
        }

        binding.PollDivisor = divisor;
        if (divisor > 1 && !binding.SlowLogged)
        {
            binding.SlowLogged = true;
            _log.Info($"[{Name}] {binding.Device.Name} 每次讀取約 {binding.AverageMs:0} ms，改為每 {divisor} 個週期更新一次（此元件沒有可控風扇；資料仍在控溫的新鮮期限內）");
        }
    }

    public void Dispose()
    {
        _display?.Dispose();
        _display = null;
        try
        {
            _computer?.Close();
        }
        catch (Exception ex)
        {
            _log.Warn("關閉 LibreHardwareMonitor 時發生錯誤", ex);
        }

        _computer = null;
    }

    private sealed class Binding
    {
        public Binding(IHardware hardware, Device device, string scope)
        {
            Hardware = hardware;
            Device = device;
            Scope = scope;
            LastSensorCount = hardware.Sensors.Length;
        }

        public IHardware Hardware { get; }

        public Device Device { get; }

        public string Scope { get; }

        /// <summary>只供顯示、與控溫無關的元件（網路、電池）。</summary>
        public bool DisplayOnly => Hardware.HardwareType is HardwareType.Network or HardwareType.Battery;

        public int LastSensorCount { get; set; }

        public HashSet<ISensor> Known { get; } = new();

        public List<(ISensor Src, Sensor Dst)> Sensors { get; } = new();

        /// <summary>元件本身帶有可控風扇（IControl）：一律每週期讀取。</summary>
        public bool HasControls => Sensors.Any(p => p.Src.SensorType == SensorType.Control && p.Src.Control is not null);

        /// <summary>
        /// 這個元件讀到的感測器有被控制使用。只看自己的感測器：例如 CPU 風扇用 EC 溫度與 RAPL 功耗控制時，
        /// LHM 的 CPU 元件（有 PawnIO 時每次讀取約 0.3 秒）螢幕關閉後仍可降低頻率。
        /// </summary>
        public bool UsedByControl => Sensors.Any(p => p.Dst.UsedByControl);

        public DateTime LastPolled { get; set; } = DateTime.MinValue;

        public int SlowReads { get; set; }

        public DateTime LastSlowReport { get; set; } = DateTime.MinValue;

        public int Samples { get; private set; }

        /// <summary>每幾個週期讀取一次（1＝每週期）。</summary>
        public int PollDivisor { get; set; } = 1;

        public bool SlowLogged { get; set; }

        public double AverageMs { get; private set; }

        public double MaxMs { get; private set; }

        public void Record(double ms)
        {
            Samples++;
            AverageMs = Samples == 1 ? ms : (AverageMs * 0.9) + (ms * 0.1);
            MaxMs = Math.Max(MaxMs, ms);
        }
    }

    public IReadOnlyList<(string Name, double AverageMilliseconds, double MaxMilliseconds)> Breakdown =>
        _bindings.Where(b => b.Samples > 0)
            .Select(b => ($"{b.Device.Name}（{b.Hardware.HardwareType}{(b.PollDivisor > 1 ? $"，每 {b.PollDivisor} 週期" : string.Empty)}）", b.AverageMs, b.MaxMs))
            .ToList();
}

internal sealed class LhmFanChannel : IFanChannel
{
    private readonly IControl _control;

    public LhmFanChannel(string id, string name, Device device, IControl control, Sensor? rpmSensor, Sensor? dutySensor)
    {
        Id = id;
        Name = name;
        Device = device;
        _control = control;
        RpmSensor = rpmSensor;
        DutySensor = dutySensor;
    }

    public string Id { get; }

    public string Name { get; }

    public Device Device { get; }

    public bool CanControl => true;

    public double MinPercent => Math.Clamp(_control.MinSoftwareValue, 0, 100);

    public double MaxPercent => _control.MaxSoftwareValue > 0 ? Math.Clamp(_control.MaxSoftwareValue, MinPercent, 100) : 100;

    public bool AllowsZero => MinPercent <= 0.01;

    public Sensor? RpmSensor { get; }

    public Sensor? DutySensor { get; }

    public bool IsSoftwareControlled => _control.ControlMode == ControlMode.Software;

    public double? LastCommandedPercent { get; private set; }

    public void SetPercent(double percent)
    {
        var value = percent <= 0 && AllowsZero ? 0 : Math.Clamp(percent, MinPercent, MaxPercent);
        _control.SetSoftware((float)value);
        LastCommandedPercent = value;
    }

    public void Release()
    {
        _control.SetDefault();
        LastCommandedPercent = null;
    }
}
