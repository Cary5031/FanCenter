using System.Windows;
using System.Windows.Media;

namespace FanCenter.App.Controls;

/// <summary>
/// 發光橫條：數值填色（漸層＋光暈），可加一個標記（例如功耗上限、目標）。
/// 數值超過 <see cref="WarnAt"/> 變琥珀色、超過 <see cref="AlarmAt"/> 變紅色。
/// </summary>
public sealed class GlowBar : FrameworkElement
{
    public static readonly DependencyProperty ValueProperty = Register(nameof(Value), typeof(double?), null);
    public static readonly DependencyProperty MinimumProperty = Register(nameof(Minimum), typeof(double), 0.0);
    public static readonly DependencyProperty MaximumProperty = Register(nameof(Maximum), typeof(double), 100.0);
    public static readonly DependencyProperty MarkerProperty = Register(nameof(Marker), typeof(double?), null);
    public static readonly DependencyProperty SecondaryProperty = Register(nameof(Secondary), typeof(double?), null);
    public static readonly DependencyProperty WarnAtProperty = Register(nameof(WarnAt), typeof(double?), null);
    public static readonly DependencyProperty AlarmAtProperty = Register(nameof(AlarmAt), typeof(double?), null);
    public static readonly DependencyProperty AccentColorProperty = Register(nameof(AccentColor), typeof(Color), Color.FromRgb(0x00, 0xE5, 0xFF));
    public static readonly DependencyProperty MarkerColorProperty = Register(nameof(MarkerColor), typeof(Color), Color.FromRgb(0x00, 0xFF, 0xC6));
    public static readonly DependencyProperty BarHeightProperty = Register(nameof(BarHeight), typeof(double), 6.0);
    public static readonly DependencyProperty SegmentedProperty = Register(nameof(Segmented), typeof(bool), false);

    public double? Value
    {
        get => (double?)GetValue(ValueProperty);
        set => SetValue(ValueProperty, value);
    }

    public double Minimum
    {
        get => (double)GetValue(MinimumProperty);
        set => SetValue(MinimumProperty, value);
    }

    public double Maximum
    {
        get => (double)GetValue(MaximumProperty);
        set => SetValue(MaximumProperty, value);
    }

    /// <summary>標記位置（例如功耗上限）。</summary>
    public double? Marker
    {
        get => (double?)GetValue(MarkerProperty);
        set => SetValue(MarkerProperty, value);
    }

    /// <summary>次要數值（淡色填充，例如需求值）。</summary>
    public double? Secondary
    {
        get => (double?)GetValue(SecondaryProperty);
        set => SetValue(SecondaryProperty, value);
    }

    public double? WarnAt
    {
        get => (double?)GetValue(WarnAtProperty);
        set => SetValue(WarnAtProperty, value);
    }

    public double? AlarmAt
    {
        get => (double?)GetValue(AlarmAtProperty);
        set => SetValue(AlarmAtProperty, value);
    }

    public Color AccentColor
    {
        get => (Color)GetValue(AccentColorProperty);
        set => SetValue(AccentColorProperty, value);
    }

    public Color MarkerColor
    {
        get => (Color)GetValue(MarkerColorProperty);
        set => SetValue(MarkerColorProperty, value);
    }

    public double BarHeight
    {
        get => (double)GetValue(BarHeightProperty);
        set => SetValue(BarHeightProperty, value);
    }

    /// <summary>分格顯示（類似 LED 條）。</summary>
    public bool Segmented
    {
        get => (bool)GetValue(SegmentedProperty);
        set => SetValue(SegmentedProperty, value);
    }

    private static DependencyProperty Register(string name, Type type, object? defaultValue) =>
        DependencyProperty.Register(name, type, typeof(GlowBar), new FrameworkPropertyMetadata(defaultValue, FrameworkPropertyMetadataOptions.AffectsRender));

    protected override Size MeasureOverride(Size availableSize) =>
        new(double.IsInfinity(availableSize.Width) ? 120 : availableSize.Width, BarHeight + 8);

    private double Fraction(double v) => Math.Clamp((v - Minimum) / Math.Max(1e-9, Maximum - Minimum), 0, 1);

    protected override void OnRender(DrawingContext dc)
    {
        var w = ActualWidth;
        var h = BarHeight;
        if (w < 4)
        {
            return;
        }

        var y = (ActualHeight - h) / 2;
        var track = new Rect(0, y, w, h);
        dc.DrawRoundedRectangle(Drawing.Brush(Drawing.Track), null, track, h / 2, h / 2);

        if (Secondary is double s && Fraction(s) > 0)
        {
            dc.DrawRoundedRectangle(Drawing.Brush(Drawing.WithAlpha(AccentColor, 0x30)), null, new Rect(0, y, w * Fraction(s), h), h / 2, h / 2);
        }

        if (Value is double v)
        {
            var color = AlarmAt is double alarm && v >= alarm ? Drawing.Red
                : WarnAt is double warn && v >= warn ? Drawing.Amber
                : AccentColor;
            var width = w * Fraction(v);
            if (width > 0.5)
            {
                var fill = new Rect(0, y, width, h);
                dc.DrawRoundedRectangle(Drawing.Brush(Drawing.WithAlpha(color, 0x28)), null, new Rect(0, y - 2, width, h + 4), (h / 2) + 2, (h / 2) + 2);
                var gradient = new LinearGradientBrush(Drawing.WithAlpha(color, 0x70), color, new Point(0, 0), new Point(Math.Max(1, width), 0))
                {
                    MappingMode = BrushMappingMode.Absolute,
                };
                gradient.Freeze();
                if (Segmented)
                {
                    const double seg = 5, gap = 2;
                    for (var x = 0.0; x < width; x += seg + gap)
                    {
                        dc.DrawRectangle(gradient, null, new Rect(x, y, Math.Min(seg, width - x), h));
                    }
                }
                else
                {
                    dc.DrawRoundedRectangle(gradient, null, fill, h / 2, h / 2);
                }

                dc.DrawRectangle(Drawing.Brush(Drawing.Text), null, new Rect(Math.Max(0, width - 1.5), y, 1.5, h));
            }
        }

        if (Marker is double m)
        {
            var x = Math.Round(w * Fraction(m)) - 0.5;
            var pen = Drawing.Pen(MarkerColor, 2);
            dc.DrawLine(pen, new Point(x, y - 3), new Point(x, y + h + 3));
        }
    }
}
