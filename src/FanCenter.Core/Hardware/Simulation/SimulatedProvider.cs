using FanCenter.Core.Hardware.Ups;
using FanCenter.Core.Model;

namespace FanCenter.Core.Hardware.Simulation;

/// <summary>
/// 模擬硬體：RTX 3090 等級 GPU（2 風扇、可調功耗上限）、CPU（含效能模式）、
/// 主機板（CPU 風扇與 2 個機殼風扇）。用於展示與控制演算法的閉迴路測試。
/// </summary>
public sealed class SimulatedProvider : IHardwareProvider, IPowerEventSource
{
    private static readonly (double X, double Y)[] StockGpuCurve = { (40, 30), (60, 40), (70, 55), (80, 75), (86, 100) };
    private static readonly (double X, double Y)[] StockCpuCurve = { (45, 25), (65, 40), (80, 65), (92, 100) };

    private readonly Random _rng;
    private readonly WorkloadScript _script;
    private readonly double _room;
    private DateTime _last = DateTime.MinValue;
    private double _caseAmbient;

    private const double VramTotalMb = 24576;
    private const double UpsRatedWatts = 1000;

    private Sensor _gCore = null!, _gHot = null!, _gMem = null!, _gPower = null!, _gLoad = null!, _gMemLoad = null!, _gReasons = null!;
    private Sensor _gVramUsed = null!, _gVramTotal = null!, _gSharedUsed = null!;

    // 顯示記憶體用量（MB）：不取亂數，閉迴路測試的雜訊順序才不會變
    private double _vramMb = double.NaN, _sharedMb = double.NaN;
    private Sensor _cTemp = null!, _cPower = null!, _cLoad = null!, _sysTemp = null!;
    private SimFanChannel _gpuFan1 = null!, _gpuFan2 = null!, _cpuFan = null!, _case1 = null!, _case2 = null!;
    private SimPowerLimitChannel _gpuLimit = null!;
    private SimModeChannel _cpuMode = null!;
    private Sensor _uLoad = null!, _uPower = null!, _uIn = null!, _uOut = null!, _uBattery = null!, _uCharge = null!, _uRuntime = null!, _uAc = null!;
    private Sensor _pPower = null!, _pLoad = null!, _pVolts = null!, _pAmps = null!, _uOther = null!;
    private Sensor _uLow = null!, _uHigh = null!, _uOverload = null!, _uAvr = null!;
    private bool _opened;

    /// <param name="gpu">GPU 熱模型（測試用，例如散熱較差的外接顯卡盒）；null＝預設的 RTX 3090 參數。</param>
    public SimulatedProvider(WorkloadScript? script = null, double roomTemperature = 26, int seed = 42, double startOffsetSeconds = 0, GpuThermalPlant? gpu = null)
    {
        _script = script ?? WorkloadScript.Demo;
        _room = roomTemperature;
        _caseAmbient = roomTemperature + 2;
        _rng = new Random(seed);
        ScriptTime = startOffsetSeconds;
        Gpu = gpu ?? new GpuThermalPlant();
        Gpu.Ambient = _caseAmbient;
        Cpu.Ambient = _caseAmbient;
    }

    public string Name => "模擬硬體";

    public string Status => _opened ? $"模擬負載：{CurrentPhase.Name}" : "尚未啟動";

    public bool IsActive => _opened;

    public IReadOnlyList<PowerEvent> PowerEvents { get; } = SampleEvents(DateTime.UtcNow);

    private static PowerEvent[] SampleEvents(DateTime now)
    {
        PowerEvent Event(PowerEventKind kind, double hoursAgo, double seconds, double? min, double? max, double load, bool interrupted = false)
        {
            var start = now.AddHours(-hoursAgo);
            var end = start.AddSeconds(seconds);
            return new PowerEvent(kind, start, end, end, min, max, load, interrupted);
        }

        return new[]
        {
            Event(PowerEventKind.Sag, 3, 6, 98, 102, 41),
            Event(PowerEventKind.Outage, 26, 134, 0, 0, 44),
            Event(PowerEventKind.Overload, 50, 9, null, null, 104),
            Event(PowerEventKind.Outage, 98, 1500, 0, 0, 12, interrupted: true),
        };
    }

