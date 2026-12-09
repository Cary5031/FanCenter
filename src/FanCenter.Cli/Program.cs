using System.Text;
using FanCenter.Cli;

Console.OutputEncoding = Encoding.UTF8;

if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
{
    Commands.PrintHelp();
    return 0;
}

var options = CliOptions.Parse(args.Skip(1));
try
{
    return args[0].ToLowerInvariant() switch
    {
        "list" => Commands.List(options),
        "monitor" => Commands.Monitor(options),
        "profile" => Commands.Profile(options),
        "simulate" => Commands.Simulate(options),
        "fan-test" => Commands.FanTest(options),
        "power-test" => Commands.PowerTest(options),
        "restore" => Commands.Restore(options),
        "msi-dump" => Commands.MsiDump(options),
        "x1pro-dump" => Commands.X1ProDump(options),
        _ => Commands.Unknown(args[0]),
    };
}
catch (CliException ex)
{
    Console.Error.WriteLine($"✖ {ex.Message}");
    return 2;
}
catch (Exception ex)
{
    Console.Error.WriteLine($"✖ 發生錯誤：{ex}");
    return 1;
}
