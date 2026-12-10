using FanCenter.Core.Diagnostics;
using FanCenter.Core.Hardware.Windows;
using FanCenter.Core.Model;

namespace FanCenter.Core.Hardware.Nvidia;

/// <summary>
/// NVML：可信的板卡功耗、功耗上限（可調）、降頻原因、顯示記憶體用量。
/// 若同一張 GPU 沒有 LHM 感測器，另外提供溫度與使用率作為備援。
/// 另外用 NVAPI 讀各供電輸入（PCIe 插槽、8-pin 等）的功耗與電流，只供顯示（見 <see cref="GpuPowerRails"/>），
/// 並用它們監測各路線材接頭的電阻（見 <see cref="RailResistanceMonitor"/>）。
/// </summary>
public sealed class NvmlProvider : IHardwareProvider, IProviderAlerts
{
    /// <summary>學習中的接頭電阻累積量多久存一次檔（毫秒）。</summary>
    private const long RailSaveIntervalMs = 5 * 60 * 1000;

    private readonly ILogSink _log;
    private readonly List<NvmlGpu> _gpus = new();
    private readonly RailBaselineStore _railStore;
    private long _lastRailSave;
    private bool _railSaveFailed;
    private bool _initialized;
    private string _status = "尚未啟動";

    /// <param name="railBaselinePath">接頭電阻基準的存檔位置（power-rails.json）；null 表示不讀也不寫。</param>
    /// <param name="railBaselinesReadOnly">只讀取學到的基準，不寫入（命令列工具）。</param>
    public NvmlProvider(ILogSink log, string? railBaselinePath = null, bool railBaselinesReadOnly = false)
    {
        _log = log;
        _railStore = new RailBaselineStore(railBaselinePath, railBaselinesReadOnly);
    }

    public string Name => "NVIDIA NVML";

    public string Status => _status;

    public bool IsActive => _initialized;