    public GpuThermalPlant Gpu { get; }

    public CpuThermalPlant Cpu { get; } = new();

    public double ScriptTime { get; private set; }

    public WorkloadPhase CurrentPhase => _script.At(ScriptTime);

    /// <summary>覆寫負載（測試用）；null 表示依腳本。</summary>
    public WorkloadPhase? OverridePhase { get; set; }

    public void Open(HardwareRegistry registry)
    {
        var gpu = registry.GetOrAdd("gpu:sim-rtx-3090#0", "模擬 GPU · RTX 3090", DeviceKind.Gpu);
        gpu.Detail = "模擬硬體 · GDDR6X 24GB";
        _gCore = Add(gpu, "core", "GPU Core", SensorKind.Temperature, SensorRole.GpuCoreTemperature);
        _gHot = Add(gpu, "hotspot", "GPU Hot Spot", SensorKind.Temperature, SensorRole.GpuHotSpotTemperature);
        _gMem = Add(gpu, "memory", "GPU Memory Junction", SensorKind.Temperature, SensorRole.GpuMemoryTemperature);
        _gPower = Add(gpu, "power", "GPU 板卡功耗", SensorKind.Power, SensorRole.GpuPower);
        _gLoad = Add(gpu, "load", "GPU Core", SensorKind.Load, SensorRole.GpuLoad);
        _gMemLoad = Add(gpu, "mem-load", "GPU Memory Controller", SensorKind.Load, SensorRole.GpuMemoryControllerLoad);
        _gReasons = Add(gpu, "reasons", "降頻原因", SensorKind.Other, SensorRole.GpuThrottleReasons);
        _gVramUsed = Add(gpu, "vram-used", "顯示記憶體已用", SensorKind.Data, SensorRole.GpuMemoryUsed, "MB");
        _gVramTotal = Add(gpu, "vram-total", "顯示記憶體總量", SensorKind.Data, SensorRole.GpuMemoryTotal, "MB");

        // 共用記憶體和實際的 NVIDIA 卡一樣只有已用量（LHM 沒有提供上限）
        _gSharedUsed = Add(gpu, "shared-used", "共用記憶體已用", SensorKind.Data, SensorRole.GpuSharedMemoryUsed, "MB");
        var f1Rpm = Add(gpu, "fan1-rpm", "GPU Fan 1", SensorKind.Fan, SensorRole.None);
        var f2Rpm = Add(gpu, "fan2-rpm", "GPU Fan 2", SensorKind.Fan, SensorRole.None);
        var f1Duty = Add(gpu, "fan1-duty", "GPU Fan 1", SensorKind.Control, SensorRole.None);
        var f2Duty = Add(gpu, "fan2-duty", "GPU Fan 2", SensorKind.Control, SensorRole.None);
        _gpuFan1 = new SimFanChannel($"{gpu.Id}/fan/1", "GPU Fan 1", gpu, 30, false, f1Rpm, f1Duty);
        _gpuFan2 = new SimFanChannel($"{gpu.Id}/fan/2", "GPU Fan 2", gpu, 30, false, f2Rpm, f2Duty);
        gpu.Fans.Add(_gpuFan1);
        gpu.Fans.Add(_gpuFan2);
        _gpuLimit = new SimPowerLimitChannel(gpu, 100, 400, 350, _gPower);
        gpu.PowerLimits.Add(_gpuLimit);

        var cpu = registry.GetOrAdd("cpu:sim-cpu#0", "模擬 CPU · 16 核心", DeviceKind.Cpu);
        cpu.Detail = "模擬硬體";
        _cTemp = Add(cpu, "temp", "CPU Package", SensorKind.Temperature, SensorRole.CpuTemperature);
        _cPower = Add(cpu, "power", "CPU Package", SensorKind.Power, SensorRole.CpuPower);
        _cLoad = Add(cpu, "load", "CPU Total", SensorKind.Load, SensorRole.CpuLoad);
        _cpuMode = new SimModeChannel(cpu);
        cpu.PowerModes.Add(_cpuMode);

        var board = registry.GetOrAdd("mb:sim-board", "模擬主機板", DeviceKind.Motherboard);
        board.Detail = "模擬硬體";
        _sysTemp = Add(board, "system", "System", SensorKind.Temperature, SensorRole.SystemTemperature);
        _cpuFan = AddFan(board, "cpu", "CPU 風扇", 20, false);
        _case1 = AddFan(board, "case1", "機殼風扇 1", 0, true);
        _case2 = AddFan(board, "case2", "機殼風扇 2", 0, true);

        var ups = registry.GetOrAdd("ups:sim-ups#0", "模擬 UPS", DeviceKind.Ups);
        ups.Detail = $"模擬硬體 · 額定 {UpsRatedWatts:0} W";
        _uLoad = Add(ups, "load", "負載", SensorKind.Load, SensorRole.UpsLoad);
        _uPower = Add(ups, "power", "輸出功率", SensorKind.Power, SensorRole.UpsPower);
        _uIn = Add(ups, "input-voltage", "輸入電壓（市電）", SensorKind.Voltage, SensorRole.UpsInputVoltage);
        _uOut = Add(ups, "output-voltage", "輸出電壓", SensorKind.Voltage, SensorRole.UpsOutputVoltage);
        _uBattery = Add(ups, "battery-voltage", "電池電壓", SensorKind.Voltage, SensorRole.UpsBatteryVoltage);
        _uCharge = Add(ups, "charge", "電池電量", SensorKind.Level, SensorRole.UpsCharge);
        _uRuntime = Add(ups, "runtime", "預估可撐時間", SensorKind.Other, SensorRole.UpsRuntime, "分鐘");
        _uAc = Add(ups, "ac-present", "供電來源（1＝市電，0＝電池）", SensorKind.Other, SensorRole.UpsAcPresent);

        _uLow = Add(ups, "low-transfer", "改用電池的電壓下限", SensorKind.Other, SensorRole.UpsLowTransfer, "V");
        _uHigh = Add(ups, "high-transfer", "改用電池的電壓上限", SensorKind.Other, SensorRole.UpsHighTransfer, "V");
        _uOverload = Add(ups, "overload", "過載（1＝過載）", SensorKind.Other, SensorRole.UpsOverload);
        _uAvr = Add(ups, "avr", "電壓調節（0＝未動作，1＝降壓，2＝升壓）", SensorKind.Other, SensorRole.UpsAvr);
        _uOther = Add(ups, "other-power", "主機與其他設備用電（估算）", SensorKind.Power, SensorRole.UpsOtherPower);

        var psu = registry.GetOrAdd("psu:external-gpu", "外接電源", DeviceKind.Psu);
        psu.Detail = "模擬硬體 · 額定 800 W";
        _pPower = Add(psu, "power", "12V 輸出功率", SensorKind.Power, SensorRole.PsuPower);
        _pLoad = Add(psu, "load", "負載（占額定）", SensorKind.Load, SensorRole.PsuLoad);
        _pVolts = Add(psu, "voltage", "12V 電壓（各路最低）", SensorKind.Voltage, SensorRole.PsuVoltage);
        _pAmps = Add(psu, "current", "12V 電流合計", SensorKind.Current, SensorRole.PsuCurrent);

        registry.MarkChanged();
        _opened = true;
        Update(DateTime.UtcNow);
    }

