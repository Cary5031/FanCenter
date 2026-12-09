using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace FanCenter.App.Controls;

/// <summary>
/// 240° 弧形儀表：刻度環、目標標記（青綠三角）、臨界區（紅）、預測值（紫點），
/// 數值弧依狀態變色（正常青→超過目標琥珀→臨界紅），中央大字顯示數值。
/// </summary>
public sealed class ArcGauge : FrameworkElement
{
    private const double StartAngle = 150;
    private const double Sweep = 240;

    public static readonly DependencyProperty ValueProperty = Register(nameof(Value), typeof(double?), null);
    public static readonly DependencyProperty MinimumProperty = Register(nameof(Minimum), typeof(double), 20.0);
    public static readonly DependencyProperty MaximumProperty = Register(nameof(Maximum), typeof(double), 110.0);
    public static readonly DependencyProperty TargetProperty = Register(nameof(Target), typeof(double?), null);
    public static readonly DependencyProperty CriticalProperty = Register(nameof(Critical), typeof(double?), null);
    public static readonly DependencyProperty PredictedProperty = Register(nameof(Predicted), typeof(double?), null);
    public static readonly DependencyProperty LabelProperty = Register(nameof(Label), typeof(string), string.Empty);
    public static readonly DependencyProperty SubLabelProperty = Register(nameof(SubLabel), typeof(string), string.Empty);
    public static readonly DependencyProperty UnitProperty = Register(nameof(Unit), typeof(string), "°C");
    public static readonly DependencyProperty DecimalsProperty = Register(nameof(Decimals), typeof(int), 0);
    public static readonly DependencyProperty AccentColorProperty = Register(nameof(AccentColor), typeof(Color), Color.FromRgb(0x00, 0xE5, 0xFF));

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

    public double? Target
    {
        get => (double?)GetValue(TargetProperty);
        set => SetValue(TargetProperty, value);
    }

    public double? Critical
    {
        get => (double?)GetValue(CriticalProperty);
        set => SetValue(CriticalProperty, value);
    }

    public double? Predicted
    {
        get => (double?)GetValue(PredictedProperty);
        set => SetValue(PredictedProperty, value);
    }

    public string Label
    {
        get => (string)GetValue(LabelProperty);
        set => SetValue(LabelProperty, value);
    }

    public string SubLabel
    {
        get => (string)GetValue(SubLabelProperty);
        set => SetValue(SubLabelProperty, value);
    }

    public string Unit
    {
        get => (string)GetValue(UnitProperty);
        set => SetValue(UnitProperty, value);
    }

    public int Decimals
    {
        get => (int)GetValue(DecimalsProperty);
        set => SetValue(DecimalsProperty, value);
    }

    public Color AccentColor
    {
        get => (Color)GetValue(AccentColorProperty);
        set => SetValue(AccentColorProperty, value);
    }

    private static DependencyProperty Register(string name, Type type, object? defaultValue) =>
        DependencyProperty.Register(name, type, typeof(ArcGauge), new FrameworkPropertyMetadata(defaultValue, FrameworkPropertyMetadataOptions.AffectsRender));

    protected override Size MeasureOverride(Size availableSize)
    {
        var w = double.IsInfinity(availableSize.Width) ? 180 : availableSize.Width;
        var h = double.IsInfinity(availableSize.Height) ? w * 0.9 : availableSize.Height;
        return new Size(Math.Min(w, 260), Math.Min(h, 240));
    }

    private double AngleOf(double v) =>
        StartAngle + (Sweep * Math.Clamp((v - Minimum) / Math.Max(1e-6, Maximum - Minimum), 0, 1));