    public void Open(HardwareRegistry registry)
    {
        if (!NvmlNative.IsAvailable())
        {
            _status = "找不到 nvml.dll（未安裝 NVIDIA 驅動程式）";
            return;
        }

        var r = NvmlNative.nvmlInit_v2();
        if (r != NvmlNative.Success)
        {
            _status = $"NVML 初始化失敗：{NvmlNative.ErrorString(r)}";
            return;
        }

        _initialized = true;
        var nvapiGpus = NvApiNative.EnumerateGpus();
        NvmlNative.nvmlDeviceGetCount_v2(out var count);
        var ordinals = new Dictionary<string, int>();
        var controllable = 0;
        for (uint i = 0; i < count; i++)
        {
            if (NvmlNative.nvmlDeviceGetHandleByIndex_v2(i, out var handle) != NvmlNative.Success)
            {
                continue;
            }

            var nameBytes = new byte[96];
            NvmlNative.nvmlDeviceGetName(handle, nameBytes, (uint)nameBytes.Length);
            var name = NvmlNative.DecodeString(nameBytes);
            var pci = NvmlNative.PciInfo.Create();
            var busId = NvmlNative.nvmlDeviceGetPciInfo_v3(handle, ref pci) == NvmlNative.Success
                ? NvmlNative.DecodeString(pci.BusId)
                : $"index {i}";

            var ordinal = DeviceKeys.NextOrdinal(ordinals, "gpu:" + DeviceKeys.Slug(name));
            var device = registry.GetOrAdd(DeviceKeys.Gpu(name, ordinal), name, DeviceKind.Gpu);
            device.Detail = string.IsNullOrEmpty(device.Detail) ? $"PCI {busId}" : $"{device.Detail} · PCI {busId}";
            var hadSensors = device.Sensors.Count > 0;
            var gpu = new NvmlGpu(handle, device, busId);

            if (NvmlNative.nvmlDeviceGetPowerUsage(handle, out _) == NvmlNative.Success)
            {
                gpu.Power = Add(device, "nvml/power", "GPU 板卡功耗 (NVML)", SensorKind.Power, SensorRole.GpuPower, 1);
            }

            if (NvmlNative.nvmlDeviceGetPowerManagementLimitConstraints(handle, out var minMw, out var maxMw) == NvmlNative.Success
                && NvmlNative.nvmlDeviceGetPowerManagementLimit(handle, out var limitMw) == NvmlNative.Success
                && maxMw > minMw)
            {
                var defaultMw = NvmlNative.nvmlDeviceGetPowerManagementDefaultLimit(handle, out var d) == NvmlNative.Success ? d : limitMw;
                gpu.LimitSensor = Add(device, "nvml/power-limit", "功耗上限 (NVML)", SensorKind.Power, SensorRole.None, 10);
                gpu.Channel = new NvmlPowerLimitChannel(gpu, minMw / 1000.0, maxMw / 1000.0, defaultMw / 1000.0, limitMw / 1000.0);
                device.PowerLimits.Add(gpu.Channel);
                controllable++;
            }

            if (NvmlNative.nvmlDeviceGetCurrentClocksEventReasons(handle, out _) == NvmlNative.Success)
            {
                gpu.Reasons = Add(device, "nvml/clock-reasons", "降頻原因 (NVML)", SensorKind.Other, SensorRole.GpuThrottleReasons, 1);
            }

            // 顯示記憶體用量：LHM 在多張 NVIDIA 卡時會把第一張卡的數值套到每一張，改由 NVML 依卡讀取
            gpu.MemoryApi = ProbeMemoryApi(handle);
            if (gpu.MemoryApi != MemoryApi.None)
            {
                gpu.MemoryUsed = Add(device, "nvml/mem-used", "顯示記憶體已用 (NVML)", SensorKind.Data, SensorRole.None, 10, "MB");
                gpu.MemoryFree = Add(device, "nvml/mem-free", "顯示記憶體可用 (NVML)", SensorKind.Data, SensorRole.None, 10, "MB");
                gpu.MemoryTotal = Add(device, "nvml/mem-total", "顯示記憶體總量 (NVML)", SensorKind.Data, SensorRole.None, 10, "MB");
                gpu.MemoryLoad = Add(device, "nvml/mem-load", "顯示記憶體使用率 (NVML)", SensorKind.Load, SensorRole.None, 10);
            }

            if (!hadSensors)
            {
                // 備援感測器（LHM 不可用時）
                gpu.Temperature = Add(device, "nvml/temperature", "GPU 核心 (NVML)", SensorKind.Temperature, SensorRole.GpuCoreTemperature, 3);
                gpu.UtilGpu = Add(device, "nvml/util-gpu", "GPU 使用率 (NVML)", SensorKind.Load, SensorRole.GpuLoad, 3);
                gpu.UtilMemory = Add(device, "nvml/util-mem", "記憶體控制器 (NVML)", SensorKind.Load, SensorRole.GpuMemoryControllerLoad, 3);
            }

            // PnP 電源狀態：判斷筆電獨顯是否在休眠，休眠時所有 provider 都不去查詢它
            gpu.PnpNode = DevicePowerState.FindDisplayAdapter(busId);
            if (gpu.PnpNode is not null)
            {
                gpu.PowerState = Add(device, "pnp/power-state", "電源狀態", SensorKind.Other, SensorRole.GpuPowerState, 1);
            }

            // 各供電輸入（NVAPI）：依 PCI 匯流排編號找到同一張卡；休眠中的卡不探測，以免喚醒
            var asleep = gpu.PnpNode is uint pnp && DevicePowerState.Read(pnp) == 3;
            if (!asleep && PciBus(busId) is uint bus && nvapiGpus.FirstOrDefault(g => g.Bus == bus).Handle is var nvapiHandle && nvapiHandle != IntPtr.Zero)
            {
                AddPowerRails(gpu, nvapiHandle);
            }

            _gpus.Add(gpu);
        }

        registry.MarkChanged();
        Update(DateTime.UtcNow);
        var guarded = _gpus.Count(g => g.PnpNode is not null);
        var withRails = _gpus.Count(g => g.Rails is not null);
        var monitored = _gpus.Count(g => g.RailMonitor is not null);
        _status = $"{_gpus.Count} 張 NVIDIA GPU，{controllable} 張可調整功耗上限"
                  + (withRails > 0 ? $"，{withRails} 張可讀各供電輸入" : string.Empty)
                  + (monitored > 0 ? $"，{monitored} 張監測接頭電阻" : string.Empty)
                  + (guarded > 0 ? "，休眠中的 GPU 不喚醒" : string.Empty);
    }

