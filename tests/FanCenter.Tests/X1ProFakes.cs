using FanCenter.Core.Hardware;
using FanCenter.Core.Hardware.Amd;
using FanCenter.Core.Hardware.Minisforum;
using FanCenter.Core.Hardware.PawnIO;
using FanCenter.Core.Model;

namespace FanCenter.Tests;

/// <summary>假的 AI X1 Pro EC：256 位元組的記憶體，開機時是 BIOS 1.08 的轉速表與門檻溫度。</summary>
internal sealed class FakeEc : IEmbeddedController
{
    public FakeEc()
    {
        Load(X1ProEc.Main);
        Load(X1ProEc.Aux);
        Memory[X1ProEc.CpuTemperature] = 50;
        Memory[X1ProEc.SystemTemperature] = 40;
        Memory[X1ProEc.Unknown04] = 60;
        Memory[X1ProEc.Unknown06] = 35;
    }

    public byte[] Memory { get; } = new byte[256];

    public int Writes { get; private set; }

    public void Load(EcFanTable table, byte[]? duties = null)
    {
        for (var i = 0; i < table.DutyRegisters.Length; i++)
        {
            Memory[table.DutyRegisters[i]] = (duties ?? table.DefaultDuties)[i];
        }

        for (var i = 0; i < table.SignatureRegisters.Length; i++)
        {
            Memory[table.SignatureRegisters[i]] = table.Signature[i];
        }
    }

    /// <summary>下一次讀到這些位置時回傳錯的值，只發生一次（模擬和作業系統的 EC 存取交錯而讀錯）。</summary>
    public Dictionary<byte, byte> CorruptOnce { get; } = new();

    public byte[] Duties(EcFanTable table) => table.DutyRegisters.Select(r => Memory[r]).ToArray();

    public byte[] Read(IReadOnlyList<byte> registers) =>
        registers.Select(r => CorruptOnce.Remove(r, out var wrong) ? wrong : Memory[r]).ToArray();

    public void Write(IReadOnlyList<(byte Register, byte Value)> writes)
    {
        foreach (var (register, value) in writes)
        {
            Memory[register] = value;
            Writes++;
        }
    }

    public void Dispose()
    {
    }
}

/// <summary>假的 Strix Point SMU：PM table 開頭是三個上限與目前值，0x14／0x15／0x16 改上限（參數 mW）。</summary>
internal sealed class FakeSmu : IRyzenSmu
{
    public double Stapm { get; set; } = 54;

    public double Fast { get; set; } = 65;

    public double Slow { get; set; } = 60;

    public uint PmTableVersion { get; set; } = 0x5D0009;

    public uint Response { get; set; } = 1;

    public List<(uint Command, uint Argument)> Commands { get; } = new();

    public int CodeName { get; set; } = RyzenSmuProvider.StrixPointCodeName;

    public SmuLimits Limits => new(Stapm, Fast, Slow);

    public uint ResolvePmTable() => PmTableVersion;

    public float[] ReadPmTable(int count) =>
        new[] { (float)Stapm, (float)(Stapm * 0.8), (float)Fast, (float)(Fast * 0.9), (float)Slow, (float)(Slow * 0.85) }.Take(count).ToArray();

    public uint SendMp1(uint command, uint argument)
    {
        Commands.Add((command, argument));
        if (Response != 1)
        {
            return Response;
        }

        var watts = argument / 1000.0;
        switch (command)
        {
            case RyzenSmuProvider.CommandStapm:
                Stapm = watts;
                break;
            case RyzenSmuProvider.CommandFast:
                Fast = watts;
                break;
            case RyzenSmuProvider.CommandSlow:
                Slow = watts;
                break;
        }

        return 1;
    }

    public void Dispose()
    {
    }
}

