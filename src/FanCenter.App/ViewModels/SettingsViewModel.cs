using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Reflection;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FanCenter.App.Controls;
using FanCenter.App.Infrastructure;
using FanCenter.Core.Config;
using FanCenter.Core.Diagnostics;
using FanCenter.Core.Engine;
using FanCenter.Core.Hardware.Nvidia;

namespace FanCenter.App.ViewModels;

/// <summary>設定頁。</summary>
public sealed partial class SettingsViewModel : ObservableObject, IPage
{
    private const int MaxLogRows = 200;
    private readonly AppHost _host;
    private bool _loading;

    /// <summary>各張顯示卡的「接頭電阻基準學習進度」感測器（顯示卡名稱、感測器 Id）。</summary>
    private List<(string Gpu, string SensorId)> _railBaselines = new();

    [ObservableProperty]
    private double _pollIntervalMs = 1000;

    [ObservableProperty]
    private double _ambientTemperature = 26;

    [ObservableProperty]
    private bool _learningEnabled = true;

    [ObservableProperty]
    private bool _restorePowerOnExit = true;

    [ObservableProperty]
    private bool _enableMsiEcControl;

    [ObservableProperty]
    private bool _enableMinisforumEcControl = true;

    [ObservableProperty]
    private bool _enableRyzenSmuControl = true;