    /// <summary>NVML 的 PCI 位址（例如 <c>00000000:04:00.0</c>）取出匯流排編號；格式不符時為 null。</summary>
    internal static uint? PciBus(string busId)
    {
        var parts = busId.Split(':');
        return parts.Length >= 3 && uint.TryParse(parts[^2], System.Globalization.NumberStyles.HexNumber, null, out var bus) ? bus : null;
    }

    private void AddPowerRails(NvmlGpu gpu, IntPtr nvapiHandle)
    {
        GpuPowerRails? rails;
        string reason;
        try
        {
            rails = GpuPowerRails.TryCreate(nvapiHandle, out reason);
        }
        catch (Exception ex)
        {
            _log.Warn($"[{Name}] {gpu.Device.Name} 讀取各供電輸入失敗", ex);
            return;
        }

        if (rails is null)
        {
            _log.Info($"[{Name}] {gpu.Device.Name} 不顯示各供電輸入：{reason}");
            return;
        }

        foreach (var reading in rails.Readings)
        {
            var key = $"nvapi/input-{reading.Rail.Channel}";
            var name = reading.Rail.Name;
            var power = Add(gpu.Device, key + "/power", Label(name, "功耗"), SensorKind.Power, SensorRole.None, 10, source: NvApiSource);
            var current = reading.Rail.CurrentDomain is null ? null : Add(gpu.Device, key + "/current", Label(name, "電流"), SensorKind.Current, SensorRole.None, 10, source: NvApiSource);
            var voltage = current is null ? null : Add(gpu.Device, key + "/voltage", Label(name, "電壓"), SensorKind.Voltage, SensorRole.None, 10, source: NvApiSource);
            gpu.RailSensors.Add(new RailSensors(reading, power, current, voltage));
        }

        gpu.Rails = rails;
        var names = string.Join("、", rails.Readings.Select(r => $"{r.Rail.Name} {r.Watts:0.0} W"));
        _log.Info($"[{Name}] {gpu.Device.Name} 各供電輸入：{names}（NVAPI 未公開查詢，只供顯示）");
        AddRailMonitor(gpu);
    }

