using FanCenter.Core.Config;
using FanCenter.Core.Diagnostics;
using FanCenter.Core.Engine;
using FanCenter.Core.Hardware.Lhm;
using FanCenter.Core.Hardware.Msi;
using FanCenter.Core.Hardware.Nvidia;
using FanCenter.Core.Hardware.Simulation;
using FanCenter.Core.Hardware.Windows;

namespace FanCenter.Core.Hardware;

public static class ProviderFactory
{
    /// <summary>
    /// 實體硬體的 provider。順序有意義：LHM 先建立 CPU／GPU 裝置，
    /// NVML、能源計量、CPU 加速策略再掛到同一個裝置上。
    /// </summary>
    public static List<IHardwareProvider> CreateReal(ILogSink log, RecoveryJournal? journal, AppConfig config) => new()
    {
        new LhmProvider(log),
        new NvmlProvider(log),
        new MsiEcProvider(log, journal, config.EnableMsiEcControl),
        new EnergyMeterProvider(log),
        new CpuBoostPolicyProvider(log),
    };

    public static List<IHardwareProvider> CreateSimulated(double startOffsetSeconds = 0) => new()
    {
        new SimulatedProvider(startOffsetSeconds: startOffsetSeconds),
    };
}
