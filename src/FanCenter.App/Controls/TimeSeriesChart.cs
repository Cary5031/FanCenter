using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace FanCenter.App.Controls;

public readonly record struct ChartPoint(DateTime Time, double Value);

/// <summary>一條曲線（不可變；資料變了就換一個新的物件）。</summary>
public sealed record ChartSeries(
    string Name,
    Color Color,
    IReadOnlyList<ChartPoint> Points,
    bool RightAxis = false,
    bool Dashed = false,
    bool Fill = false,
    string Unit = "°C",
    int Decimals = 0)
{
    public double? Latest => Points.Count > 0 ? Points[^1].Value : null;
}

/// <summary>
/// 時間序列圖：左軸溫度、右軸百分比／瓦特，自動範圍與「好看」刻度，
/// 曲線下漸層填色、最新點發光，上方圖例顯示即時數值。
/// </summary>
public sealed class TimeSeriesChart : FrameworkElement
{
    public static readonly DependencyProperty SeriesProperty = Register(nameof(Series), typeof(IReadOnlyList<ChartSeries>), null);
    public static readonly DependencyProperty WindowSecondsProperty = Register(nameof(WindowSeconds), typeof(double), 300.0);
    public static readonly DependencyProperty NowProperty = Register(nameof(Now), typeof(DateTime), DateTime.MinValue);
    public static readonly DependencyProperty LeftMinimumProperty = Register(nameof(LeftMinimum), typeof(double?), null);
    public static readonly DependencyProperty LeftMaximumProperty = Register(nameof(LeftMaximum), typeof(double?), null);
    public static readonly DependencyProperty RightMinimumProperty = Register(nameof(RightMinimum), typeof(double), 0.0);
    public static readonly DependencyProperty RightMaximumProperty = Register(nameof(RightMaximum), typeof(double?), 100.0);
    public static readonly DependencyProperty LeftUnitProperty = Register(nameof(LeftUnit), typeof(string), "°C");
    public static readonly DependencyProperty RightUnitProperty = Register(nameof(RightUnit), typeof(string), "%");
    public static readonly DependencyProperty ShowLegendProperty = Register(nameof(ShowLegend), typeof(bool), true);

    public IReadOnlyList<ChartSeries>? Series
    {
        get => (IReadOnlyList<ChartSeries>?)GetValue(SeriesProperty);
        set => SetValue(SeriesProperty, value);
    }

    public double WindowSeconds
    {
        get => (double)GetValue(WindowSecondsProperty);
        set => SetValue(WindowSecondsProperty, value);
    }

    /// <summary>圖的右端時間；MinValue 代表用最新資料點的時間。</summary>
    public DateTime Now
    {
        get => (DateTime)GetValue(NowProperty);
        set => SetValue(NowProperty, value);
    }

    public double? LeftMinimum
    {
        get => (double?)GetValue(LeftMinimumProperty);
        set => SetValue(LeftMinimumProperty, value);
    }

    public double? LeftMaximum
    {
        get => (double?)GetValue(LeftMaximumProperty);
        set => SetValue(LeftMaximumProperty, value);
    }

    public double RightMinimum
    {
        get => (double)GetValue(RightMinimumProperty);
        set => SetValue(RightMinimumProperty, value);
    }

    /// <summary>右軸上限；null 代表自動。</summary>
    public double? RightMaximum
    {
        get => (double?)GetValue(RightMaximumProperty);
        set => SetValue(RightMaximumProperty, value);
    }

    public string LeftUnit
    {
        get => (string)GetValue(LeftUnitProperty);
        set => SetValue(LeftUnitProperty, value);
    }

    public string RightUnit
    {
        get => (string)GetValue(RightUnitProperty);
        set => SetValue(RightUnitProperty, value);
    }

    public bool ShowLegend
    {
        get => (bool)GetValue(ShowLegendProperty);
        set => SetValue(ShowLegendProperty, value);
    }

    private static DependencyProperty Register(string name, Type type, object? defaultValue) =>
        DependencyProperty.Register(name, type, typeof(TimeSeriesChart), new FrameworkPropertyMetadata(defaultValue, FrameworkPropertyMetadataOptions.AffectsRender));