    /// <summary>有電流讀數的供電輸入至少兩路、其中至少一路是線材接頭，才監測接頭電阻。</summary>
    private void AddRailMonitor(NvmlGpu gpu)
    {
        var measured = gpu.RailSensors.Where(s => s.Current is not null).ToList();
        if (measured.Count < 2 || measured.All(s => s.Reading.Rail.IsSlot))
        {
            return;
        }

        var specs = measured.Select(s => new RailSpec(s.Reading.Rail.Name, s.Reading.Rail.RatedAmps, !s.Reading.Rail.IsSlot)).ToList();
        var key = RailBaselineStore.KeyFor(GpuIdentity(gpu));
        var monitor = new RailResistanceMonitor(specs, _railStore.Get(key));
        gpu.RailMonitor = monitor;
        gpu.RailKey = key;
        gpu.RailInputs.AddRange(measured);
        for (var i = 0; i < specs.Count; i++)
        {
            if (specs[i].Monitored)
            {
                var sensor = Add(gpu.Device, $"nvapi/input-{measured[i].Reading.Rail.Channel}/resistance", Label(specs[i].Name, "電阻變化"), SensorKind.Resistance, SensorRole.None, 10, source: NvApiSource);
                gpu.ResistanceSensors.Add((i, sensor));
            }
        }

        gpu.BaselineProgress = Add(gpu.Device, "nvapi/rail-baseline", "接頭電阻基準學習進度", SensorKind.Other, SensorRole.None, 10, unit: "%", source: NvApiSource);
        _log.Info(monitor.State.LearnedUtc is DateTime learned
            ? $"[{Name}] {gpu.Device.Name} 接頭電阻監測：使用 {learned.ToLocalTime():yyyy-MM-dd HH:mm} 學到的基準"
            : $"[{Name}] {gpu.Device.Name} 接頭電阻監測：學習基準中（{monitor.LearningProgress * 100:0}%），需要顯示卡高負載時的資料");
    }

    /// <summary>區分不同顯示卡用的識別碼：NVML 的 UUID，讀不到時用名稱與 PCI 位址。</summary>
    private static string GpuIdentity(NvmlGpu gpu)
    {
        var uuid = new byte[96];
        return NvmlNative.nvmlDeviceGetUUID(gpu.Handle, uuid, (uint)uuid.Length) == NvmlNative.Success && NvmlNative.DecodeString(uuid) is { Length: > 0 } id
            ? id
            : $"{gpu.Device.Name}|{gpu.BusId}";
    }

    /// <summary>「8-pin #1」＋「功耗」→「8-pin #1 功耗」；「PCIe 插槽」＋「功耗」→「PCIe 插槽功耗」。</summary>
    internal static string Label(string rail, string quantity) =>
        rail.Length > 0 && char.IsAscii(rail[^1]) ? $"{rail} {quantity}" : rail + quantity;

    /// <summary>各供電輸入感測器的來源名稱：資料來自 NVAPI，不是 NVML。</summary>
    private const string NvApiSource = "NVIDIA NVAPI";

    private Sensor Add(Device device, string key, string name, SensorKind kind, SensorRole role, int priority, string? unit = null, string? source = null)
    {
        var sensor = new Sensor($"{device.Id}/{key}", name, kind, device, source ?? Name)
        {
            Role = role,
            RolePriority = priority,
            CustomUnit = unit,
        };
        device.Sensors.Add(sensor);
        return sensor;
    }

    public void Update(DateTime nowUtc)
    {
        foreach (var gpu in _gpus)
        {
            if (gpu.Lost || !gpu.Device.PollingEnabled)
            {
                continue;
            }

            if (!gpu.Device.PollPaused)
            {
                Poll(gpu, nowUtc);
            }
            else if (gpu.Guard.Sleeping)
            {
                // D3 休眠時板卡幾乎不耗電；溫度等其他數值就讓它過期顯示為無資料
                gpu.Power?.SetValue(0, nowUtc);
            }

            if (gpu.Lost)
            {
                continue;
            }

            // 決定下一個週期要不要查詢這張卡（LHM 先於 NVML 更新，兩者都依這個決定，才不會分兩次喚醒）
            var state = gpu.PnpNode is uint node ? DevicePowerState.Read(node) : null;
            gpu.PowerState?.SetValue(state, nowUtc);
            var controlled = gpu.Device.Fans.Any(f => f.CanControl) || gpu.Device.PowerLimits.Any(p => p.CanControl);
            var wasSleeping = gpu.Guard.Sleeping;
            gpu.Device.PollPaused = !gpu.Guard.ShouldPoll(state, controlled, nowUtc);
            if (gpu.Guard.Sleeping && !wasSleeping && !gpu.SleepLogged)
            {
                gpu.SleepLogged = true;
                _log.Info($"[{Name}] {gpu.Device.Name} 進入休眠（D3），休眠期間不查詢以免喚醒");
            }
        }
    }