/// <summary>
/// 假的 CPU、兩條記憶體模組（SPD 溫度）與一顆 NVMe SSD。記憶體模組可以設定成稍後才出現
/// （LibreHardwareMonitor 是在背景偵測 SPD，開機後幾秒才加入）。
/// </summary>
internal sealed class FakeThermalProvider : IHardwareProvider
{
    private HardwareRegistry? _registry;
    private Sensor? _cpu;
    private Sensor? _power;
    private Sensor? _ssd;
    private Sensor? _dimm1;
    private Sensor? _dimm2;

    public double Cpu { get; set; } = 55;

    public double CpuPower { get; set; } = 30;

    public double Dimm1 { get; set; } = 50;

    public double Dimm2 { get; set; } = 52;

    public double Ssd { get; set; } = 45;

    /// <summary>false：開啟時還沒有記憶體模組，第一次 <see cref="Update"/> 時才加入。</summary>
    public bool ModulesAtOpen { get; init; } = true;

    /// <summary>false：記憶體模組停止更新（讀不到 SPD）。</summary>
    public bool ModulesFresh { get; set; } = true;

    /// <summary>false：SSD 停止更新。</summary>
    public bool SsdFresh { get; set; } = true;

    public string CpuTempId => "cpu:amd-ryzen-ai-9-hx-370#0/temperature/0";

    public string CpuPowerId => "cpu:amd-ryzen-ai-9-hx-370#0/power/0";

    public string Name => "Fake thermal";

    public string Status => "ok";

    public bool IsActive => true;

    public string Dimm1Id => "memory:dimm-1/temperature/0";

    public string Dimm2Id => "memory:dimm-2/temperature/0";

    public string SsdId => "storage:t-force#0/disk/temp";

    public void Open(HardwareRegistry registry)
    {
        _registry = registry;
        var cpu = registry.GetOrAdd("cpu:amd-ryzen-ai-9-hx-370#0", "AMD Ryzen AI 9 HX 370", DeviceKind.Cpu);
        _cpu = Add(cpu, CpuTempId, "Core (Tctl/Tdie)", SensorKind.Temperature, SensorRole.CpuTemperature);
        _power = Add(cpu, CpuPowerId, "Package", SensorKind.Power, SensorRole.CpuPower);
        var ssd = registry.GetOrAdd("storage:t-force#0", "T-FORCE TM8FFE004T", DeviceKind.Storage);
        _ssd = Add(ssd, SsdId, "複合溫度 (Composite)", SensorKind.Temperature, SensorRole.StorageTemperature);
        if (ModulesAtOpen)
        {
            AddModules();
        }
    }

    public void Update(DateTime nowUtc)
    {
        if (_dimm1 is null)
        {
            AddModules();
        }

        _cpu!.SetValue(Cpu, nowUtc);
        _power!.SetValue(CpuPower, nowUtc);
        if (SsdFresh)
        {
            _ssd!.SetValue(Ssd, nowUtc);
        }

        if (ModulesFresh)
        {
            _dimm1!.SetValue(Dimm1, nowUtc);
            _dimm2!.SetValue(Dimm2, nowUtc);
        }
    }

    private void AddModules()
    {
        var registry = _registry!;
        var m1 = registry.GetOrAdd("memory:dimm-1", "Crucial - CT48G56C46S5 (#1)", DeviceKind.Memory);
        _dimm1 = Add(m1, Dimm1Id, "DIMM #1", SensorKind.Temperature, SensorRole.MemoryModuleTemperature);
        var m2 = registry.GetOrAdd("memory:dimm-2", "Crucial - CT48G56C46S5 (#2)", DeviceKind.Memory);
        _dimm2 = Add(m2, Dimm2Id, "DIMM #2", SensorKind.Temperature, SensorRole.MemoryModuleTemperature);
        registry.MarkChanged();
    }

    private Sensor Add(Device device, string id, string name, SensorKind kind, SensorRole role)
    {
        var sensor = new Sensor(id, name, kind, device, Name) { Role = role, RolePriority = 1 };
        device.Sensors.Add(sensor);
        return sensor;
    }

    public void Dispose()
    {
    }
}
