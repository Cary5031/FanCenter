using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace FanCenter.App.Controls;

/// <summary>狀態色調。</summary>
public enum Tone
{
    Cyan,
    Teal,
    Violet,
    Amber,
    Red,
    Mute,
}

/// <summary>小型狀態標籤：依 <see cref="Tone"/> 自動設定文字、底色與邊框。</summary>
public sealed class Chip : ContentControl
{
    public static readonly DependencyProperty ToneProperty = DependencyProperty.Register(
        nameof(Tone), typeof(Tone), typeof(Chip), new PropertyMetadata(Tone.Cyan, (d, _) => ((Chip)d).Apply()));

    private static readonly Dictionary<Tone, (Brush Fore, Brush Back, Brush Border)> Palette = new()
    {
        [Tone.Cyan] = Make(0x00E5FF, 0x00E5FF),
        [Tone.Teal] = Make(0x00FFC6, 0x00FFC6),
        [Tone.Violet] = Make(0xA996FF, 0x8C6CFF),
        [Tone.Amber] = Make(0xFFB547, 0xFFB547),
        [Tone.Red] = Make(0xFF6B85, 0xFF4D6D),
        [Tone.Mute] = Make(0x7FA3C0, 0x4A6A85),
    };

    public Chip()
    {
        Apply();
    }

    public Tone Tone
    {
        get => (Tone)GetValue(ToneProperty);
        set => SetValue(ToneProperty, value);
    }

    public static Color ColorOf(Tone tone) => ((SolidColorBrush)Palette[tone].Fore).Color;

    private void Apply()
    {
        var (fore, back, border) = Palette[Tone];
        Foreground = fore;
        Background = back;
        BorderBrush = border;
    }

    private static (Brush, Brush, Brush) Make(int fore, int tint)
    {
        static Color C(int rgb, byte a) => Color.FromArgb(a, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
        var f = new SolidColorBrush(C(fore, 0xFF));
        var b = new SolidColorBrush(C(tint, 0x16));
        var o = new SolidColorBrush(C(tint, 0x50));
        f.Freeze();
        b.Freeze();
        o.Freeze();
        return (f, b, o);
    }
}
