using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace FanCenter.App.Controls;

/// <summary>
/// HUD 面板：切角外框＋標題列（色條、標題、代碼、右側附加內容）。樣式定義在 Themes/Hud.xaml。
/// </summary>
public sealed class HudPanel : HeaderedContentControl
{
    public static readonly DependencyProperty CodeProperty = DependencyProperty.Register(
        nameof(Code), typeof(string), typeof(HudPanel), new PropertyMetadata(string.Empty));

    public static readonly DependencyProperty HeaderRightProperty = DependencyProperty.Register(
        nameof(HeaderRight), typeof(object), typeof(HudPanel), new PropertyMetadata(null));

    public static readonly DependencyProperty AccentProperty = DependencyProperty.Register(
        nameof(Accent), typeof(Brush), typeof(HudPanel), new PropertyMetadata(null));

    /// <summary>標題旁的小字代碼（例如「GPU·01」）。</summary>
    public string Code
    {
        get => (string)GetValue(CodeProperty);
        set => SetValue(CodeProperty, value);
    }

    /// <summary>標題列右側的內容（狀態標籤、按鈕…）。</summary>
    public object? HeaderRight
    {
        get => GetValue(HeaderRightProperty);
        set => SetValue(HeaderRightProperty, value);
    }

    public Brush? Accent
    {
        get => (Brush?)GetValue(AccentProperty);
        set => SetValue(AccentProperty, value);
    }
}
