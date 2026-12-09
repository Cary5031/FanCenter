using FanCenter.Core.Control;
using FanCenter.Core.Hardware;
using FanCenter.Core.Model;

namespace FanCenter.Core.Config;

/// <summary>依硬體結構與感測器角色自動產生智慧控溫的預設設定。</summary>
public static class ConfigFactory
{
    public static FanConfig CreateSmart(IFanChannel fan, HardwareRegistry registry, AcousticProfile profile)
    {
        var config = new FanConfig
        {
            Mode = FanControlMode.Smart,
            MinPercent = DefaultMinimum(fan),
            MaxPercent = 100,
            ManualPercent = 50,
        };
        config.Smart.Profile = profile;
        config.Smart.Constraints.AddRange(DefaultConstraints(fan, registry, profile));
        config.Smart.HeatLoadAssist = IsChassisFan(fan);
        config.Curve.SensorId = config.Smart.Constraints.FirstOrDefault()?.SensorId;
        return config;
    }

    public static FanConfig CreateDefault(IFanChannel fan, HardwareRegistry registry)
    {
        var config = CreateSmart(fan, registry, AcousticProfile.Balanced);
        config.Mode = FanControlMode.Auto;
        return config;
    }

    /// <summary>
    /// 一鍵啟用智慧控溫：所有可控風扇切到智慧模式（保留使用者已調整的條件與轉速範圍），
    /// 可選擇同時把可調功耗上限切到智慧功耗調節。
    /// </summary>
    public static void EnableSmart(AppConfig config, HardwareRegistry registry, AcousticProfile profile, bool includePower)
    {
        foreach (var fan in registry.Fans.Where(f => f.CanControl))
        {
            if (config.Fans.TryGetValue(fan.Id, out var existing) && existing.Smart.Constraints.Count > 0)
            {
                existing.Mode = FanControlMode.Smart;
                ApplyProfile(existing.Smart, profile);
            }
            else
            {
                config.Fans[fan.Id] = CreateSmart(fan, registry, profile);
            }
        }

        if (!includePower)
        {
            return;
        }

        foreach (var channel in registry.PowerLimits.Where(p => p.CanControl))
        {
            if (!config.PowerLimits.TryGetValue(channel.Id, out var pc))
            {
                pc = new PowerLimitConfig();
                config.PowerLimits[channel.Id] = pc;
            }

            pc.Mode = PowerLimitMode.Smart;
        }
    }

    /// <summary>全部交還硬體自動控制（功耗上限改回不管理，引擎會還原為啟動時的值）。</summary>
    public static void DisableAll(AppConfig config)
    {
        foreach (var fan in config.Fans.Values)
        {
            fan.Mode = FanControlMode.Auto;
        }

        foreach (var pc in config.PowerLimits.Values)
        {
            pc.Mode = PowerLimitMode.Unmanaged;
        }
    }

    public static double DefaultMinimum(IFanChannel fan) => fan switch
    {
        // 宣告了冷卻對象的通道（例如 EC 轉速表）：最低值就是硬體預設的最低值，安靜時交給硬體的表
        { CoolingRoles.Count: > 0 } => fan.AllowsZero ? 0 : fan.MinPercent,
        _ => fan.Device.Kind switch
        {
            DeviceKind.Gpu => fan.AllowsZero ? 0 : fan.MinPercent,
            DeviceKind.Laptop => 20,
            _ => Math.Max(20, fan.AllowsZero ? 0 : fan.MinPercent),
        },
    };

    public static List<ThermalConstraintConfig> DefaultConstraints(IFanChannel fan, HardwareRegistry registry, AcousticProfile profile)
    {
        var list = new List<ThermalConstraintConfig>();
        var device = fan.Device;
        var name = fan.Name.ToLowerInvariant();

        if (fan.CoolingRoles is { Count: > 0 } roles)
        {
            AddCooling(list, roles, registry, device, profile);
            return list;
        }

        switch (device.Kind)
        {
            case DeviceKind.Gpu:
                AddGpu(list, device, profile, 0, useModel: true);
                break;

            case DeviceKind.Laptop:
            {
                // 筆電 CPU／GPU 共用熱導管：兩顆風扇都顧兩個熱源，各自以自己的熱源為主
                var isCpuFan = name.Contains("cpu");
                AddCpu(list, registry, device, profile, isCpuFan ? 0 : 5, useModel: true);
                var laptopGpu = registry.OfKind(DeviceKind.Gpu)
                    .FirstOrDefault(d => d.Name.Contains("Laptop", StringComparison.OrdinalIgnoreCase) && d.FindByRole(SensorRole.GpuCoreTemperature) is not null);
                if (laptopGpu is not null)
                {
                    var sensor = laptopGpu.FindByRole(SensorRole.GpuHotSpotTemperature) ?? laptopGpu.FindByRole(SensorRole.GpuCoreTemperature)!;
                    list.Add(Make(sensor, profile, isCpuFan ? 5 : 0, laptopGpu.FindByRole(SensorRole.GpuPower), null, useModel: true));
                }
                else if (device.FindByRole(SensorRole.GpuCoreTemperature) is { } ecGpu)
                {
                    list.Add(Make(ecGpu, profile, isCpuFan ? 5 : 0, null, null, useModel: false));
                }

                break;
            }

            default:
            {
                var cpuOnly = !IsChassisFan(fan);
                AddCpu(list, registry, device, profile, cpuOnly ? 0 : 5, useModel: cpuOnly);
                if (!cpuOnly)
                {
                    // 機殼風扇協助獨顯：目標放寬 3°C，GPU 自己的風扇壓不住（到上限）時才出力
                    foreach (var gpu in DiscreteGpus(registry))
                    {
                        AddGpu(list, gpu, profile, 3, useModel: false);
                    }
                }

                break;
            }
        }

        return list;
    }

