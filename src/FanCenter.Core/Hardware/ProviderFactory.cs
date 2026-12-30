using FanCenter.Core.Config;
using FanCenter.Core.Diagnostics;
using FanCenter.Core.Engine;
using FanCenter.Core.Hardware.Amd;
using FanCenter.Core.Hardware.Dell;
using FanCenter.Core.Hardware.Lhm;
using FanCenter.Core.Hardware.Minisforum;
using FanCenter.Core.Hardware.Msi;
using FanCenter.Core.Hardware.Nvidia;
using FanCenter.Core.Hardware.Simulation;
using FanCenter.Core.Hardware.Ups;
using FanCenter.Core.Hardware.Windows;

namespace FanCenter.Core.Hardware;

public static class ProviderFactory
{
    /// <summary>
    /// 實體硬體的 provider。順序有意義：LHM 先建立 CPU／GPU／主機板裝置，
    /// NVML、AMD 驅動讀數、Ryzen SMU、能源計量、CPU 加速策略、Minisforum EC、Dell DDV 再掛到同一個裝置上。
    /// </summary>
    /// <param name="powerRailsPath">顯示卡接頭電阻基準的存檔位置（見 <see cref="ConfigStore.PowerRailsPath"/>）；null 表示不讀也不寫。</param>
    /// <param name="powerRailsReadOnly">只讀取接頭電阻基準，不寫入（命令列工具）。</param>
    /// <param name="upsEventsPath">供電異常紀錄的存檔位置（見 <see cref="ConfigStore.UpsEventsPath"/>）；null 表示不讀也不寫。</param>
    public static List<IHardwareProvider> CreateReal(ILogSink log, RecoveryJournal? journal, AppConfig config, string? powerRailsPath = null, bool powerRailsReadOnly = false, string? upsEventsPath = null)
    {
        // EC 風扇與 CPU 功耗上限共用同一個協調對象：X1Pro-FanControl 在執行時兩者都只監看
        var peer = new X1ProFanControlPeer();
        return new()
        {
            new LhmProvider(log),
            new NvmlProvider(log, powerRailsPath, powerRailsReadOnly),
            new AdlPmLogProvider(log),
            new NvmeStorageProvider(log),
            new MsiEcProvider(log, journal, config.EnableMsiEcControl),
            new MinisforumEcProvider(log, config.EnableMinisforumEcControl, peer),
            new DellDdvProvider(log),
            new RyzenSmuProvider(log, journal, config.EnableRyzenSmuControl, peer),
            new EnergyMeterProvider(log),
            new CpuBoostPolicyProvider(log),
            new AcpiThermalZoneProvider(log),
            new UpsProvider(log, upsEventsPath),
            new ExternalPsuProvider(log, config),
        };
    }

    public static List<IHardwareProvider> CreateSimulated(double startOffsetSeconds = 0) => new()
    {
        new SimulatedProvider(startOffsetSeconds: startOffsetSeconds),
    };
}
