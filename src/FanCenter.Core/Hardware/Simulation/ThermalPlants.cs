namespace FanCenter.Core.Hardware.Simulation;

/// <summary>
/// RTX 3090 等級 GPU 的熱模型（集總參數 RC）：
/// <list type="bullet">
/// <item>散熱器節點：核心熱量與正面記憶體熱量 → 風扇強制對流 G(u)=G0+G1·u^0.8</item>
/// <item>記憶體接面節點：背面 GDDR6X 熱量，經背板弱散熱、與散熱器耦合</item>
/// <item>核心＝散熱器＋晶粒熱阻；熱點＝核心＋熱點熱阻</item>
/// <item>功耗上限壓低時整張卡變慢，記憶體流量（熱量）也同比下降</item>
/// </list>
/// 參數經過調整，重現 3090 的典型現象：AI／挖礦這類記憶體密集負載在原廠曲線下記憶體接面會破 100°C。
/// </summary>
public sealed class GpuThermalPlant
{
    private const double SubStep = 0.25;

    public double IdlePower { get; init; } = 28;
    public double CorePowerMax { get; init; } = 330;
    public double MemPowerBase { get; init; } = 15;
    public double MemPowerMax { get; init; } = 95;
    public double HeatsinkCapacity { get; init; } = 900;
    public double G0 { get; init; } = 4.0;
    public double G1 { get; init; } = 8.0;
    public double DieResistance { get; init; } = 0.045;
    public double HotSpotResistance { get; init; } = 0.032;
    public double MemCapacity { get; init; } = 140;
    public double MemCoupling { get; init; } = 0.7;
    public double MemG0 { get; init; } = 0.2;
    public double MemG1 { get; init; } = 0.45;
    public double MemBacksideShare { get; init; } = 0.75;
    public double MaxRpm { get; init; } = 3000;

    public double Ambient { get; set; } = 26;
    public double PowerLimit { get; set; } = 350;
    public double CoreLoad { get; set; }
    public double MemLoad { get; set; }

    /// <summary>風扇命令（0..1）。</summary>
    public double FanDuty { get; set; } = 0.3;

    public double Heatsink { get; private set; }
    public double Core { get; private set; }
    public double HotSpot { get; private set; }
    public double Memory { get; private set; }
    public double Power { get; private set; }
    public double EffectiveDuty { get; private set; }
    public double Rpm => EffectiveDuty * MaxRpm;
    public bool ThermalThrottle { get; private set; }
    public bool MemoryThrottle { get; private set; }

    public GpuThermalPlant()
    {
        Heatsink = Core = HotSpot = Memory = 34;
        Power = IdlePower;
        EffectiveDuty = 0.3;
    }

    public void Reset(double temperature)
    {
        Heatsink = Core = HotSpot = Memory = temperature;
        Power = IdlePower;
    }

    public void Step(double dt)
    {
        if (dt <= 0)
        {
            return;
        }

        var n = (int)Math.Ceiling(dt / SubStep);
        var h = dt / n;
        for (var i = 0; i < n; i++)
        {
            StepInternal(h);
        }
    }

    private void StepInternal(double h)
    {
        EffectiveDuty += (Math.Clamp(FanDuty, 0, 1) - EffectiveDuty) * (1 - Math.Exp(-h / 1.2));

        var corePower = CorePowerMax * CoreLoad;
        var memFull = MemPowerMax * MemLoad;
        var demand = IdlePower + corePower + MemPowerBase + memFull;

        var limit = PowerLimit;
        ThermalThrottle = HotSpot >= 104 || Core >= 92;
        if (ThermalThrottle)
        {
            limit = Math.Min(limit, Power * 0.9);
        }

        var perf = demand > limit ? Math.Max(0.05, limit / demand) : 1.0;
        MemoryThrottle = Memory >= 108;
        var memHeat = MemPowerBase + (memFull * perf * (MemoryThrottle ? 0.7 : 1.0));
        var target = IdlePower + (corePower * perf) + memHeat;
        Power += (target - Power) * (1 - Math.Exp(-h / 0.4));

        var memPart = Math.Min(memHeat, Power * 0.6);
        var corePart = Power - memPart;
        var uPow = Math.Pow(EffectiveDuty, 0.8);
        var g = G0 + (G1 * uPow);
        var gm = MemG0 + (MemG1 * uPow);
        var heatsinkIn = corePart + (memPart * (1 - MemBacksideShare));
        var memIn = memPart * MemBacksideShare;
        var coupling = MemCoupling * (Heatsink - Memory);

        Heatsink += h * (heatsinkIn - (g * (Heatsink - Ambient)) - coupling) / HeatsinkCapacity;
        Memory += h * (memIn + coupling - (gm * (Memory - Ambient))) / MemCapacity;
        var coreTarget = Heatsink + (corePart * DieResistance);
        Core += (coreTarget - Core) * (1 - Math.Exp(-h / 2.0));
        HotSpot = Core + (corePart * HotSpotResistance);
    }
}