    /// <summary>機殼風扇：主機板／控制器上、不是 CPU 散熱器或水冷泵的風扇。</summary>
    public static bool IsChassisFan(IFanChannel fan)
    {
        // 宣告了冷卻對象的風扇（例如迷你主機的副風扇只吹記憶體與 SSD）不是一般的機殼排風扇
        if (fan.Device.Kind is DeviceKind.Gpu or DeviceKind.Laptop || fan.CoolingRoles is { Count: > 0 })
        {
            return false;
        }

        var name = fan.Name.ToLowerInvariant();
        return !(name.Contains("cpu") || name.Contains("pump") || name.Contains("aio"));
    }

    public static IEnumerable<Device> DiscreteGpus(HardwareRegistry registry) =>
        registry.OfKind(DeviceKind.Gpu).Where(d =>
            d.FindByRole(SensorRole.GpuHotSpotTemperature) is not null || d.FindByRole(SensorRole.GpuMemoryTemperature) is not null);

    /// <summary>切換聲學設定檔：依角色重算目標溫度（保留使用者的偏移）。</summary>
    public static void ApplyProfile(SmartConfig smart, AcousticProfile profile)
    {
        smart.Profile = profile;
        foreach (var c in smart.Constraints)
        {
            var (target, critical) = SmartTuningTable.Targets(c.Role, profile);
            c.Target = target + c.TargetOffset;
            c.Critical = critical;
        }
    }

    /// <summary>使用者直接修改目標溫度時更新偏移量。</summary>
    public static void SetTarget(ThermalConstraintConfig constraint, double target, AcousticProfile profile)
    {
        var (baseTarget, _) = SmartTuningTable.Targets(constraint.Role, profile);
        constraint.Target = target;
        constraint.TargetOffset = target - baseTarget;
    }

    private static void AddGpu(List<ThermalConstraintConfig> list, Device gpu, AcousticProfile profile, double offset, bool useModel)
    {
        var power = gpu.FindByRole(SensorRole.GpuPower);
        var memLoad = gpu.FindByRole(SensorRole.GpuMemoryControllerLoad);
        var hot = gpu.FindByRole(SensorRole.GpuHotSpotTemperature);
        var mem = gpu.FindByRole(SensorRole.GpuMemoryTemperature);
        var core = gpu.FindByRole(SensorRole.GpuCoreTemperature);
        // 三個條件都帶記憶體控制器負載：記憶體溫度靠它區分 AI／遊戲，
        // 熱點與核心則用它校正「板卡功耗有多少花在記憶體」
        if (hot is not null)
        {
            list.Add(Make(hot, profile, offset, power, memLoad, useModel));
        }

        if (mem is not null)
        {
            list.Add(Make(mem, profile, offset, power, memLoad, useModel));
        }

        if (core is not null)
        {
            list.Add(Make(core, profile, offset, power, memLoad, useModel));
        }
    }

