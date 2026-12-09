using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using FanCenter.Core.Config;
using FanCenter.Core.Control;

namespace FanCenter.App.Controls;

/// <summary>
/// 溫度→轉速曲線編輯器：拖曳節點調整、雙擊空白處新增、右鍵節點刪除（至少保留 2 點）。
/// 即時顯示目前溫度與轉速的工作點；使用者轉速範圍以外的區域以暗色標示。
/// 放開滑鼠才寫回 <see cref="Points"/>（避免拖曳時連續改設定）。
/// </summary>
public sealed class CurveEditor : FrameworkElement
{
    private const double HitRadius = 10;

    public static readonly DependencyProperty PointsProperty = DependencyProperty.Register(
        nameof(Points), typeof(IReadOnlyList<CurvePoint>), typeof(CurveEditor),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender | FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, OnPointsChanged));

    public static readonly DependencyProperty CurrentTemperatureProperty = Register(nameof(CurrentTemperature), typeof(double?), null);
    public static readonly DependencyProperty CurrentPercentProperty = Register(nameof(CurrentPercent), typeof(double?), null);
    public static readonly DependencyProperty MinTemperatureProperty = Register(nameof(MinTemperature), typeof(double), 20.0);
    public static readonly DependencyProperty MaxTemperatureProperty = Register(nameof(MaxTemperature), typeof(double), 110.0);
    public static readonly DependencyProperty FloorPercentProperty = Register(nameof(FloorPercent), typeof(double), 0.0);
    public static readonly DependencyProperty CeilingPercentProperty = Register(nameof(CeilingPercent), typeof(double), 100.0);

    private List<CurvePoint>? _working;
    private int _drag = -1;
    private int _hover = -1;

    public CurveEditor()
    {
        Focusable = true;
        Cursor = Cursors.Cross;
        ToolTip = "拖曳節點調整 · 雙擊新增節點 · 右鍵刪除節點";
    }

    public IReadOnlyList<CurvePoint>? Points
    {
        get => (IReadOnlyList<CurvePoint>?)GetValue(PointsProperty);
        set => SetValue(PointsProperty, value);
    }

    public double? CurrentTemperature
    {
        get => (double?)GetValue(CurrentTemperatureProperty);
        set => SetValue(CurrentTemperatureProperty, value);
    }

    public double? CurrentPercent
    {
        get => (double?)GetValue(CurrentPercentProperty);
        set => SetValue(CurrentPercentProperty, value);
    }

    public double MinTemperature
    {
        get => (double)GetValue(MinTemperatureProperty);
        set => SetValue(MinTemperatureProperty, value);
    }

    public double MaxTemperature
    {
        get => (double)GetValue(MaxTemperatureProperty);
        set => SetValue(MaxTemperatureProperty, value);
    }

    public double FloorPercent
    {
        get => (double)GetValue(FloorPercentProperty);
        set => SetValue(FloorPercentProperty, value);
    }

    public double CeilingPercent
    {
        get => (double)GetValue(CeilingPercentProperty);
        set => SetValue(CeilingPercentProperty, value);
    }

    private IReadOnlyList<CurvePoint> Current => _working ?? Points ?? (IReadOnlyList<CurvePoint>)Array.Empty<CurvePoint>();

    private Rect Plot => new(40, 12, Math.Max(10, ActualWidth - 54), Math.Max(10, ActualHeight - 38));

    private static DependencyProperty Register(string name, Type type, object? defaultValue) =>
        DependencyProperty.Register(name, type, typeof(CurveEditor), new FrameworkPropertyMetadata(defaultValue, FrameworkPropertyMetadataOptions.AffectsRender));

    private static void OnPointsChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var editor = (CurveEditor)d;
        if (editor._drag < 0)
        {
            editor._working = null;
        }
    }

    private Point ToScreen(double temperature, double percent)
    {
        var r = Plot;
        var span = Math.Max(1, MaxTemperature - MinTemperature);
        return new Point(
            r.Left + (r.Width * (Math.Clamp(temperature, MinTemperature, MaxTemperature) - MinTemperature) / span),
            r.Bottom - (r.Height * Math.Clamp(percent, 0, 100) / 100));
    }

    private (double Temperature, double Percent) FromScreen(Point p)
    {
        var r = Plot;
        var t = MinTemperature + ((p.X - r.Left) / r.Width * (MaxTemperature - MinTemperature));
        var pct = (r.Bottom - p.Y) / r.Height * 100;
        return (Math.Round(Math.Clamp(t, MinTemperature, MaxTemperature)), Math.Round(Math.Clamp(pct, 0, 100)));
    }

    private int HitTest(Point p)
    {
        var points = Current;
        var best = -1;
        var bestDistance = HitRadius;
        for (var i = 0; i < points.Count; i++)
        {
            var s = ToScreen(points[i].Temperature, points[i].Percent);
            var d = (s - p).Length;
            if (d <= bestDistance)
            {
                best = i;
                bestDistance = d;
            }
        }

        return best;
    }

    protected override void OnRender(DrawingContext dc)
    {
        var r = Plot;
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, ActualWidth, ActualHeight));
        if (r.Width < 20 || r.Height < 20)
        {
            return;
        }

        // 背板與格線
        dc.DrawRectangle(Drawing.Brush(Color.FromArgb(0x60, 0x08, 0x12, 0x22)), null, r);
        var grid = Drawing.Pen(Drawing.WithAlpha(Drawing.Line, 0xA0), 1);
        for (var pct = 0; pct <= 100; pct += 20)
        {
            var y = Math.Round(ToScreen(MinTemperature, pct).Y) + 0.5;
            dc.DrawLine(grid, new Point(r.Left, y), new Point(r.Right, y));
            var label = Drawing.Format(this, pct.ToString(CultureInfo.InvariantCulture), 10.5, Drawing.TextMute);
            dc.DrawText(label, new Point(r.Left - 6 - label.Width, y - (label.Height / 2)));
        }

        var start = Math.Ceiling(MinTemperature / 10) * 10;
        for (var t = start; t <= MaxTemperature + 1e-6; t += 10)
        {
            var x = Math.Round(ToScreen(t, 0).X) + 0.5;
            dc.DrawLine(grid, new Point(x, r.Top), new Point(x, r.Bottom));
            var label = Drawing.Format(this, t.ToString("0", CultureInfo.InvariantCulture), 10.5, Drawing.TextMute);
            dc.DrawText(label, new Point(x - (label.Width / 2), r.Bottom + 5));
        }

        var unitY = Drawing.Format(this, "%", 10, Drawing.TextMute);
        dc.DrawText(unitY, new Point(r.Left - 6 - unitY.Width, r.Top - unitY.Height - 1));
        var unitX = Drawing.Format(this, "°C", 10, Drawing.TextMute);
        dc.DrawText(unitX, new Point(r.Right - unitX.Width, r.Bottom + 18));

        // 使用者轉速範圍以外：暗色斜區
        var shade = Drawing.Brush(Color.FromArgb(0x55, 0x02, 0x05, 0x0B));
        if (FloorPercent > 0)
        {
            var yFloor = ToScreen(MinTemperature, FloorPercent).Y;
            dc.DrawRectangle(shade, null, new Rect(r.Left, yFloor, r.Width, r.Bottom - yFloor));
            dc.DrawLine(Drawing.Pen(Drawing.WithAlpha(Drawing.Amber, 0x70), 1), new Point(r.Left, yFloor), new Point(r.Right, yFloor));
        }

        if (CeilingPercent < 100)
        {
            var yCeil = ToScreen(MinTemperature, CeilingPercent).Y;
            dc.DrawRectangle(shade, null, new Rect(r.Left, r.Top, r.Width, yCeil - r.Top));
            dc.DrawLine(Drawing.Pen(Drawing.WithAlpha(Drawing.Amber, 0x70), 1), new Point(r.Left, yCeil), new Point(r.Right, yCeil));
        }

        var points = Current;
        if (points.Count > 0)
        {
            // 曲線（左右延伸到邊界：低於第一點用第一點的值，高於最後一點用最後一點的值）
            var screen = points.Select(p => ToScreen(p.Temperature, p.Percent)).ToList();
            var line = new StreamGeometry();
            using (var g = line.Open())
            {
                g.BeginFigure(new Point(r.Left, screen[0].Y), false, false);
                foreach (var s in screen)
                {
                    g.LineTo(s, true, true);
                }

                g.LineTo(new Point(r.Right, screen[^1].Y), true, true);
            }

            line.Freeze();
            var area = new StreamGeometry();
            using (var g = area.Open())
            {
                g.BeginFigure(new Point(r.Left, r.Bottom), true, true);
                g.LineTo(new Point(r.Left, screen[0].Y), true, true);
                foreach (var s in screen)
                {
                    g.LineTo(s, true, true);
                }

                g.LineTo(new Point(r.Right, screen[^1].Y), true, true);
                g.LineTo(new Point(r.Right, r.Bottom), true, true);
            }

            area.Freeze();
            var fill = new LinearGradientBrush(Drawing.WithAlpha(Drawing.Cyan, 0x40), Drawing.WithAlpha(Drawing.Cyan, 0x04), 90);
            fill.Freeze();
            dc.DrawGeometry(fill, null, area);
            dc.DrawGeometry(null, Drawing.Pen(Drawing.WithAlpha(Drawing.Cyan, 0x30), 6, PenLineCap.Round), line);
            dc.DrawGeometry(null, Drawing.Pen(Drawing.Cyan, 2, PenLineCap.Round), line);

            for (var i = 0; i < screen.Count; i++)
            {
                var active = i == _drag || i == _hover;
                var radius = active ? 7 : 5;
                dc.DrawEllipse(Drawing.Brush(Drawing.WithAlpha(Drawing.Cyan, active ? (byte)0x50 : (byte)0x28)), null, screen[i], radius + 5, radius + 5);
                dc.DrawEllipse(Drawing.Brush(Color.FromRgb(0x05, 0x0B, 0x16)), Drawing.Pen(Drawing.Cyan, 2), screen[i], radius, radius);
                if (active)
                {
                    dc.DrawEllipse(Drawing.Brush(Drawing.Cyan), null, screen[i], 2.5, 2.5);
                }
            }

            var labelIndex = _drag >= 0 ? _drag : _hover;
            if (labelIndex >= 0 && labelIndex < points.Count)
            {
                var p = points[labelIndex];
                DrawBadge(dc, screen[labelIndex], $"{p.Temperature:0}°C  →  {p.Percent:0}%", Drawing.Cyan);
            }
        }

        // 即時工作點
        if (CurrentTemperature is double ct)
        {
            var pct = CurrentPercent ?? (points.Count > 0 ? CurveEvaluator.Interpolate(points, ct) : 0);
            var p = ToScreen(ct, pct);
            var dash = new Pen(Drawing.Brush(Drawing.WithAlpha(Drawing.Teal, 0xA0)), 1) { DashStyle = new DashStyle(new double[] { 3, 3 }, 0) };
            dash.Freeze();
            dc.DrawLine(dash, new Point(p.X, r.Bottom), new Point(p.X, p.Y));
            dc.DrawLine(dash, new Point(r.Left, p.Y), new Point(p.X, p.Y));
            dc.DrawEllipse(Drawing.Brush(Drawing.WithAlpha(Drawing.Teal, 0x45)), null, p, 9, 9);
            dc.DrawEllipse(Drawing.Brush(Drawing.Teal), null, p, 4, 4);
            if (_drag < 0 && _hover < 0)
            {
                DrawBadge(dc, p, $"{ct:0.0}°C · {pct:0}%", Drawing.Teal);
            }
        }
    }

    private void DrawBadge(DrawingContext dc, Point anchor, string text, Color color)
    {
        var r = Plot;
        var label = Drawing.Format(this, text, 11.5, Drawing.Text, Drawing.HudFaceBold);
        var w = label.Width + 14;
        var h = label.Height + 6;
        var x = Math.Clamp(anchor.X - (w / 2), r.Left, r.Right - w);
        var y = anchor.Y - h - 12;
        if (y < r.Top)
        {
            y = anchor.Y + 12;
        }

        var box = new Rect(x, y, w, h);
        dc.DrawRectangle(Drawing.Brush(Color.FromArgb(0xE6, 0x07, 0x10, 0x1E)), Drawing.Pen(Drawing.WithAlpha(color, 0xC0), 1), box);
        dc.DrawText(label, new Point(x + 7, y + 3));
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var pos = e.GetPosition(this);
        if (_drag >= 0 && _working is not null)
        {
            var (t, pct) = FromScreen(pos);
            var lo = _drag > 0 ? _working[_drag - 1].Temperature + 1 : MinTemperature;
            var hi = _drag < _working.Count - 1 ? _working[_drag + 1].Temperature - 1 : MaxTemperature;
            _working[_drag] = new CurvePoint(Math.Clamp(t, lo, Math.Max(lo, hi)), pct);
            InvalidateVisual();
            return;
        }

        var hover = HitTest(pos);
        if (hover != _hover)
        {
            _hover = hover;
            Cursor = hover >= 0 ? Cursors.SizeAll : Cursors.Cross;
            InvalidateVisual();
        }
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        if (_hover >= 0 && _drag < 0)
        {
            _hover = -1;
            InvalidateVisual();
        }
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        Focus();
        var pos = e.GetPosition(this);
        var hit = HitTest(pos);
        if (hit >= 0)
        {
            _working = Current.ToList();
            _drag = hit;
            CaptureMouse();
            e.Handled = true;
            InvalidateVisual();
            return;
        }

        if (e.ClickCount == 2 && Plot.Contains(pos))
        {
            var (t, pct) = FromScreen(pos);
            var list = Current.ToList();
            if (list.Any(p => Math.Abs(p.Temperature - t) < 1))
            {
                return;
            }

            list.Add(new CurvePoint(t, pct));
            Commit(list.OrderBy(p => p.Temperature).ToList());
            e.Handled = true;
        }
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (_drag >= 0)
        {
            EndDrag();
            e.Handled = true;
        }
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        if (_drag >= 0)
        {
            EndDrag();
        }
    }

    protected override void OnMouseRightButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseRightButtonUp(e);
        var hit = HitTest(e.GetPosition(this));
        var list = Current.ToList();
        if (hit >= 0 && list.Count > 2)
        {
            list.RemoveAt(hit);
            _hover = -1;
            Commit(list);
            e.Handled = true;
        }
    }

    private void EndDrag()
    {
        var list = _working;
        _drag = -1;
        if (IsMouseCaptured)
        {
            ReleaseMouseCapture();
        }

        if (list is not null)
        {
            Commit(list);
        }
    }

    private void Commit(List<CurvePoint> list)
    {
        _working = null;
        SetCurrentValue(PointsProperty, list.AsReadOnly());
        InvalidateVisual();
    }
}