    private SimFanChannel AddFan(Device device, string key, string name, double min, bool allowsZero)
    {
        var rpm = Add(device, key + "-rpm", name, SensorKind.Fan, SensorRole.None);
        var duty = Add(device, key + "-duty", name, SensorKind.Control, SensorRole.None);
        var fan = new SimFanChannel($"{device.Id}/fan/{key}", name, device, min, allowsZero, rpm, duty);
        device.Fans.Add(fan);
        return fan;
    }

    private Sensor Add(Device device, string key, string name, SensorKind kind, SensorRole role, string? unit = null)
    {
        var sensor = new Sensor($"{device.Id}/{key}", name, kind, device, Name) { Role = role, RolePriority = 1, CustomUnit = unit };
        device.Sensors.Add(sensor);
        return sensor;
    }

    public void Update(DateTime nowUtc)
    {
        var dt = _last == DateTime.MinValue ? 1.0 : Math.Clamp((nowUtc - _last).TotalSeconds, 0, 5);
        _last = nowUtc;
        Advance(dt);
        Publish(nowUtc);
    }

    /// <summary>推進模擬時間（不更新感測器）。</summary>
    public void Advance(double dt)
    {
        ScriptTime += dt;
        var phase = OverridePhase ?? _script.At(ScriptTime);
        var jitter = (_rng.NextDouble() - 0.5) * 0.06;
        Gpu.CoreLoad = Math.Clamp(phase.GpuCore + (phase.GpuCore > 0.2 ? jitter : 0), 0, 1);
        Gpu.MemLoad = Math.Clamp(phase.GpuMemory + (phase.GpuMemory > 0.2 ? jitter * 0.5 : 0), 0, 1);
        Cpu.Load = Math.Clamp(phase.Cpu + ((_rng.NextDouble() - 0.5) * 0.2 * phase.Cpu), 0, 1);

        // 有負載時像是載入了模型：顯示記憶體從約 1.1 GB 升到約 21.5 GB，共用記憶體約 6 GB，變化比負載慢。
        // 取核心與記憶體控制器負載較高的一個（LLM 推論主要吃記憶體頻寬）
        var busy = Math.Clamp(Math.Max(Gpu.CoreLoad, Gpu.MemLoad), 0, 1);
        var vramTarget = 1100 + (20400 * busy);
        var sharedTarget = 260 + (5800 * busy);
        if (double.IsNaN(_vramMb))
        {
            _vramMb = vramTarget;
            _sharedMb = sharedTarget;
        }
        else
        {
            var k = 1 - Math.Exp(-dt / 15.0);
            _vramMb += (vramTarget - _vramMb) * k;
            _sharedMb += (sharedTarget - _sharedMb) * k;
        }

        var gpuAuto = Interp(Gpu.Core, StockGpuCurve);
        Gpu.FanDuty = (_gpuFan1.Effective(gpuAuto) + _gpuFan2.Effective(gpuAuto)) / 200.0;
        Cpu.FanDuty = _cpuFan.Effective(Interp(Cpu.Temperature, StockCpuCurve)) / 100.0;
        var caseDuty = (_case1.Effective(40) + _case2.Effective(40)) / 200.0;

        var caseTarget = _room + ((Gpu.Power + Cpu.Power) * 0.012 / (0.3 + (0.7 * Math.Pow(caseDuty, 0.8))));
        _caseAmbient += (caseTarget - _caseAmbient) * (1 - Math.Exp(-dt / 30.0));
        Gpu.Ambient = _caseAmbient;
        Cpu.Ambient = _caseAmbient;
        Gpu.PowerLimit = _gpuLimit.CurrentLimitWatts ?? 350;
        Cpu.MaxPower = _cpuMode.MaxPower;

        Gpu.Step(dt);
        Cpu.Step(dt);
    }

