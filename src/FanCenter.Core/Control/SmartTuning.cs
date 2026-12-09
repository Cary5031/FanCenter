using FanCenter.Core.Config;
using FanCenter.Core.Model;

namespace FanCenter.Core.Control;

/// <summary>
/// 每種溫度角色的控制參數。熱點反應快、雜訊大；記憶體接面熱慣性大、解析度粗、
/// 而且會在負載結束後持續「熱浸」上升，因此預測視窗長、比例增益高、積分慢。
/// </summary>
public sealed record SmartTuning(
    double Kp,
    double Ki,
    double FilterTau,
    double SlopeWindow,
    double Lookahead,
    double PredictWeight,
    double SteadyWindow,
    double SteadyMaxStd,
    double SteadyMaxSlope,
    double PowerHoldSeconds,
    double TimeConstant);

public static class SmartTuningTable
{
    public static SmartTuning For(SensorRole role) => role switch
    {
        SensorRole.GpuHotSpotTemperature => new(2.5, 0.10, 1.5, 8, 10, 0.7, 25, 0.8, 0.03, 20, 60),
        SensorRole.GpuCoreTemperature => new(2.5, 0.08, 3.0, 12, 10, 0.6, 25, 0.7, 0.03, 20, 70),
        SensorRole.GpuMemoryTemperature => new(3.5, 0.05, 4.0, 40, 120, 1.0, 60, 1.2, 0.012, 60, 120),
        SensorRole.CpuTemperature => new(1.6, 0.08, 3.0, 8, 4, 0.4, 20, 1.5, 0.05, 15, 30),
        _ => new(2.0, 0.08, 2.5, 10, 6, 0.5, 30, 1.0, 0.03, 20, 60),
    };

    /// <summary>
    /// 熱模型先驗。熱點／核心的記憶體負載係數可以是負的：同樣的板卡功耗下，
    /// 記憶體吃重（AI、挖礦）的負載有更多功耗花在顯示記憶體，核心反而比較不熱。
    /// </summary>
    public static ThermalPrior PriorFor(SensorRole role) => role switch
    {
        SensorRole.GpuHotSpotTemperature => new(48, 0, 0, 400, 900, 36, MemoryFloorRatio: -1.5),
        SensorRole.GpuCoreTemperature => new(38, 0, 0, 400, 900, 36, MemoryFloorRatio: -1.5),
        SensorRole.GpuMemoryTemperature => new(32, 120, 0, 400, 3600, 36),
        SensorRole.CpuTemperature => new(150, 0, 0, 10000, 25, 64),
        _ => new(40, 0, 0, 1600, 25, 36),
    };

    /// <summary>
    /// 各聲學設定檔的預設目標溫度與臨界溫度。參考：NVIDIA GPU Boost 的溫度目標是「核心」83°C，
    /// 熱點通常比核心高 10–15°C、約 105–110°C 降頻；GDDR6X 記憶體約 110°C 降頻，長期建議 95°C 以下。
    /// </summary>
    public static (double Target, double Critical) Targets(SensorRole role, AcousticProfile profile)
    {
        var (quiet, balanced, performance, critical) = role switch
        {
            SensorRole.GpuHotSpotTemperature => (92.0, 88.0, 83.0, 102.0),
            SensorRole.GpuMemoryTemperature => (98.0, 94.0, 88.0, 106.0),
            SensorRole.GpuCoreTemperature => (82.0, 78.0, 72.0, 90.0),
            SensorRole.CpuTemperature => (90.0, 85.0, 78.0, 98.0),
            SensorRole.SystemTemperature => (45.0, 40.0, 36.0, 60.0),
            SensorRole.StorageTemperature => (60.0, 55.0, 50.0, 70.0),
            _ => (80.0, 75.0, 70.0, 95.0),
        };
        var target = profile switch
        {
            AcousticProfile.Quiet => quiet,
            AcousticProfile.Performance => performance,
            _ => balanced,
        };
        return (target, critical);
    }

    /// <summary>不論控制模式，裝置溫度到達此值即強制全速（最後防線）。</summary>
    public static double HardLimit(SensorRole role) => role switch
    {
        SensorRole.GpuHotSpotTemperature => 104,
        SensorRole.GpuMemoryTemperature => 108,
        SensorRole.GpuCoreTemperature => 92,
        SensorRole.CpuTemperature => 100,
        _ => double.PositiveInfinity,
    };

    /// <summary>聲學參數：升速率、降速率（%/秒）、降速延遲（秒）。</summary>
    public static (double RampUp, double RampDown, double SpinDownDelay) Acoustics(AcousticProfile profile) => profile switch
    {
        AcousticProfile.Quiet => (4, 0.8, 30),
        AcousticProfile.Performance => (15, 2.5, 10),
        _ => (8, 1.5, 20),
    };
}