    private void Poll(NvmlGpu gpu, DateTime nowUtc)
    {
        if (gpu.Power is not null)
        {
            var r = NvmlNative.nvmlDeviceGetPowerUsage(gpu.Handle, out var mw);
            if (r == NvmlNative.GpuIsLost)
            {
                MarkLost(gpu);
                return;
            }

            gpu.Power.SetValue(r == NvmlNative.Success ? mw / 1000.0 : null, nowUtc);
        }

        if (gpu.Channel is not null)
        {
            var r = NvmlNative.nvmlDeviceGetPowerManagementLimit(gpu.Handle, out var mw);
            var watts = r == NvmlNative.Success ? mw / 1000.0 : (double?)null;
            gpu.Channel.CurrentLimitWatts = watts;
            gpu.LimitSensor?.SetValue(watts, nowUtc);
        }

        if (gpu.Reasons is not null)
        {
            gpu.Reasons.SetValue(NvmlNative.nvmlDeviceGetCurrentClocksEventReasons(gpu.Handle, out var bits) == NvmlNative.Success ? bits : null, nowUtc);
        }

        if (gpu.MemoryApi != MemoryApi.None)
        {
            var memory = ReadMemory(gpu.Handle, gpu.MemoryApi);
            gpu.MemoryUsed?.SetValue(memory?.Used / Mebibyte, nowUtc);
            gpu.MemoryFree?.SetValue(memory?.Free / Mebibyte, nowUtc);
            gpu.MemoryTotal?.SetValue(memory?.Total / Mebibyte, nowUtc);
            gpu.MemoryLoad?.SetValue(memory is { Total: > 0 } m ? 100.0 * m.Used / m.Total : null, nowUtc);
        }

        if (gpu.Rails is not null)
        {
            gpu.Rails.Read();
            foreach (var s in gpu.RailSensors)
            {
                s.Power.SetValue(s.Reading.Watts, nowUtc);
                s.Current?.SetValue(s.Reading.Amps, nowUtc);
                s.Voltage?.SetValue(s.Reading.Volts, nowUtc);
            }

            if (gpu.RailMonitor is { } monitor)
            {
                FeedRailMonitor(gpu, monitor, nowUtc);
            }
        }

        if (gpu.Temperature is not null)
        {
            gpu.Temperature.SetValue(NvmlNative.nvmlDeviceGetTemperature(gpu.Handle, 0, out var t) == NvmlNative.Success && t > 0 ? t : null, nowUtc);
        }

        // 使用率：備援感測器之外，也供休眠保護判斷是否閒置
        double? utilization = null;
        if (NvmlNative.nvmlDeviceGetUtilizationRates(gpu.Handle, out var u) == NvmlNative.Success)
        {
            utilization = u.Gpu;
            gpu.UtilGpu?.SetValue(u.Gpu, nowUtc);
            gpu.UtilMemory?.SetValue(u.Memory, nowUtc);
        }

        gpu.Guard.Polled(utilization, nowUtc);
    }

    private const double Mebibyte = 1024 * 1024;

    internal enum MemoryApi
    {
        None,
        V1,
        V2,
    }

    /// <summary>優先用 v2（已用量不含驅動保留，與 nvidia-smi 一致），舊驅動沒有 v2 時退回 v1。</summary>
    private static MemoryApi ProbeMemoryApi(IntPtr handle)
    {
        try
        {
            var v2 = NvmlNative.MemoryInfoV2.Create();
            if (NvmlNative.nvmlDeviceGetMemoryInfo_v2(handle, ref v2) == NvmlNative.Success && v2.Total > 0)
            {
                return MemoryApi.V2;
            }
        }
        catch (EntryPointNotFoundException)
        {
            // 舊版驅動
        }

        return NvmlNative.nvmlDeviceGetMemoryInfo(handle, out var v1) == NvmlNative.Success && v1.Total > 0 ? MemoryApi.V1 : MemoryApi.None;
    }