    protected override void OnRender(DrawingContext dc)
    {
        var w = ActualWidth;
        var h = ActualHeight;
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, w, h)); // 可點擊
        var series = Series ?? Array.Empty<ChartSeries>();
        var hasRight = series.Any(s => s.RightAxis);
        var top = ShowLegend ? 26.0 : 22.0; // 無圖例時仍保留軸單位的空間
        var plot = new Rect(40, top, Math.Max(10, w - 40 - (hasRight ? 40 : 12)), Math.Max(10, h - top - 22));
        if (w < 80 || h < 60)
        {
            return;
        }

        var now = Now != DateTime.MinValue
            ? Now
            : series.Where(s => s.Points.Count > 0).Select(s => s.Points[^1].Time).DefaultIfEmpty(DateTime.UtcNow).Max();
        var window = Math.Max(10, WindowSeconds);
        var start = now.AddSeconds(-window);

        // 左軸範圍
        var leftValues = series.Where(s => !s.RightAxis).SelectMany(s => s.Points).Where(p => p.Time >= start).Select(p => p.Value).ToList();
        double lMin, lMax;
        if (leftValues.Count > 0)
        {
            lMin = LeftMinimum ?? leftValues.Min();
            lMax = LeftMaximum ?? leftValues.Max();
        }
        else
        {
            (lMin, lMax) = (LeftMinimum ?? 30, LeftMaximum ?? 90);
        }

        if (lMax - lMin < 10)
        {
            var mid = (lMax + lMin) / 2;
            lMin = mid - 5;
            lMax = mid + 5;
        }

        var step = Drawing.NiceStep(lMax - lMin, 4);
        lMin = Math.Floor(lMin / step) * step;
        lMax = Math.Ceiling(lMax / step) * step;

        var rMin = RightMinimum;
        var rMax = RightMaximum ?? Math.Max(rMin + 10, series.Where(s => s.RightAxis).SelectMany(s => s.Points).Where(p => p.Time >= start).Select(p => p.Value).DefaultIfEmpty(rMin + 10).Max() * 1.15);
        if (RightMaximum is null)
        {
            var rStep = Drawing.NiceStep(rMax - rMin, 4);
            rMax = Math.Ceiling(rMax / rStep) * rStep;
        }

        double X(DateTime t) => plot.Left + (plot.Width * (t - start).TotalSeconds / window);
        double YL(double v) => plot.Bottom - (plot.Height * (v - lMin) / Math.Max(1e-6, lMax - lMin));
        double YR(double v) => plot.Bottom - (plot.Height * (v - rMin) / Math.Max(1e-6, rMax - rMin));

        // 格線與刻度
        var grid = Drawing.Pen(Drawing.WithAlpha(Drawing.Line, 0xB0), 1);
        var gridFaint = Drawing.Pen(Drawing.WithAlpha(Drawing.Line, 0x60), 1);
        for (var v = lMin; v <= lMax + 1e-6; v += step)
        {
            var y = Math.Round(YL(v)) + 0.5;
            dc.DrawLine(grid, new Point(plot.Left, y), new Point(plot.Right, y));
            var label = Drawing.Format(this, v.ToString("0", CultureInfo.InvariantCulture), 10.5, Drawing.TextMute);
            dc.DrawText(label, new Point(plot.Left - 6 - label.Width, y - (label.Height / 2)));
        }

        if (hasRight)
        {
            // 右軸用自己的整齊刻度（0/25/50/75/100）＋短刻線；硬對齊左軸格線會出現 33、67 這類數字
            var rTick = Drawing.NiceStep(rMax - rMin, 4);
            var tickPen = Drawing.Pen(Drawing.Line, 1);
            for (var rv = rMin; rv <= rMax + 1e-6; rv += rTick)
            {
                var y = Math.Round(YR(rv)) + 0.5;
                dc.DrawLine(tickPen, new Point(plot.Right, y), new Point(plot.Right + 3, y));
                var rl = Drawing.Format(this, rv.ToString("0", CultureInfo.InvariantCulture), 10.5, Drawing.TextMute);
                dc.DrawText(rl, new Point(plot.Right + 6, y - (rl.Height / 2)));
            }
        }

        // 單位放在最上方刻度文字（以 plot.Top 垂直置中）的上面，不與數字重疊
        const double tickHalf = 7.5;
        var unitL = Drawing.Format(this, LeftUnit, 10, Drawing.TextMute);
        dc.DrawText(unitL, new Point(plot.Left - 6 - unitL.Width, Math.Max(0, plot.Top - tickHalf - unitL.Height)));
        if (hasRight)
        {
            var unitR = Drawing.Format(this, RightUnit, 10, Drawing.TextMute);
            dc.DrawText(unitR, new Point(plot.Right + 6, Math.Max(0, plot.Top - tickHalf - unitR.Height)));
        }

        var timeStep = window <= 120 ? 30 : window <= 600 ? 60 : window <= 1800 ? 300 : 600;
        for (var s = 0.0; s <= window + 1e-6; s += timeStep)
        {
            var x = Math.Round(plot.Right - (plot.Width * s / window)) + 0.5;
            dc.DrawLine(gridFaint, new Point(x, plot.Top), new Point(x, plot.Bottom));
            var text = s < 1 ? "現在" : s < 60 ? $"-{s:0}s" : $"-{s / 60:0}m";
            var label = Drawing.Format(this, text, 10.5, Drawing.TextMute, Drawing.UiFace);
            dc.DrawText(label, new Point(Math.Min(plot.Right - label.Width, Math.Max(plot.Left, x - (label.Width / 2))), plot.Bottom + 4));
        }

        // 外框
        dc.DrawLine(Drawing.Pen(Drawing.WithAlpha(Drawing.Cyan, 0x50), 1), new Point(plot.Left, plot.Bottom + 0.5), new Point(plot.Right, plot.Bottom + 0.5));

        // 曲線
        dc.PushClip(new RectangleGeometry(new Rect(plot.Left, plot.Top - 6, plot.Width + 6, plot.Height + 12)));
        foreach (var s in series)
        {
            var points = s.Points;
            var first = FirstVisible(points, start);
            if (first < 0)
            {
                continue;
            }

            Func<double, double> y = s.RightAxis ? YR : YL;
            var line = new StreamGeometry();
            using (var g = line.Open())
            {
                g.BeginFigure(new Point(X(points[first].Time), y(points[first].Value)), false, false);
                for (var i = first + 1; i < points.Count; i++)
                {
                    g.LineTo(new Point(X(points[i].Time), y(points[i].Value)), true, true);
                }
            }

            line.Freeze();

            if (s.Fill && points.Count - first > 1)
            {
                var area = new StreamGeometry();
                using (var g = area.Open())
                {
                    g.BeginFigure(new Point(X(points[first].Time), plot.Bottom), true, true);
                    for (var i = first; i < points.Count; i++)
                    {
                        g.LineTo(new Point(X(points[i].Time), y(points[i].Value)), true, true);
                    }

                    g.LineTo(new Point(X(points[^1].Time), plot.Bottom), true, true);
                }

                area.Freeze();
                var fill = new LinearGradientBrush(Drawing.WithAlpha(s.Color, 0x38), Drawing.WithAlpha(s.Color, 0x00), 90);
                fill.Freeze();
                dc.DrawGeometry(fill, null, area);
            }

            var pen = new Pen(Drawing.Brush(s.Color), s.Dashed ? 1.4 : 1.8) { LineJoin = PenLineJoin.Round };
            if (s.Dashed)
            {
                pen.DashStyle = new DashStyle(new double[] { 3, 2 }, 0);
            }

            pen.Freeze();
            dc.DrawGeometry(null, Drawing.Pen(Drawing.WithAlpha(s.Color, 0x28), 5, PenLineCap.Round), line);
            dc.DrawGeometry(null, pen, line);

            var last = new Point(X(points[^1].Time), y(points[^1].Value));
            dc.DrawEllipse(Drawing.Brush(Drawing.WithAlpha(s.Color, 0x45)), null, last, 6, 6);
            dc.DrawEllipse(Drawing.Brush(s.Color), null, last, 2.6, 2.6);
        }

        dc.Pop();

        // 圖例
        if (ShowLegend)
        {
            var x = plot.Left;
            foreach (var s in series)
            {
                var value = s.Latest is double v ? v.ToString("F" + s.Decimals, CultureInfo.InvariantCulture) + s.Unit : "--";
                var name = Drawing.Format(this, s.Name, 11.5, Drawing.TextDim, Drawing.UiFace);
                var val = Drawing.Format(this, value, 12, Drawing.Text, Drawing.HudFaceBold);
                if (x + 14 + name.Width + 6 + val.Width > plot.Right + 30)
                {
                    break;
                }

                var cy = 9.0;
                if (s.Dashed)
                {
                    var dash = Drawing.Pen(s.Color, 2);
                    dc.DrawLine(dash, new Point(x, cy), new Point(x + 4, cy));
                    dc.DrawLine(dash, new Point(x + 6, cy), new Point(x + 10, cy));
                }
                else
                {
                    dc.DrawRectangle(Drawing.Brush(s.Color), null, new Rect(x, cy - 1.5, 10, 3));
                }

                dc.DrawText(name, new Point(x + 14, cy - (name.Height / 2)));
                dc.DrawText(val, new Point(x + 14 + name.Width + 6, cy - (val.Height / 2)));
                x += 14 + name.Width + 6 + val.Width + 18;
            }
        }
    }

    private static int FirstVisible(IReadOnlyList<ChartPoint> points, DateTime start)
    {
        if (points.Count == 0 || points[^1].Time < start)
        {
            return -1;
        }

        // 二分搜尋第一個 >= start 的點，再往前一點讓線從左邊界接進來
        int lo = 0, hi = points.Count - 1;
        while (lo < hi)
        {
            var mid = (lo + hi) / 2;
            if (points[mid].Time < start)
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid;
            }
        }

        return Math.Max(0, lo - 1);
    }
}