    private void Publish(DateTime nowUtc)
    {
        _gCore.SetValue(Math.Round(Gpu.Core), nowUtc);
        _gHot.SetValue(Math.Round(Gpu.HotSpot + Noise(0.3), 1), nowUtc);
        _gMem.SetValue(Math.Round(Gpu.Memory / 2) * 2, nowUtc);
        _gPower.SetValue(Math.Round(Gpu.Power + Noise(3), 1), nowUtc);
        _gLoad.SetValue(Math.Round(Gpu.CoreLoad * 100), nowUtc);
        _gMemLoad.SetValue(Math.Round(Gpu.MemLoad * 100), nowUtc);
        ulong reasons = 0;
        if (Gpu.Power >= Gpu.PowerLimit - 3)
        {
            reasons |= 0x4;
        }

        if (Gpu.ThermalThrottle || Gpu.MemoryThrottle)
        {
            reasons |= 0x20;
        }

        if (Gpu.CoreLoad < 0.1)
        {
            reasons |= 0x1;
        }

        _gReasons.SetValue(reasons, nowUtc);
        _gVramUsed.SetValue(Math.Round(_vramMb), nowUtc);
        _gVramTotal.SetValue(VramTotalMb, nowUtc);
        _gSharedUsed.SetValue(Math.Round(_sharedMb), nowUtc);
        PublishFan(_gpuFan1, Gpu.EffectiveDuty * 100, Gpu.Rpm, nowUtc);
        PublishFan(_gpuFan2, Gpu.EffectiveDuty * 100, Gpu.Rpm * 0.98, nowUtc);

        _cTemp.SetValue(Math.Round(Cpu.Temperature + Noise(1.2)), nowUtc);
        _cPower.SetValue(Math.Round(Cpu.Power + Noise(0.8), 1), nowUtc);
        _cLoad.SetValue(Math.Round(Cpu.Load * 100, 1), nowUtc);
        _sysTemp.SetValue(Math.Round(_caseAmbient, 1), nowUtc);
        PublishFan(_cpuFan, Cpu.EffectiveDuty * 100, Cpu.Rpm, nowUtc);
        PublishFan(_case1, _case1.Effective(40), _case1.Effective(40) * 14, nowUtc);
        PublishFan(_case2, _case2.Effective(40), _case2.Effective(40) * 14.5, nowUtc);

        // UPS：不取亂數，閉迴路測試的雜訊順序才不會變
        var watts = (Gpu.Power + Cpu.Power + 60) / 0.9;
        _uLoad.SetValue(Math.Round(100 * watts / UpsRatedWatts), nowUtc);
        _uPower.SetValue(Math.Round(watts), nowUtc);
        _uIn.SetValue(114, nowUtc);
        _uOut.SetValue(114, nowUtc);
        _uBattery.SetValue(27.2, nowUtc);
        _uCharge.SetValue(100, nowUtc);
        _uRuntime.SetValue(Math.Round(6000 / watts), nowUtc);
        _uAc.SetValue(1, nowUtc);
        _uLow.SetValue(94, nowUtc);
        _uHigh.SetValue(140, nowUtc);
        _uOverload.SetValue(0, nowUtc);
        _uAvr.SetValue(0, nowUtc);

        _uOther.SetValue(Math.Round((Cpu.Power + 60) / 0.9), nowUtc);

        // 外接電源：電壓隨負載略降
        var psuVolts = 12.35 - (0.0008 * Gpu.Power);
        _pPower.SetValue(Math.Round(Gpu.Power, 1), nowUtc);
        _pLoad.SetValue(Math.Round(Gpu.Power / 8, 1), nowUtc);
        _pVolts.SetValue(Math.Round(psuVolts, 3), nowUtc);
        _pAmps.SetValue(Math.Round(Gpu.Power / psuVolts, 2), nowUtc);
    }

