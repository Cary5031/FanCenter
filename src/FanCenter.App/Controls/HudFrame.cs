using System.Windows;
using System.Windows.Media;

namespace FanCenter.App.Controls;

/// <summary>
/// HUD 面板外框：右上、左下切角，細邊框，左上／右下角有亮色角括號。
/// 依實際大小繪製，任何尺寸都保持銳利。
/// </summary>
public sealed class HudFrame : FrameworkElement
{
    public static readonly DependencyProperty FillProperty = DependencyProperty.Register(
        nameof(Fill), typeof(Brush), typeof(HudFrame), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty StrokeProperty = DependencyProperty.Register(
        nameof(Stroke), typeof(Brush), typeof(HudFrame), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty AccentProperty = DependencyProperty.Register(
        nameof(Accent), typeof(Brush), typeof(HudFrame), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty ChamferProperty = DependencyProperty.Register(
        nameof(Chamfer), typeof(double), typeof(HudFrame), new FrameworkPropertyMetadata(14.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty CornerLengthProperty = DependencyProperty.Register(
        nameof(CornerLength), typeof(double), typeof(HudFrame), new FrameworkPropertyMetadata(16.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public Brush? Fill
    {
        get => (Brush?)GetValue(FillProperty);
        set => SetValue(FillProperty, value);
    }

    public Brush? Stroke
    {
        get => (Brush?)GetValue(StrokeProperty);
        set => SetValue(StrokeProperty, value);
    }

    public Brush? Accent
    {
        get => (Brush?)GetValue(AccentProperty);
        set => SetValue(AccentProperty, value);
    }

    public double Chamfer
    {
        get => (double)GetValue(ChamferProperty);
        set => SetValue(ChamferProperty, value);
    }

    public double CornerLength
    {
        get => (double)GetValue(CornerLengthProperty);
        set => SetValue(CornerLengthProperty, value);
    }

    protected override void OnRender(DrawingContext dc)
    {
        var w = ActualWidth;
        var h = ActualHeight;
        if (w < 4 || h < 4)
        {
            return;
        }

        var c = Math.Min(Chamfer, Math.Min(w, h) / 3);
        const double o = 0.5; // 對齊像素
        var geometry = new StreamGeometry();
        using (var g = geometry.Open())
        {
            g.BeginFigure(new Point(o, o), true, true);
            g.LineTo(new Point(w - c, o), true, false);
            g.LineTo(new Point(w - o, c), true, false);
            g.LineTo(new Point(w - o, h - o), true, false);
            g.LineTo(new Point(c, h - o), true, false);
            g.LineTo(new Point(o, h - c), true, false);
        }

        geometry.Freeze();
        var stroke = Stroke is null ? null : new Pen(Stroke, 1);
        dc.DrawGeometry(Fill, stroke, geometry);

        if (Accent is not { } accent)
        {
            return;
        }

        var l = Math.Min(CornerLength, Math.Min(w, h) / 4);
        var pen = new Pen(accent, 2) { StartLineCap = PenLineCap.Flat, EndLineCap = PenLineCap.Flat };
        pen.Freeze();
        // 左上角括號
        dc.DrawLine(pen, new Point(0, 1), new Point(l, 1));
        dc.DrawLine(pen, new Point(1, 0), new Point(1, l));
        // 右下角括號
        dc.DrawLine(pen, new Point(w, h - 1), new Point(w - l, h - 1));
        dc.DrawLine(pen, new Point(w - 1, h), new Point(w - 1, h - l));
        // 切角邊亮線
        var thin = new Pen(accent, 1.2) { DashStyle = DashStyles.Solid };
        thin.Freeze();
        dc.PushOpacity(0.7);
        dc.DrawLine(thin, new Point(w - c, o), new Point(w - o, c));
        dc.DrawLine(thin, new Point(c, h - o), new Point(o, h - c));
        dc.Pop();
    }
}