    protected override void OnRender(DrawingContext dc)
    {
        var w = ActualWidth;
        var h = ActualHeight;
        var size = Math.Min(w, h / 0.9);
        if (size < 40)
        {
            return;
        }

        var radius = (size / 2) - 14;
        var center = new Point(w / 2, (size / 2) + 4);
        var thickness = Math.Max(5, size * 0.045);
        var end = StartAngle + Sweep;

        // 刻度環（內側）
        var tickPen = Drawing.Pen(Drawing.Line, 1);
        var majorPen = Drawing.Pen(Drawing.WithAlpha(Drawing.TextMute, 0xC0), 1.4);
        for (var i = 0; i <= 40; i++)
        {
            var a = StartAngle + (Sweep * i / 40);
            var major = i % 10 == 0;
            var r1 = radius - thickness - 4;
            var r2 = r1 - (major ? 7 : 3.5);
            dc.DrawLine(major ? majorPen : tickPen, Drawing.Polar(center, r1, a), Drawing.Polar(center, r2, a));
        }

        // 軌道
        dc.DrawGeometry(null, Drawing.Pen(Drawing.Track, thickness), Drawing.Arc(center, radius, StartAngle, end));

        // 臨界區（外側紅線）
        if (Critical is double critical && critical < Maximum)
        {
            dc.DrawGeometry(null, Drawing.Pen(Drawing.WithAlpha(Drawing.Red, 0xC0), 2), Drawing.Arc(center, radius + thickness / 2 + 4, AngleOf(critical), end));
        }

        // 數值弧
        var value = Value;
        var color = AccentColor;
        if (value is double v)
        {
            if (Critical is double crit && v >= crit)
            {
                color = Drawing.Red;
            }
            else if (Target is double target && v > target + 0.5)
            {
                color = Drawing.Amber;
            }

            var a = AngleOf(v);
            if (a - StartAngle > 0.5)
            {
                var arc = Drawing.Arc(center, radius, StartAngle, a);
                dc.DrawGeometry(null, Drawing.Pen(Drawing.WithAlpha(color, 0x2A), thickness * 2.6), arc);
                dc.DrawGeometry(null, Drawing.Pen(Drawing.WithAlpha(color, 0x55), thickness * 1.5), arc);
                var gradient = new LinearGradientBrush(Drawing.WithAlpha(color, 0x90), color, Drawing.Polar(center, radius, StartAngle), Drawing.Polar(center, radius, a))
                {
                    MappingMode = BrushMappingMode.Absolute,
                };
                gradient.Freeze();
                var pen = new Pen(gradient, thickness);
                pen.Freeze();
                dc.DrawGeometry(null, pen, arc);
            }

            // 端點亮點
            var tip = Drawing.Polar(center, radius, a);
            dc.DrawEllipse(Drawing.Brush(Drawing.WithAlpha(color, 0x50)), null, tip, thickness * 1.2, thickness * 1.2);
            dc.DrawEllipse(Drawing.Brush(Drawing.Text), null, tip, thickness * 0.38, thickness * 0.38);
        }

        // 預測值（紫點）
        if (Predicted is double predicted && value is double current && Math.Abs(predicted - current) >= 0.5)
        {
            var p = Drawing.Polar(center, radius, AngleOf(predicted));
            dc.DrawEllipse(Drawing.Brush(Drawing.WithAlpha(Drawing.Violet, 0x60)), null, p, thickness * 0.9, thickness * 0.9);
            dc.DrawEllipse(Drawing.Brush(Drawing.Violet), null, p, thickness * 0.42, thickness * 0.42);
        }

        // 目標（外側三角＋橫跨軌道的細線）
        if (Target is double t)
        {
            var a = AngleOf(t);
            var outer = radius + (thickness / 2) + 3;
            var tri = new StreamGeometry();
            using (var g = tri.Open())
            {
                g.BeginFigure(Drawing.Polar(center, outer, a), true, true);
                g.LineTo(Drawing.Polar(center, outer + 8, a - 3), true, false);
                g.LineTo(Drawing.Polar(center, outer + 8, a + 3), true, false);
            }

            tri.Freeze();
            dc.DrawGeometry(Drawing.Brush(Drawing.Teal), null, tri);
            dc.DrawLine(Drawing.Pen(Drawing.Teal, 1.5), Drawing.Polar(center, radius - thickness / 2, a), Drawing.Polar(center, radius + thickness / 2, a));
        }

        // 中央文字
        var text = value is double val ? val.ToString("F" + Decimals, CultureInfo.InvariantCulture) : "--";
        var big = Drawing.Format(this, text, size * 0.2, Drawing.Text, Drawing.HudFaceBold);
        var unit = Drawing.Format(this, Unit, size * 0.075, Drawing.TextDim);
        var totalWidth = big.Width + unit.Width + 2;
        var baseY = center.Y - (big.Height * 0.62);
        dc.DrawText(big, new Point(center.X - (totalWidth / 2), baseY));
        dc.DrawText(unit, new Point(center.X - (totalWidth / 2) + big.Width + 2, baseY + big.Baseline - unit.Baseline));

        if (!string.IsNullOrEmpty(Label))
        {
            var label = Drawing.Format(this, Label, Math.Max(10.5, size * 0.068), Drawing.TextDim, Drawing.UiFace);
            label.MaxTextWidth = radius * 1.7;
            label.Trimming = TextTrimming.CharacterEllipsis;
            label.MaxLineCount = 1;
            dc.DrawText(label, new Point(center.X - (label.Width / 2), baseY + big.Height - 2));
        }

        if (!string.IsNullOrEmpty(SubLabel))
        {
            var sub = Drawing.Format(this, SubLabel, Math.Max(10, size * 0.058), Drawing.TextMute, Drawing.UiFace);
            sub.MaxTextWidth = size;
            sub.MaxLineCount = 1;
            sub.Trimming = TextTrimming.CharacterEllipsis;
            var y = center.Y + (radius * 0.62);
            dc.DrawText(sub, new Point(center.X - (sub.Width / 2), y));
        }
    }
}