    private static (double Total, double Free, double Used)? ReadMemory(IntPtr handle, MemoryApi api)
    {
        if (api == MemoryApi.V2)
        {
            var v2 = NvmlNative.MemoryInfoV2.Create();
            return NvmlNative.nvmlDeviceGetMemoryInfo_v2(handle, ref v2) == NvmlNative.Success ? (v2.Total, v2.Free, v2.Used) : null;
        }

        return NvmlNative.nvmlDeviceGetMemoryInfo(handle, out var v1) == NvmlNative.Success ? (v1.Total, v1.Free, v1.Used) : null;
    }

    // ───────────────────────────── 接頭電阻監測 ─────────────────────────────

    private void FeedRailMonitor(NvmlGpu gpu, RailResistanceMonitor monitor, DateTime nowUtc)
    {
        var volts = gpu.RailInputs.Select(s => s.Reading.Volts).ToList();
        var amps = gpu.RailInputs.Select(s => s.Reading.Amps).ToList();
        foreach (var e in monitor.Add(volts, amps, nowUtc))
        {
            LogRailEvent(gpu, monitor, e);
        }

        foreach (var (rail, sensor) in gpu.ResistanceSensors)
        {
            sensor.SetValue(monitor.DeltaMilliohms(rail), nowUtc);
        }

        gpu.BaselineProgress?.SetValue(Math.Floor(monitor.LearningProgress * 100), nowUtc);
        if (monitor.Dirty && _railStore.CanSave && Environment.TickCount64 - _lastRailSave >= RailSaveIntervalMs)
        {
            SaveRails();
        }
    }

    private void LogRailEvent(NvmlGpu gpu, RailResistanceMonitor monitor, RailMonitorEvent e)
    {
        var prefix = $"[{Name}] {gpu.Device.Name}";
        switch (e)
        {
            case BaselineLearned learned:
                var estimates = string.Join("、", monitor.Rails.Select((r, i) => $"{r.Name} {learned.ResistanceMilliohms[i]:0.0} mΩ"));
                _log.Info($"{prefix} 已學會接頭電阻基準（模型誤差 {learned.RmsMillivolts:0.0} mV；估計電阻 {estimates}，只供參考）");
                SaveRails();
                break;
            case BaselineRejected rejected:
                _log.Info($"{prefix} 接頭電阻基準的模型誤差偏大（{rejected.RmsMillivolts:0.0} mV），先不採用，繼續收集資料");
                break;
            case HealthChanged changed when changed.To >= RailHealth.Warning:
                var rail = monitor.Rails[changed.Rail];
                _log.Warn($"{prefix} {rail.Name} 的線材與接頭電阻比基準高 {changed.DeltaMilliohms:0.0} mΩ"
                          + $"（以額定 {rail.RatedAmps:0.#} A 估算多發熱約 {changed.HeatWatts:0.0} W）：{(changed.To == RailHealth.Critical ? "警告" : "注意")}");
                break;
            case HealthChanged changed when changed.From >= RailHealth.Warning:
                _log.Info($"{prefix} {monitor.Rails[changed.Rail].Name} 的電阻變化回到正常範圍（{changed.DeltaMilliohms:+0.0;-0.0;0.0} mΩ）");
                break;
            case LoadSessionEnded session:
                var deltas = string.Join("、", session.Deltas.Select(d =>
                    $"{monitor.Rails[d.Rail].Name} {(d.DeltaMilliohms is double v ? $"{v:+0.0;-0.0;0.0} mΩ" : "資料不足")}"));
                _log.Info($"{prefix} 高負載 {session.Duration.TotalMinutes:0} 分鐘，接頭電阻變化：{deltas}");
                break;
        }
    }