/// <summary>筆電／桌機 CPU 的簡化熱模型（溫度尖峰較多）。</summary>
public sealed class CpuThermalPlant
{
    private const double SubStep = 0.25;

    public double IdlePower { get; init; } = 6;
    public double Capacity { get; init; } = 45;
    public double G0 { get; init; } = 0.35;
    public double G1 { get; init; } = 0.95;
    public double DieResistance { get; init; } = 0.25;
    public double MaxRpm { get; init; } = 5200;

    public double Ambient { get; set; } = 26;
    public double Load { get; set; }
    public double MaxPower { get; set; } = 45;
    public double FanDuty { get; set; } = 0.3;

    public double Heatsink { get; private set; } = 40;
    public double Temperature { get; private set; } = 42;
    public double Power { get; private set; } = 6;
    public double EffectiveDuty { get; private set; } = 0.3;
    public double Rpm => EffectiveDuty * MaxRpm;

    public void Step(double dt)
    {
        if (dt <= 0)
        {
            return;
        }

        var n = (int)Math.Ceiling(dt / SubStep);
        var h = dt / n;
        for (var i = 0; i < n; i++)
        {
            EffectiveDuty += (Math.Clamp(FanDuty, 0, 1) - EffectiveDuty) * (1 - Math.Exp(-h / 1.0));
            var target = IdlePower + ((MaxPower - IdlePower) * Load);
            if (Temperature >= 100)
            {
                target *= 0.85;
            }

            Power += (target - Power) * (1 - Math.Exp(-h / 0.3));
            var g = G0 + (G1 * Math.Pow(EffectiveDuty, 0.8));
            Heatsink += h * (Power - (g * (Heatsink - Ambient))) / Capacity;
            var dieTarget = Heatsink + (Power * DieResistance);
            Temperature += (dieTarget - Temperature) * (1 - Math.Exp(-h / 1.0));
        }
    }
}

public sealed record WorkloadPhase(double DurationSeconds, string Name, double GpuCore, double GpuMemory, double Cpu);

/// <summary>循環播放的負載腳本。</summary>
public sealed class WorkloadScript
{
    private readonly WorkloadPhase[] _phases;
    private readonly double _total;

    public WorkloadScript(IEnumerable<WorkloadPhase> phases)
    {
        _phases = phases.ToArray();
        _total = _phases.Sum(p => p.DurationSeconds);
    }

    public static WorkloadScript Demo { get; } = new(new[]
    {
        new WorkloadPhase(45, "閒置", 0.03, 0.05, 0.08),
        new WorkloadPhase(360, "遊戲", 0.92, 0.45, 0.45),
        new WorkloadPhase(60, "閒置", 0.03, 0.05, 0.06),
        new WorkloadPhase(600, "AI 推論（LLM）", 0.55, 0.95, 0.18),
        new WorkloadPhase(60, "閒置", 0.03, 0.05, 0.06),
        new WorkloadPhase(300, "3D 算圖", 1.0, 0.6, 0.85),
    });

    public IReadOnlyList<WorkloadPhase> Phases => _phases;

    public double TotalSeconds => _total;

    public WorkloadPhase At(double seconds)
    {
        var t = seconds % _total;
        foreach (var phase in _phases)
        {
            if (t < phase.DurationSeconds)
            {
                return phase;
            }

            t -= phase.DurationSeconds;
        }

        return _phases[^1];
    }
}