    /// <summary>
    /// 依風扇宣告的冷卻角色產生條件：CPU 溫度一個條件；記憶體模組每條一個（以 CPU 封裝功耗前饋，
    /// APU 的記憶體控制器與內顯都在封裝裡）；儲存裝置每顆一個（只看複合溫度，不用學習模型）。
    /// </summary>
    private static void AddCooling(List<ThermalConstraintConfig> list, IReadOnlyList<SensorRole> roles, HardwareRegistry registry, Device fanDevice, AcousticProfile profile)
    {
        var cpuPower = registry.FirstOfKind(DeviceKind.Cpu)?.FindByRole(SensorRole.CpuPower);
        foreach (var role in roles.Distinct())
        {
            switch (role)
            {
                case SensorRole.CpuTemperature:
                    // CPU 裝置上的感測器（LHM）優先：開啟時它可能還沒有讀數，不要因此選到 EC 的整數溫度
                    if ((registry.FirstOfKind(DeviceKind.Cpu)?.FindByRole(role) ?? BestCpuTemperature(registry, fanDevice)) is { } cpuTemp)
                    {
                        list.Add(Make(cpuTemp, profile, 0, cpuPower, null, useModel: true));
                    }

                    break;

                case SensorRole.GpuHotSpotTemperature or SensorRole.GpuMemoryTemperature or SensorRole.GpuCoreTemperature:
                    foreach (var gpu in registry.OfKind(DeviceKind.Gpu))
                    {
                        if (gpu.FindByRole(role) is { } sensor && list.All(c => c.SensorId != sensor.Id))
                        {
                            list.Add(Make(sensor, profile, 0, gpu.FindByRole(SensorRole.GpuPower), gpu.FindByRole(SensorRole.GpuMemoryControllerLoad), useModel: false));
                        }
                    }

                    break;

                case SensorRole.MemoryModuleTemperature:
                    foreach (var sensor in SensorsPerDevice(registry, role))
                    {
                        list.Add(Make(sensor, profile, 0, cpuPower, null, useModel: true));
                    }

                    break;

                default:
                    foreach (var sensor in SensorsPerDevice(registry, role))
                    {
                        list.Add(Make(sensor, profile, 0, null, null, useModel: false));
                    }

                    break;
            }
        }
    }

    /// <summary>每個裝置上該角色優先序最高的感測器（依名稱排序，讓 DIMM #1、#2 的順序固定）。</summary>
    private static IEnumerable<Sensor> SensorsPerDevice(HardwareRegistry registry, SensorRole role) =>
        registry.Devices
            .Where(d => d.PollingEnabled)
            .Select(d => d.FindByRole(role))
            .OfType<Sensor>()
            .OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(s => s.Device.Name, StringComparer.OrdinalIgnoreCase);

    private static void AddCpu(List<ThermalConstraintConfig> list, HardwareRegistry registry, Device fanDevice, AcousticProfile profile, double offset, bool useModel)
    {
        var cpuDevice = registry.FirstOfKind(DeviceKind.Cpu);
        var temp = BestCpuTemperature(registry, fanDevice);
        if (temp is null)
        {
            return;
        }

        var power = cpuDevice?.FindByRole(SensorRole.CpuPower);
        list.Add(Make(temp, profile, offset, power, null, useModel));
    }

    /// <summary>CPU 溫度來源優先序：CPU 裝置上的感測器（LHM，需要 PawnIO）→ 筆電 EC。</summary>
    public static Sensor? BestCpuTemperature(HardwareRegistry registry, Device? preferred = null)
    {
        var candidates = registry.Sensors.Where(s => s.Role == SensorRole.CpuTemperature).ToList();
        return candidates
            .Where(s => s.Value.HasValue)
            .OrderBy(s => s.Device.Kind == DeviceKind.Cpu ? 0 : 1)
            .ThenBy(s => s.RolePriority)
            .FirstOrDefault()
            ?? candidates.Where(s => preferred is not null && s.Device == preferred).OrderBy(s => s.RolePriority).FirstOrDefault()
            ?? candidates.OrderBy(s => s.RolePriority).FirstOrDefault();
    }

    private static ThermalConstraintConfig Make(Sensor sensor, AcousticProfile profile, double offset, Sensor? power, Sensor? load, bool useModel)
    {
        var (target, critical) = SmartTuningTable.Targets(sensor.Role, profile);
        return new ThermalConstraintConfig
        {
            SensorId = sensor.Id,
            Role = sensor.Role,
            Label = LabelFor(sensor),
            Target = target + offset,
            Critical = critical,
            TargetOffset = offset,
            PowerSensorId = power?.Id,
            LoadSensorId = load?.Id,
            UseModel = useModel,
        };
    }

    /// <summary>精簡的裝置名稱（去掉廠牌前綴），用於標籤與訊息。</summary>
    public static string ShortDeviceName(Device device) => device.Name
        .Replace("NVIDIA GeForce ", string.Empty, StringComparison.OrdinalIgnoreCase)
        .Replace("AMD Radeon ", string.Empty, StringComparison.OrdinalIgnoreCase)
        .Replace("模擬 GPU · ", string.Empty, StringComparison.Ordinal);

    public static string LabelFor(Sensor sensor)
    {
        var device = ShortDeviceName(sensor.Device);
        return sensor.Role switch
        {
            SensorRole.GpuHotSpotTemperature => $"{device} 熱點",
            SensorRole.GpuMemoryTemperature => $"{device} 記憶體接面",
            SensorRole.GpuCoreTemperature => $"{device} 核心",
            SensorRole.CpuTemperature => sensor.Device.Kind == DeviceKind.Laptop ? "CPU（EC）" : "CPU",
            SensorRole.MemoryModuleTemperature => $"記憶體 {sensor.Name}",
            SensorRole.StorageTemperature => $"SSD {device}",
            _ => sensor.Name,
        };
    }
}
