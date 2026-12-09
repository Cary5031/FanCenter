using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace FanCenter.App.Controls;

/// <summary>自訂繪製控制項共用的小工具。</summary>
internal static class Drawing
{
    public static readonly Typeface HudFace = new(new FontFamily("Bahnschrift, Microsoft JhengHei UI, Segoe UI"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);

    public static readonly Typeface HudFaceBold = new(new FontFamily("Bahnschrift, Microsoft JhengHei UI, Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);

    public static readonly Typeface UiFace = new(new FontFamily("Microsoft JhengHei UI, Bahnschrift, Segoe UI"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);

    public static Color Cyan { get; } = Color.FromRgb(0x00, 0xE5, 0xFF);

    public static Color Teal { get; } = Color.FromRgb(0x00, 0xFF, 0xC6);

    public static Color Violet { get; } = Color.FromRgb(0x8C, 0x6C, 0xFF);

    public static Color Amber { get; } = Color.FromRgb(0xFF, 0xB5, 0x47);

    public static Color Red { get; } = Color.FromRgb(0xFF, 0x4D, 0x6D);

    public static Color Text { get; } = Color.FromRgb(0xE6, 0xF7, 0xFF);

    public static Color TextDim { get; } = Color.FromRgb(0x7F, 0xA3, 0xC0);

    public static Color TextMute { get; } = Color.FromRgb(0x4A, 0x6A, 0x85);

    public static Color Line { get; } = Color.FromRgb(0x16, 0x30, 0x49);

    public static Color Track { get; } = Color.FromRgb(0x10, 0x22, 0x38);

    public static Color WithAlpha(Color c, byte alpha) => Color.FromArgb(alpha, c.R, c.G, c.B);

    public static SolidColorBrush Brush(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    public static Pen Pen(Color c, double thickness, PenLineCap cap = PenLineCap.Flat)
    {
        var p = new Pen(Brush(c), thickness) { StartLineCap = cap, EndLineCap = cap, LineJoin = PenLineJoin.Round };
        p.Freeze();
        return p;
    }

    public static FormattedText Format(Visual visual, string text, double size, Color color, Typeface? face = null) =>
        new(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, face ?? HudFace, size, Brush(color),
            VisualTreeHelper.GetDpi(visual).PixelsPerDip);

    /// <summary>角度（度，螢幕座標順時針，0° 指向右）上的點。</summary>
    public static Point Polar(Point center, double radius, double degrees)
    {
        var rad = degrees * Math.PI / 180;
        return new Point(center.X + (radius * Math.Cos(rad)), center.Y + (radius * Math.Sin(rad)));
    }

    public static StreamGeometry Arc(Point center, double radius, double fromDegrees, double toDegrees)
    {
        var geometry = new StreamGeometry();
        using (var g = geometry.Open())
        {
            g.BeginFigure(Polar(center, radius, fromDegrees), false, false);
            g.ArcTo(Polar(center, radius, toDegrees), new Size(radius, radius), 0, toDegrees - fromDegrees > 180, SweepDirection.Clockwise, true, false);
        }

        geometry.Freeze();
        return geometry;
    }

    /// <summary>挑一個「好看」的刻度間距。</summary>
    public static double NiceStep(double range, int targetTicks)
    {
        if (range <= 0 || double.IsNaN(range))
        {
            return 1;
        }

        var raw = range / Math.Max(1, targetTicks);
        var magnitude = Math.Pow(10, Math.Floor(Math.Log10(raw)));
        var normalized = raw / magnitude;
        var nice = normalized <= 1 ? 1 : normalized <= 2 ? 2 : normalized <= 2.5 ? 2.5 : normalized <= 5 ? 5 : 10;
        return nice * magnitude;
    }
}