    [ObservableProperty]
    private bool _externalPsuEnabled;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ExternalPsuRatedText))]
    private double _externalPsuRatedWatts;

    [ObservableProperty]
    private bool _externalPsuOnUps;

    [ObservableProperty]
    private bool _minimizeToTray = true;

    [ObservableProperty]
    private bool _startMinimized;

    [ObservableProperty]
    private bool _statusApiEnabled;

    [ObservableProperty]
    private int _statusApiPort = AppConfig.DefaultStatusApiPort;

    [ObservableProperty]
    private string _statusApiState = string.Empty;

    [ObservableProperty]
    private bool _autostart;

    [ObservableProperty]
    private string _autostartMessage = string.Empty;

    [ObservableProperty]
    private string _modelText = string.Empty;

    [ObservableProperty]
    private bool _restartNeeded;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanInstallPawnIo))]
    [NotifyCanExecuteChangedFor(nameof(InstallPawnIoCommand))]
    private bool _pawnIoInstalled;

    [ObservableProperty]
    private string _pawnIoStatus = string.Empty;

    [ObservableProperty]
    private bool _showRailMonitor;

    [ObservableProperty]
    private string _railMonitorStatus = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanInstallPawnIo))]
    [NotifyCanExecuteChangedFor(nameof(InstallPawnIoCommand))]
    private bool _pawnIoBusy;

    public SettingsViewModel(AppHost host)
    {
        _host = host;
        foreach (var entry in host.Log.Recent.Reverse().Take(MaxLogRows))
        {
            Logs.Add(new LogRowViewModel(entry));
        }

        host.Log.EntryAdded += entry => Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            Logs.Insert(0, new LogRowViewModel(entry));
            while (Logs.Count > MaxLogRows)
            {
                Logs.RemoveAt(Logs.Count - 1);
            }
        });

        if (!host.Simulated)
        {
            _loading = true;
            Autostart = Infrastructure.Autostart.IsEnabled();
            _loading = false;
            RefreshPawnIo();
        }
    }

    /// <summary>實體硬體模式才顯示 PawnIO 驅動列。</summary>
    public bool ShowPawnIo => !_host.Simulated;

    public bool CanInstallPawnIo => ShowPawnIo && !PawnIoInstalled && !PawnIoBusy && PawnIoSetup.IsBundled;

    public ObservableCollection<ProviderRowViewModel> Providers { get; } = new();

    public ObservableCollection<LogRowViewModel> Logs { get; } = new();

    public bool CanAutostart => !_host.Simulated;

    public string DataDirectory => _host.Store.Directory;

    public string VersionText => $"版本 {Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "1.0.0"} · .NET {Environment.Version.ToString(2)}"
                                 + (_host.Simulated ? " · 模擬硬體" : string.Empty);

    public string PollIntervalText => $"{PollIntervalMs / 1000:0.0#} 秒";

    /// <summary>結束整個程式（由 App 處理）。</summary>
    public event Action? ExitRequested;

    partial void OnPollIntervalMsChanged(double value)
    {
        OnPropertyChanged(nameof(PollIntervalText));
        Edit(c => c.PollIntervalMs = (int)Math.Round(value));
    }

    partial void OnAmbientTemperatureChanged(double value) => Edit(c => c.AmbientTemperature = Math.Round(value));

    partial void OnLearningEnabledChanged(bool value) => Edit(c => c.LearningEnabled = value);

    partial void OnRestorePowerOnExitChanged(bool value) => Edit(c => c.RestorePowerOnExit = value);

    partial void OnEnableMsiEcControlChanged(bool value)
    {
        if (!_loading)
        {
            RestartNeeded = true;
        }

        Edit(c => c.EnableMsiEcControl = value);
    }

    partial void OnEnableMinisforumEcControlChanged(bool value)
    {
        if (!_loading)
        {
            RestartNeeded = true;
        }

        Edit(c => c.EnableMinisforumEcControl = value);
    }

    partial void OnEnableRyzenSmuControlChanged(bool value)
    {
        if (!_loading)
        {
            RestartNeeded = true;
        }

        Edit(c => c.EnableRyzenSmuControl = value);
    }

    public string ExternalPsuRatedText => ExternalPsuRatedWatts > 0 ? $"{ExternalPsuRatedWatts:0} W" : "未設定";

    partial void OnExternalPsuEnabledChanged(bool value) => EditExternalPsu(c => c.ExternalPsuEnabled = value);

    partial void OnExternalPsuRatedWattsChanged(double value) => EditExternalPsu(c => c.ExternalPsuRatedWatts = value > 0 ? (int)Math.Round(value) : null);

    partial void OnExternalPsuOnUpsChanged(bool value) => EditExternalPsu(c => c.ExternalPsuOnUps = value);

    private void EditExternalPsu(Action<AppConfig> change)
    {
        if (!_loading)
        {
            RestartNeeded = true;
        }

        Edit(change);
    }

    partial void OnMinimizeToTrayChanged(bool value) => Edit(c => c.MinimizeToTray = value);

    partial void OnStartMinimizedChanged(bool value) => Edit(c => c.StartMinimized = value);

    partial void OnStatusApiEnabledChanged(bool value) => Edit(c => c.StatusApiEnabled = value);

    partial void OnStatusApiPortChanged(int value) => OnPropertyChanged(nameof(StatusApiHint));

    public string StatusApiHint =>
        $"在 http://127.0.0.1:{StatusApiPort}/api/status 提供唯讀的感測器、風扇、功耗與警示資料，給狀態網頁（FanCenter.Web）使用。"
        + "只接受這台電腦本身的連線，不能修改任何設定；要從外部查看，請透過狀態網頁（有登入驗證）。連接埠可在 config.json 的 StatusApiPort 修改。";

    partial void OnAutostartChanged(bool value)
    {
        if (_loading || !CanAutostart)
        {
            return;
        }

        var (ok, message) = value ? Infrastructure.Autostart.Enable() : Infrastructure.Autostart.Disable();
        AutostartMessage = message;
        if (!ok)
        {
            _loading = true;
            Autostart = !value;
            _loading = false;
        }
    }

    [RelayCommand]
    private void ResetLearning()
    {
        var answer = MessageBox.Show(
            "清除所有學習到的熱模型？\n智慧控溫會改用預設模型，並在使用中重新學習這台電腦的散熱特性。",
            "FanCenter",
            MessageBoxButton.OKCancel,
            MessageBoxImage.Question);
        if (answer == MessageBoxResult.OK)
        {
            _host.Engine.ResetLearning();
        }
    }

    [RelayCommand(CanExecute = nameof(CanInstallPawnIo))]
    private async Task InstallPawnIo()
    {
        PawnIoBusy = true;
        PawnIoStatus = $"正在安裝內附的 PawnIO {PawnIoSetup.BundledVersion}…";
        var result = await Task.Run(PawnIoSetup.Install);
        PawnIoBusy = false;
        RefreshPawnIo();
        if (result.Ok)
        {
            _host.Log.Info(result.Message);
        }
        else
        {
            _host.Log.Warn(result.Message);
            MessageBox.Show(result.Message, "FanCenter", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (result.RebootRequired)
        {
            MessageBox.Show(result.Message + "。", "FanCenter", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var answer = MessageBox.Show(
            "PawnIO 已安裝。\n重新啟動 FanCenter 後才會讀取 CPU 核心溫度與主機板風扇，要現在重新啟動嗎？",
            "FanCenter",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (answer == MessageBoxResult.Yes)
        {
            Restart();
        }
    }

    /// <summary>啟動新的 FanCenter（等這個行程結束後才接手硬體），再結束目前的程式。</summary>
    private void Restart()
    {
        try
        {
            Process.Start(new ProcessStartInfo(Environment.ProcessPath!, $"--wait-pid {Environment.ProcessId}") { UseShellExecute = false });
            ExitRequested?.Invoke();
        }
        catch (Exception ex)
        {
            _host.Log.Warn("重新啟動 FanCenter 失敗，請手動重新啟動", ex);
        }
    }

    private void RefreshPawnIo()
    {
        PawnIoInstalled = PawnIoSetup.IsInstalled;
        PawnIoStatus = PawnIoSetup.StatusText;
    }

    [RelayCommand]
    private void OpenDataFolder() => OpenFolder(_host.Store.Directory);

    [RelayCommand]
    private void OpenLogFolder() => OpenFolder(_host.Store.LogDirectory);

    [RelayCommand]
    private void Exit() => ExitRequested?.Invoke();

    private static void OpenFolder(string path)
    {
        try
        {
            System.IO.Directory.CreateDirectory(path);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
        }
        catch (Exception)
        {
        }
    }

    private void Edit(Action<AppConfig> change)
    {
        if (!_loading)
        {
            _host.Mutate((c, _) => change(c));
        }
    }

    public void Rebuild(HardwareLayout layout, AppConfig config)
    {
        _railBaselines = layout.Devices
            .SelectMany(d => d.Sensors.Where(s => s.Id.EndsWith("/nvapi/rail-baseline", StringComparison.Ordinal)).Select(s => (d.Name, s.Id)))
            .ToList();
        ShowRailMonitor = _railBaselines.Count > 0;
        Providers.Clear();
        foreach (var p in layout.Providers)
        {
            Providers.Add(new ProviderRowViewModel(p.Name, p.Status, p.Active ? Tone.Teal : Tone.Mute, p.Active ? "運作中" : "未啟用"));
        }

        ApplyConfig(config, reload: true);
    }

    public void ApplyConfig(AppConfig config, bool reload)
    {
        if (!reload)
        {
            return;
        }

        _loading = true;
        try
        {
            PollIntervalMs = config.PollIntervalMs;
            AmbientTemperature = config.AmbientTemperature;
            LearningEnabled = config.LearningEnabled;
            RestorePowerOnExit = config.RestorePowerOnExit;
            EnableMsiEcControl = config.EnableMsiEcControl;
            EnableMinisforumEcControl = config.EnableMinisforumEcControl;
            EnableRyzenSmuControl = config.EnableRyzenSmuControl;
            ExternalPsuEnabled = config.ExternalPsuEnabled;
            ExternalPsuRatedWatts = config.ExternalPsuRatedWatts ?? 0;
            ExternalPsuOnUps = config.ExternalPsuOnUps;
            MinimizeToTray = config.MinimizeToTray;
            StartMinimized = config.StartMinimized;
            StatusApiEnabled = config.StatusApiEnabled;
            StatusApiPort = config.StatusApiPort;
        }
        finally
        {
            _loading = false;
        }
    }

    public void Update(EngineSnapshot snapshot)
    {
        var count = _host.Models.Count;
        ModelText = count == 0 ? "尚未學習任何熱模型" : $"已保存 {count} 個熱模型";
        StatusApiState = _host.StatusApi.StateText;
        if (ShowRailMonitor)
        {
            RailMonitorStatus = string.Join("\n", _railBaselines.Select(r => RailStatusText(r.Gpu, snapshot.Value(r.SensorId))));
        }
    }

    internal static string RailStatusText(string gpu, double? progress) => progress switch
    {
        null => $"{gpu}：沒有讀數（顯示卡休眠中或停止讀取）",
        >= 100 => $"{gpu}：已學會基準，持續比對各路接頭的電阻",
        double p => $"{gpu}：學習基準中 {p:0}%（需要顯示卡高負載時的資料）",
    };

    [RelayCommand]
    private void ResetRailBaselines()
    {
        var answer = MessageBox.Show(
            "重設顯示卡供電接頭的電阻基準？\n換過或重新插拔電源線之後才需要重設。重設後要等顯示卡再跑一陣子高負載，才會重新開始比對。",
            "FanCenter",
            MessageBoxButton.OKCancel,
            MessageBoxImage.Question);
        if (answer == MessageBoxResult.OK)
        {
            _host.Engine.Post(hub =>
            {
                foreach (var provider in hub.Providers.OfType<NvmlProvider>())
                {
                    provider.ResetRailBaselines();
                }
            });
        }
    }
}

public sealed record ProviderRowViewModel(string Name, string Status, Tone Tone, string StateText);

public sealed class LogRowViewModel
{
    public LogRowViewModel(LogEntry entry)
    {
        Time = entry.Time.ToString("HH:mm:ss", Ui.Inv);
        Message = entry.Message;
        Tone = entry.Level switch
        {
            LogLevel.Error => Tone.Red,
            LogLevel.Warning => Tone.Amber,
            _ => Tone.Mute,
        };
        Level = entry.Level switch
        {
            LogLevel.Error => "錯誤",
            LogLevel.Warning => "警告",
            _ => "訊息",
        };
    }

    public string Time { get; }

    public string Message { get; }

    public string Level { get; }

    public Tone Tone { get; }
}
