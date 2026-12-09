using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace FanCenter.App.Controls;

/// <summary>
/// 旋轉的風扇圖示：外環顯示工作週期（%），扇葉轉速隨 RPM 變化（視覺上放慢，避免頻閃）。
/// 扇葉放在一個 <see cref="RotateTransform"/> 底下，每幀只改角度，不重新繪製幾何。
/// </summary>
public sealed class FanSpinner : FrameworkElement
{
    public static readonly DependencyProperty RpmProperty = DependencyProperty.Register(
        nameof(Rpm), typeof(double?), typeof(FanSpinner), new PropertyMetadata(null));

    public static readonly DependencyProperty DutyProperty = DependencyProperty.Register(
        nameof(Duty), typeof(double?), typeof(FanSpinner), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty AccentColorProperty = DependencyProperty.Register(
        nameof(AccentColor), typeof(Color), typeof(FanSpinner), new FrameworkPropertyMetadata(Color.FromRgb(0x00, 0xE5, 0xFF), FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty ShowTextProperty = DependencyProperty.Register(
        nameof(ShowText), typeof(bool), typeof(FanSpinner), new FrameworkPropertyMetadata(true, FrameworkPropertyMetadataOptions.AffectsRender));

    private readonly RotateTransform _rotation = new();
    private TimeSpan _lastFrame;
    private bool _hooked;

    public FanSpinner()
    {
        Loaded += (_, _) => UpdateHook();
        Unloaded += (_, _) => Unhook();
        IsVisibleChanged += (_, _) => UpdateHook();
    }

    public double? Rpm
    {
        get => (double?)GetValue(RpmProperty);
        set => SetValue(RpmProperty, value);
    }

    public double? Duty
    {
        get => (double?)GetValue(DutyProperty);
        set => SetValue(DutyProperty, value);
    }

    public Color AccentColor
    {
        get => (Color)GetValue(AccentColorProperty);
        set => SetValue(AccentColorProperty, value);
    }

    public bool ShowText
    {
        get => (bool)GetValue(ShowTextProperty);
        set => SetValue(ShowTextProperty, value);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var s = Math.Min(double.IsInfinity(availableSize.Width) ? 64 : availableSize.Width, double.IsInfinity(availableSize.Height) ? 64 : availableSize.Height);
        return new Size(s, s);
    }

    protected override void OnRender(DrawingContext dc)
    {
        var size = Math.Min(ActualWidth, ActualHeight);
        if (size < 12)
        {
            return;
        }

        var center = new Point(ActualWidth / 2, ActualHeight / 2);
        var ring = (size / 2) - 3;
        var accent = AccentColor;
        var thickness = Math.Max(2, size * 0.05);

        // 外環軌道與工作週期弧
        dc.DrawEllipse(null, Drawing.Pen(Drawing.Track, thickness), center, ring, ring);
        if (Duty is double duty && duty > 0.5)
        {
            var sweep = 359.9 * Math.Clamp(duty / 100, 0, 1);
            var arc = Drawing.Arc(center, ring, -90, -90 + sweep);
            dc.DrawGeometry(null, Drawing.Pen(Drawing.WithAlpha(accent, 0x40), thickness * 2.4), arc);
            dc.DrawGeometry(null, Drawing.Pen(accent, thickness, PenLineCap.Round), arc);
        }

        // 內圈刻度
        var inner = ring - thickness - 3;
        var tick = Drawing.Pen(Drawing.WithAlpha(Drawing.Line, 0xFF), 1);
        for (var i = 0; i < 24; i++)
        {
            dc.DrawLine(tick, Drawing.Polar(center, inner, i * 15), Drawing.Polar(center, inner - (i % 6 == 0 ? 3 : 1.5), i * 15));
        }

        // 扇葉（旋轉）
        _rotation.CenterX = center.X;
        _rotation.CenterY = center.Y;
        dc.PushTransform(_rotation);
        var bladeRadius = inner - 4;
        var hub = bladeRadius * 0.28;
        var fill = new RadialGradientBrush(Drawing.WithAlpha(accent, 0x30), Drawing.WithAlpha(accent, 0xB0))
        {
            Center = center,
            GradientOrigin = center,
            RadiusX = bladeRadius,
            RadiusY = bladeRadius,
            MappingMode = BrushMappingMode.Absolute,
        };
        fill.Freeze();
        var edge = Drawing.Pen(Drawing.WithAlpha(accent, 0xE0), 1);
        for (var i = 0; i < 7; i++)
        {
            dc.DrawGeometry(fill, edge, Blade(center, hub, bladeRadius, i * (360.0 / 7)));
        }

        dc.Pop();

        dc.DrawEllipse(Drawing.Brush(Color.FromRgb(0x08, 0x10, 0x1E)), Drawing.Pen(Drawing.WithAlpha(accent, 0xC0), 1.2), center, hub, hub);
        // 輪轂只有直徑約 1/4，小尺寸下字會小到看不清，改顯示圓點（數值由外部文字呈現）
        if (ShowText && size >= 90)
        {
            var text = Duty is double d ? d.ToString("0", CultureInfo.InvariantCulture) : "--";
            var label = Drawing.Format(this, text, hub * 0.95, Drawing.Text, Drawing.HudFaceBold);
            dc.DrawText(label, new Point(center.X - (label.Width / 2), center.Y - (label.Height / 2)));
        }
        else
        {
            dc.DrawEllipse(Drawing.Brush(accent), null, center, hub * 0.3, hub * 0.3);
        }
    }

    /// <summary>一片後掠扇葉：從輪轂往外、向旋轉方向彎曲。</summary>
    private static StreamGeometry Blade(Point c, double hub, double radius, double angle)
    {
        var g = new StreamGeometry();
        using (var ctx = g.Open())
        {
            var root1 = Drawing.Polar(c, hub * 0.92, angle - 18);
            var root2 = Drawing.Polar(c, hub * 0.92, angle + 22);
            var tip1 = Drawing.Polar(c, radius, angle + 8);
            var tip2 = Drawing.Polar(c, radius * 0.98, angle + 40);
            ctx.BeginFigure(root1, true, true);
            ctx.BezierTo(Drawing.Polar(c, radius * 0.55, angle - 12), Drawing.Polar(c, radius * 0.9, angle - 6), tip1, true, true);
            ctx.ArcTo(tip2, new Size(radius, radius), 0, false, SweepDirection.Clockwise, true, true);
            ctx.BezierTo(Drawing.Polar(c, radius * 0.75, angle + 34), Drawing.Polar(c, radius * 0.45, angle + 32), root2, true, true);
        }

        g.Freeze();
        return g;
    }

    private void UpdateHook()
    {
        if (IsLoaded && IsVisible)
        {
            if (!_hooked)
            {
                _hooked = true;
                _lastFrame = TimeSpan.Zero;
                CompositionTarget.Rendering += OnFrame;
            }
        }
        else
        {
            Unhook();
        }
    }

    private void Unhook()
    {
        if (_hooked)
        {
            _hooked = false;
            CompositionTarget.Rendering -= OnFrame;
        }
    }

    private void OnFrame(object? sender, EventArgs e)
    {
        var now = e is RenderingEventArgs r ? r.RenderingTime : TimeSpan.Zero;
        var dt = _lastFrame == TimeSpan.Zero ? 0 : Math.Clamp((now - _lastFrame).TotalSeconds, 0, 0.1);
        _lastFrame = now;
        if (dt <= 0 || Rpm is not double rpm || rpm < 30)
        {
            return;
        }

        // 視覺轉速：1000 RPM ≈ 每秒 0.9 圈，3000 RPM ≈ 每秒 2.2 圈
        var degreesPerSecond = 60 + (rpm * 0.27);
        _rotation.Angle = (_rotation.Angle + (degreesPerSecond * dt)) % 360;
    }
}