    private void SaveRails()
    {
        _lastRailSave = Environment.TickCount64;
        if (!_railStore.CanSave)
        {
            return;
        }

        foreach (var gpu in _gpus)
        {
            if (gpu.RailMonitor is { } monitor && gpu.RailKey is { } key)
            {
                _railStore.Put(key, monitor.State);
            }
        }

        try
        {
            _railStore.Save();
            foreach (var gpu in _gpus)
            {
                gpu.RailMonitor?.MarkSaved();
            }

            _railSaveFailed = false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (!_railSaveFailed)
            {
                _log.Warn($"[{Name}] 儲存接頭電阻基準失敗", ex);
                _railSaveFailed = true;
            }
        }
    }

    /// <summary>清除所有顯示卡的接頭電阻基準，在下一次高負載時重新學習（例如換過電源線之後）。只在控制引擎執行緒呼叫。</summary>
    public void ResetRailBaselines()
    {
        if (!_gpus.Any(g => g.RailMonitor is not null))
        {
            return;
        }

        foreach (var gpu in _gpus)
        {
            gpu.RailMonitor?.Reset();
        }

        try
        {
            _railStore.Clear();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.Warn($"[{Name}] 刪除接頭電阻基準檔失敗", ex);
        }

        SaveRails();
        _log.Info($"[{Name}] 已重設接頭電阻基準，會在顯示卡高負載時重新學習");
    }

    /// <summary>電阻明顯變大的線材接頭（介面縮在系統匣時也會跳出通知）。</summary>
    public IEnumerable<ProviderAlert> Alerts
    {
        get
        {
            foreach (var gpu in _gpus)
            {
                if (gpu.RailMonitor is not { } monitor || !gpu.Device.PollingEnabled)
                {
                    continue;
                }

                for (var i = 0; i < monitor.Rails.Count; i++)
                {
                    if (monitor.Health(i) >= RailHealth.Warning && monitor.DeltaMilliohms(i) is double delta && monitor.HeatWatts(i) is double heat)
                    {
                        yield return new ProviderAlert(RailAlert(gpu.Device, monitor.Rails[i], monitor.Health(i), delta, heat), StickySeconds: 300);
                    }
                }
            }
        }
    }

    internal static Engine.EngineAlert RailAlert(Device device, RailSpec rail, RailHealth health, double deltaMilliohms, double heatWatts)
    {
        var critical = health == RailHealth.Critical;
        var message = $"{device.Name} 的 {rail.Name}：線材與接頭的電阻比學到的基準高 {deltaMilliohms:0.0} mΩ，"
                      + $"以額定電流 {rail.RatedAmps:0.#} A 估算，多發熱約 {heatWatts:0.0} W。"
                      + (critical ? "建議先停止高負載或調低功耗上限，" : string.Empty)
                      + "請檢查接頭是否插緊、有無變色或焦痕。剛換過或重新插拔電源線的話，請到設定頁重設電阻基準。";
        return new Engine.EngineAlert(
            $"rail-resistance:{device.Id}/{rail.Name}",
            critical ? Engine.AlertSeverity.Critical : Engine.AlertSeverity.Warning,
            critical ? "顯示卡供電接頭可能過熱" : "顯示卡供電接頭電阻變大",
            message,
            device.Id,
            Notify: true);
    }

    private void MarkLost(NvmlGpu gpu)
    {
        gpu.Lost = true;
        _log.Warn($"[{Name}] GPU {gpu.Device.Name} ({gpu.BusId}) 已中斷連線");
    }

    public void Dispose()
    {
        if (_gpus.Any(g => g.RailMonitor?.Dirty == true))
        {
            SaveRails();
        }

        if (_initialized)
        {
            try
            {
                NvmlNative.nvmlShutdown();
            }
            catch
            {
                // ignore
            }

            _initialized = false;
        }
    }