    private static void PublishFan(SimFanChannel fan, double duty, double rpm, DateTime nowUtc)
    {
        fan.DutySensor!.SetValue(Math.Round(duty), nowUtc);
        fan.RpmSensor!.SetValue(Math.Round(rpm), nowUtc);
    }

    private double Noise(double amplitude) => (_rng.NextDouble() - 0.5) * 2 * amplitude;

    internal static double Interp(double x, (double X, double Y)[] points)
    {
        if (x <= points[0].X)
        {
            return points[0].Y;
        }

        for (var i = 1; i < points.Length; i++)
        {
            if (x <= points[i].X)
            {
                var (x0, y0) = points[i - 1];
                var (x1, y1) = points[i];
                return y0 + ((y1 - y0) * (x - x0) / (x1 - x0));
            }
        }

        return points[^1].Y;
    }

    public void Dispose()
    {
    }

    private sealed class SimFanChannel : IFanChannel
    {
        private double? _commanded;

        public SimFanChannel(string id, string name, Device device, double min, bool allowsZero, Sensor rpm, Sensor duty)
        {
            Id = id;
            Name = name;
            Device = device;
            MinPercent = min;
            AllowsZero = allowsZero;
            RpmSensor = rpm;
            DutySensor = duty;
        }

        public string Id { get; }
        public string Name { get; }
        public Device Device { get; }
        public bool CanControl => true;
        public double MinPercent { get; }
        public double MaxPercent => 100;
        public bool AllowsZero { get; }
        public Sensor? RpmSensor { get; }
        public Sensor? DutySensor { get; }
        public bool IsSoftwareControlled => _commanded is not null;
        public double? LastCommandedPercent => _commanded;

