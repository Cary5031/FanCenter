using System.Windows;
using System.Windows.Media.Imaging;
using FanCenter.App.Infrastructure;
using FanCenter.App.ViewModels;

namespace FanCenter.App;

public partial class MainWindow : Window
{
    public MainWindow(MainViewModel viewModel, AppOptions options)
    {
        InitializeComponent();
        DataContext = viewModel;
        try
        {
            var decoder = BitmapDecoder.Create(new Uri("pack://application:,,,/Assets/fancenter.ico"), BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
            Logo.Source = decoder.Frames.OrderBy(f => Math.Abs(f.PixelWidth - 48)).First();
        }
        catch (Exception)
        {
            // 圖示載入失敗不影響功能
        }

        Width = options.Width;
        Height = options.Height;
        StateChanged += (_, _) => OnStateChanged();
        if (options.ScreenshotPath is not null)
        {
            // 自動截圖：放在螢幕外、不搶焦點；尺寸照參數，不受螢幕限制
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = -20000;
            Top = 0;
            ShowActivated = false;
            ShowInTaskbar = false;
        }
        else
        {
            FitToWorkArea();
        }
    }

    /// <summary>
    /// 高縮放比例的筆電螢幕（例如 2560×1600 @ 200% ≈ 1280×752 DIP 工作區）放不下預設尺寸：
    /// 縮到工作區內並直接最大化，內容不足的部分由各頁面捲動。
    /// </summary>
    private void FitToWorkArea()
    {
        var area = SystemParameters.WorkArea;
        MinWidth = Math.Min(MinWidth, area.Width);
        MinHeight = Math.Min(MinHeight, area.Height);
        if (Width <= area.Width && Height <= area.Height)
        {
            return;
        }

        Width = Math.Min(Width, area.Width);
        Height = Math.Min(Height, area.Height);
        WindowState = WindowState.Maximized;
        OnStateChanged();
    }

    private void OnStateChanged()
    {
        // WindowChrome 最大化時視窗會超出螢幕邊緣，內縮一個框線寬度
        Root.Margin = WindowState == WindowState.Maximized ? SystemParameters.WindowResizeBorderThickness : new Thickness(0);
        MaxButton.Content = WindowState == WindowState.Maximized ? "" : "";
        MaxButton.ToolTip = WindowState == WindowState.Maximized ? "還原" : "最大化";
    }

    private void OnMinimize(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void OnMaximize(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void OnClose(object sender, RoutedEventArgs e) => Close();
}
