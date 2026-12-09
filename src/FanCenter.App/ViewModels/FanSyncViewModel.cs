using CommunityToolkit.Mvvm.ComponentModel;
using FanCenter.App.Controls;
using FanCenter.App.Infrastructure;
using FanCenter.Core.Config;
using FanCenter.Core.Engine;

namespace FanCenter.App.ViewModels;

/// <summary>
/// 雙風扇同步（筆電 CPU／GPU 風扇共用散熱模組）：設定與即時狀態。
/// 同組的風扇共用同一個實例，在任一個風扇的頁面修改，另一個風扇看到的也一樣。
/// </summary>
public sealed partial class FanSyncViewModel : ObservableObject
{
    private readonly AppHost _host;
    private bool _loading;

    [ObservableProperty]
    private bool _enabled = true;

    [ObservableProperty]
    private double _cpuThreshold = 85;

    [ObservableProperty]
    private double _gpuThreshold = 85;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Description))]
    private double _hysteresis = 5;

    [ObservableProperty]
    private string _stateText = "待命";

    [ObservableProperty]
    private Tone _stateTone = Tone.Mute;

    [ObservableProperty]
    private string _status = string.Empty;

    public FanSyncViewModel(AppHost host, string groupId)
    {
        _host = host;
        GroupId = groupId;
    }

    /// <summary>散熱模組所在裝置的 Id。</summary>
    public string GroupId { get; }

    public string Description =>
        $"筆電的 CPU 與 GPU 風扇共用同一組熱導管與散熱鰭片。任一溫度持續超過門檻 {ControlEngine.FanSyncConfirmSeconds:0} 秒，" +
        $"較慢的風扇就跟上較快的風扇，兩個風扇以相同轉速運轉；CPU 與 GPU 都持續 {ControlEngine.FanSyncReleaseSeconds:0} 秒低於門檻 −{Hysteresis:0}°C 才解除。" +
        "只影響手動、曲線與智慧控溫模式的風扇；同步只會提高轉速，也不超過各風扇的最高轉速。";

    partial void OnEnabledChanged(bool value) => Edit(s => s.Enabled = value);

    partial void OnCpuThresholdChanged(double value) => Edit(s => s.CpuThreshold = Math.Round(value));

    partial void OnGpuThresholdChanged(double value) => Edit(s => s.GpuThreshold = Math.Round(value));

    private void Edit(Action<FanSyncConfig> change)
    {
        if (_loading)
        {
            return;
        }

        _host.Mutate((c, _) => change(c.FanSync ??= new FanSyncConfig()));
    }

    public void Load(AppConfig config)
    {
        _loading = true;
        try
        {
            var sync = config.FanSync ?? new FanSyncConfig();
            Enabled = sync.Enabled;
            CpuThreshold = sync.CpuThreshold;
            GpuThreshold = sync.GpuThreshold;
            Hysteresis = sync.Hysteresis;
        }
        finally
        {
            _loading = false;
        }
    }

    public void Update(EngineSnapshot snapshot)
    {
        var state = snapshot.FanSyncs.FirstOrDefault(s => string.Equals(s.GroupId, GroupId, StringComparison.OrdinalIgnoreCase));
        if (state is null)
        {
            (StateText, StateTone, Status) = ("--", Tone.Mute, string.Empty);
            return;
        }

        Status = state.Status;
        (StateText, StateTone) = !state.Enabled ? ("已關閉", Tone.Mute)
            : state.Active ? ("同步中", Tone.Amber)
            : state.Ready ? ("待命", Tone.Teal)
            : ("未生效", Tone.Mute);
    }
}