    internal sealed class NvmlGpu
    {
        public NvmlGpu(IntPtr handle, Device device, string busId)
        {
            Handle = handle;
            Device = device;
            BusId = busId;
        }

        public IntPtr Handle { get; }

        public Device Device { get; }

        public string BusId { get; }

        public bool Lost { get; set; }

        public Sensor? Power { get; set; }

        public Sensor? LimitSensor { get; set; }

        public Sensor? Reasons { get; set; }

        public Sensor? Temperature { get; set; }

        public Sensor? UtilGpu { get; set; }

        public Sensor? UtilMemory { get; set; }

        public MemoryApi MemoryApi { get; set; }

        public Sensor? MemoryUsed { get; set; }

        public Sensor? MemoryFree { get; set; }

        public Sensor? MemoryTotal { get; set; }

        public Sensor? MemoryLoad { get; set; }

        public NvmlPowerLimitChannel? Channel { get; set; }

        /// <summary>PnP 節點（讀電源狀態用，不會喚醒裝置）；找不到時為 null，不做休眠保護。</summary>
        public uint? PnpNode { get; set; }

        public Sensor? PowerState { get; set; }

        public GpuWakeGuard Guard { get; } = new();

        public bool SleepLogged { get; set; }

        /// <summary>各供電輸入的讀取器；這張卡不支援時為 null。</summary>
        public GpuPowerRails? Rails { get; set; }

        public List<RailSensors> RailSensors { get; } = new();

        /// <summary>接頭電阻監測；這張卡沒有足夠的供電輸入讀數時為 null。</summary>
        public RailResistanceMonitor? RailMonitor { get; set; }

        /// <summary>接頭電阻基準在 power-rails.json 裡的鍵。</summary>
        public string? RailKey { get; set; }

        /// <summary>參與監測的供電輸入（有電流讀數），順序和監測器的各路相同。</summary>
        public List<RailSensors> RailInputs { get; } = new();

        /// <summary>各路線材接頭的「電阻變化」感測器（第幾路、感測器）。</summary>
        public List<(int Rail, Sensor Sensor)> ResistanceSensors { get; } = new();

        public Sensor? BaselineProgress { get; set; }
    }

    internal sealed record RailSensors(PowerRailReading Reading, Sensor Power, Sensor? Current, Sensor? Voltage);
}

internal sealed class NvmlPowerLimitChannel : IPowerLimitChannel
{
    private readonly NvmlProvider.NvmlGpu _gpu;
    private bool _canControl = true;

    public NvmlPowerLimitChannel(NvmlProvider.NvmlGpu gpu, double min, double max, double def, double startup)
    {
        _gpu = gpu;
        MinWatts = min;
        MaxWatts = max;
        DefaultWatts = def;
        StartupLimitWatts = startup;
        CurrentLimitWatts = startup;
    }

    public string Id => $"{Device.Id}/power-limit";

    public string Name => $"{Device.Name} 功耗上限";

    public Device Device => _gpu.Device;

    public bool CanControl => _canControl && !_gpu.Lost;

    public double MinWatts { get; }

    public double MaxWatts { get; }

    public double DefaultWatts { get; }

    public double? CurrentLimitWatts { get; set; }

    public double? StartupLimitWatts { get; }

    public Sensor? PowerSensor => _gpu.Power;

    public void SetLimit(double watts)
    {
        var mw = (uint)Math.Round(Math.Clamp(watts, MinWatts, MaxWatts) * 1000);
        var r = NvmlNative.nvmlDeviceSetPowerManagementLimit(_gpu.Handle, mw);
        if (r != NvmlNative.Success)
        {
            if (r is NvmlNative.NotSupported or NvmlNative.NoPermission)
            {
                _canControl = false;
            }

            throw new HardwareException($"設定 {Device.Name} 功耗上限失敗：{NvmlNative.ErrorString(r)}");
        }

        CurrentLimitWatts = mw / 1000.0;
    }
}
