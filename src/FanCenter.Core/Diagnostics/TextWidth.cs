namespace FanCenter.Core.Diagnostics;

/// <summary>主控台對齊：中日韓全形字元佔兩格。</summary>
public static class TextWidth
{
    public static int Of(string text)
    {
        var width = 0;
        foreach (var c in text)
        {
            width += IsWide(c) ? 2 : 1;
        }

        return width;
    }

    public static string PadRight(string text, int width)
    {
        var w = Of(text);
        return w >= width ? text : text + new string(' ', width - w);
    }

    public static string PadLeft(string text, int width)
    {
        var w = Of(text);
        return w >= width ? text : new string(' ', width - w) + text;
    }

    private static bool IsWide(char c) =>
        c is >= 'ᄀ' and <= 'ᅟ'
            or >= '⺀' and <= '꓏'
            or >= '가' and <= '힣'
            or >= '豈' and <= '﫿'
            or >= '︰' and <= '﹏'
            or >= '＀' and <= '｠'
            or >= '￠' and <= '￦';
}