        public double Effective(double autoPercent) => _commanded ?? autoPercent;

        public void SetPercent(double percent) =>
            _commanded = percent <= 0 && AllowsZero ? 0 : Math.Clamp(percent, MinPercent, MaxPercent);

        public void Release() => _commanded = null;
    }

    private sealed class SimPowerLimitChannel : IPowerLimitChannel
    {
        public SimPowerLimitChannel(Device device, double min, double max, double def, Sensor power)
        {
            Device = device;
            MinWatts = min;
            MaxWatts = max;
            DefaultWatts = def;
            StartupLimitWatts = def;
            CurrentLimitWatts = def;
            PowerSensor = power;
        }

        public string Id => $"{Device.Id}/power-limit";
        public string Name => $"{Device.Name} 功耗上限";
        public Device Device { get; }
        public bool CanControl => true;
        public double MinWatts { get; }
        public double MaxWatts { get; }
        public double DefaultWatts { get; }
        public double? CurrentLimitWatts { get; private set; }
        public double? StartupLimitWatts { get; }
        public Sensor? PowerSensor { get; }

        public void SetLimit(double watts) => CurrentLimitWatts = Math.Round(Math.Clamp(watts, MinWatts, MaxWatts));
    }

    private sealed class SimModeChannel : IPowerModeChannel
    {
        private static readonly (string Key, string Name, string Description, double Power)[] Modes =
        {
            ("turbo", "極致效能", "CPU 功耗上限 65 W", 65),
            ("comfort", "平衡", "CPU 功耗上限 45 W", 45),
            ("eco", "節能安靜", "CPU 功耗上限 28 W", 28),
        };

        public SimModeChannel(Device device)
        {
            Device = device;
            Options = Modes.Select(m => new PowerModeOption(m.Key, m.Name, m.Description)).ToList();
        }

        public string Id => $"{Device.Id}/mode";
        public string Name => "效能模式（模擬）";
        public string? Description => "模擬筆電的效能模式切換";
        public Device Device { get; }
        public bool CanControl => true;
        public IReadOnlyList<PowerModeOption> Options { get; }
        public string? CurrentKey { get; private set; } = "comfort";
        public string? StartupKey => "comfort";
        public double MaxPower => Modes.First(m => m.Key == CurrentKey).Power;

        public void SetMode(string key)
        {
            if (Modes.All(m => m.Key != key))
            {
                throw new ArgumentException(key);
            }

            CurrentKey = key;
        }
    }
}
