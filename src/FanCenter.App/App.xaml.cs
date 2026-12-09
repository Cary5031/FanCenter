using System.IO;
using System.Windows;
using System.Windows.Threading;
using FanCenter.App.Infrastructure;
using FanCenter.App.ViewModels;
using FanCenter.Core.Config;
using FanCenter.Core.Diagnostics;
using FanCenter.Core.Engine;

namespace FanCenter.App;

/// <summary>
/// 啟動流程：單一實例 → 硬體控制鎖（實體硬體）→ 控制引擎 → 主視窗與系統匣。
/// 結束時一定先停止引擎（交還風扇、還原功耗設定）再離開。
/// </summary>
public partial class App : Application
{
    private SingleInstance? _single;
    private InstanceLock? _hardwareLock;
    private AppHost? _host;
    private TrayIcon? _tray;
    private MainWindow? _window;
    private MainViewModel? _viewModel;
    private bool _exiting;
    private bool _cleanedUp;
    private bool _balloonShown;
    private DateTime _lastTrayUpdate;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var options = AppOptions.Parse(e.Args);

        var instanceName = options.Simulate ? "FanCenter.App.Simulation" : "FanCenter.App";
        if (options.Exit)
        {
            // 只通知執行中的實例正常結束（交還風扇、還原功耗設定），本身不啟動
            SingleInstance.Notify(instanceName, InstanceSignal.Exit);
            Shutdown();
            return;
        }

        _single = SingleInstance.TryCreate(instanceName);
        if (_single is null)
        {
            Shutdown();
            return;
        }

        if (!options.Simulate)
        {
            _hardwareLock = InstanceLock.TryAcquire();
            if (_hardwareLock is null)
            {
                MessageBox.Show(
                    "FanCenter 命令列工具（或其他使用者的 FanCenter）正在控制硬體。\n請先結束它，再開啟 FanCenter。",
                    "FanCenter",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                Cleanup();
                Shutdown();
                return;
            }
        }

        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += (_, args) => _host?.Log.Error("未處理的例外", args.ExceptionObject as Exception);

        _host = new AppHost(options, Dispatcher);
        _viewModel = new MainViewModel(_host, options);
        _viewModel.Settings.ExitRequested += ExitApp;
        _viewModel.Refreshed += OnRefreshed;
        _window = new MainWindow(_viewModel, options);
        _window.Closing += OnWindowClosing;

        if (options.ScreenshotPath is null)
        {
            _tray = new TrayIcon();
            _tray.OpenRequested += ShowMainWindow;
            _tray.ExitRequested += ExitApp;
            _tray.ReleaseAllRequested += () => _host.Mutate((c, _) => ConfigFactory.DisableAll(c), reload: true);
            _tray.ProfileRequested += profile => _host.Mutate(
                (c, r) => ConfigFactory.EnableSmart(c, r, profile, includePower: _viewModel.Overview.IncludePower && _viewModel.Overview.HasPowerControl),
                reload: true);
        }

        _single.ListenForShow(() => Dispatcher.BeginInvoke(ShowMainWindow));
        _single.ListenForExit(() => Dispatcher.BeginInvoke(() =>
        {
            _host?.Log.Info("收到 --exit 要求，正常結束");
            ExitApp();
        }));
        SessionEnding += (_, _) => ExitApp();
        _host.Start();

        var startHidden = options.Minimized || (_host.Engine.Config.StartMinimized && options.ScreenshotPath is null);
        if (!startHidden)
        {
            _window.Show();
        }

        if (options.ScreenshotPath is not null)
        {
            _ = RunScreenshotsAsync(options);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        Cleanup();
        base.OnExit(e);
    }

    private void ShowMainWindow()
    {
        if (_window is null || _exiting)
        {
            return;
        }

        if (!_window.IsVisible)
        {
            _window.Show();
        }

        if (_window.WindowState == WindowState.Minimized)
        {
            _window.WindowState = WindowState.Normal;
        }

        _window.Activate();
    }

    private void OnWindowClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_exiting)
        {
            return;
        }

        if (_tray is not null && _host?.Engine.Config.MinimizeToTray == true)
        {
            // 關閉視窗＝縮到系統匣，控制持續在背景執行
            e.Cancel = true;
            _window?.Hide();
            if (!_balloonShown)
            {
                _balloonShown = true;
                _tray.ShowBalloon("FanCenter 仍在背景執行", "風扇控制持續運作中。右鍵點系統匣圖示可結束程式。");
            }

            return;
        }

        e.Cancel = true;
        ExitApp();
    }

    private void ExitApp()
    {
        if (_exiting)
        {
            return;
        }

        _exiting = true;
        _window?.Close();
        Cleanup();
        Shutdown();
    }

    private void Cleanup()
    {
        if (_cleanedUp)
        {
            return;
        }

        _cleanedUp = true;
        _tray?.Dispose();
        _host?.Dispose(); // 停止引擎：交還風扇、還原功耗設定
        _hardwareLock?.Dispose();
        _single?.Dispose();
    }

    private void OnRefreshed(EngineSnapshot snapshot)
    {
        if (_tray is null || _viewModel is null || DateTime.UtcNow - _lastTrayUpdate < TimeSpan.FromSeconds(2))
        {
            return;
        }

        _lastTrayUpdate = DateTime.UtcNow;
        var overview = _viewModel.Overview;
        _tray.SetTooltip(overview.TooltipText());
        _tray.SetState(overview.SmartActive, overview.Profile, overview.AnyControlled);
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        _host?.Log.Error("介面發生未處理的例外", e.Exception);
        e.Handled = true; // 介面錯誤不應中斷背景的風扇控制
    }

    private async Task RunScreenshotsAsync(AppOptions options)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(options.ScreenshotDelay));
            var pages = options.Page == "all"
                ? Enum.GetValues<AppPage>()
                : new[] { Enum.TryParse<AppPage>(options.Page, ignoreCase: true, out var p) ? p : AppPage.Overview };
            var target = options.ScreenshotPath!;
            var isFile = target.EndsWith(".png", StringComparison.OrdinalIgnoreCase) && pages.Length == 1;
            foreach (var page in pages)
            {
                _viewModel!.Page = page;
                await Task.Delay(1500);
                var path = isFile ? target : Path.Combine(target, $"{page.ToString().ToLowerInvariant()}.png");
                Screenshot.Capture(_window!.Root, path, (System.Windows.Media.Brush)FindResource("BgBrush"));
                _host?.Log.Info($"已儲存截圖：{path}");
            }
        }
        catch (Exception ex)
        {
            _host?.Log.Error("截圖失敗", ex);
        }
        finally
        {
            ExitApp();
        }
    }
}
