using System.Globalization;

namespace FanCenter.Cli;

internal sealed class CliException : Exception
{
    public CliException(string message) : base(message)
    {
    }
}

/// <summary>簡單的參數解析：位置參數＋ --名稱 值 ／ --旗標。</summary>
internal sealed class CliOptions
{
    private readonly Dictionary<string, string?> _named = new(StringComparer.OrdinalIgnoreCase);

    public List<string> Positional { get; } = new();

    public static CliOptions Parse(IEnumerable<string> args)
    {
        var options = new CliOptions();
        var list = args.ToList();
        for (var i = 0; i < list.Count; i++)
        {
            var arg = list[i];
            if (arg.StartsWith("--", StringComparison.Ordinal))
            {
                var name = arg[2..];
                string? value = null;
                if (i + 1 < list.Count && !list[i + 1].StartsWith("--", StringComparison.Ordinal))
                {
                    value = list[++i];
                }

                options._named[name] = value;
            }
            else
            {
                options.Positional.Add(arg);
            }
        }

        return options;
    }

    public bool Has(string name) => _named.ContainsKey(name);

    public string? Get(string name) => _named.GetValueOrDefault(name);

    public double Double(string name, double fallback)
    {
        if (Get(name) is not string text)
        {
            return fallback;
        }

        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
            ? value
            : throw new CliException($"--{name} 需要數字（收到「{text}」）");
    }

    public T Enum<T>(string name, T fallback)
        where T : struct, Enum
    {
        if (Get(name) is not string text)
        {
            return fallback;
        }

        return System.Enum.TryParse<T>(text, ignoreCase: true, out var value)
            ? value
            : throw new CliException($"--{name} 可用值：{string.Join(", ", System.Enum.GetNames<T>())}");
    }

    public string Require(int index, string what) =>
        index < Positional.Count ? Positional[index] : throw new CliException($"缺少參數：{what}");

    public double RequireDouble(int index, string what)
    {
        var text = Require(index, what);
        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
            ? value
            : throw new CliException($"{what} 需要數字（收到「{text}」）");
    }
}
