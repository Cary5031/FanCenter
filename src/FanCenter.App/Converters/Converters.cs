using System.Collections;
using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace FanCenter.App.Converters;

/// <summary>RadioButton.IsChecked ↔ 列舉值（ConverterParameter 為列舉名稱）。</summary>
public sealed class EnumEqualsConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is not null && string.Equals(value.ToString(), parameter as string, StringComparison.OrdinalIgnoreCase);

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is true && parameter is string name)
        {
            var type = Nullable.GetUnderlyingType(targetType) ?? targetType;
            if (type.IsEnum)
            {
                return Enum.Parse(type, name, ignoreCase: true);
            }

            if (type == typeof(int))
            {
                return int.Parse(name, CultureInfo.InvariantCulture);
            }

            if (type == typeof(double))
            {
                return double.Parse(name, CultureInfo.InvariantCulture);
            }

            return name;
        }

        return Binding.DoNothing;
    }
}

/// <summary>
/// 依值決定是否顯示：false／null／空字串／空集合／0 → Collapsed。
/// ConverterParameter＝"invert" 反向；"hidden" 用 Hidden 取代 Collapsed。
/// 也可用 "=值" 比較字串（例如列舉）：<c>ConverterParameter="=Smart"</c>。
/// </summary>
public sealed class VisibleConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var p = parameter as string ?? string.Empty;
        bool visible;
        if (p.StartsWith('=') || p.StartsWith("!="))
        {
            var negate = p.StartsWith("!=");
            var options = p[(negate ? 2 : 1)..].Split('|');
            visible = options.Any(o => string.Equals(value?.ToString(), o, StringComparison.OrdinalIgnoreCase)) ^ negate;
        }
        else
        {
            visible = value switch
            {
                null => false,
                bool b => b,
                string s => s.Length > 0,
                int i => i != 0,
                double d => d != 0 && !double.IsNaN(d),
                ICollection c => c.Count > 0,
                _ => true,
            };
            if (p.Contains("invert", StringComparison.OrdinalIgnoreCase))
            {
                visible = !visible;
            }
        }

        return visible ? Visibility.Visible : p.Contains("hidden", StringComparison.OrdinalIgnoreCase) ? Visibility.Hidden : Visibility.Collapsed;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => Binding.DoNothing;
}

/// <summary>色調 → 畫刷（文字色）。</summary>
public sealed class ToneBrushConverter : IValueConverter
{
    private static readonly Dictionary<Controls.Tone, System.Windows.Media.SolidColorBrush> Cache = new();

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var tone = value is Controls.Tone t ? t : Controls.Tone.Mute;
        if (!Cache.TryGetValue(tone, out var brush))
        {
            brush = new System.Windows.Media.SolidColorBrush(Controls.Chip.ColorOf(tone));
            brush.Freeze();
            Cache[tone] = brush;
        }

        return brush;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => Binding.DoNothing;
}

/// <summary>色彩 → 畫刷。</summary>
public sealed class ColorBrushConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var brush = new System.Windows.Media.SolidColorBrush(value is System.Windows.Media.Color c ? c : System.Windows.Media.Colors.Transparent);
        brush.Freeze();
        return brush;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => Binding.DoNothing;
}

/// <summary>布林反向。</summary>
public sealed class NotConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value is not true;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => value is not true;
}

/// <summary>可為 null 的數字格式化：ConverterParameter 為格式（例如 "0.0"），null 顯示「--」。</summary>
public sealed class NumberConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var format = parameter as string ?? "0";
        return value switch
        {
            double d when double.IsFinite(d) => d.ToString(format, CultureInfo.InvariantCulture),
            float f when float.IsFinite(f) => f.ToString(format, CultureInfo.InvariantCulture),
            int i => i.ToString(format, CultureInfo.InvariantCulture),
            _ => "--",
        };
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => Binding.DoNothing;
}
