using System.Collections.Concurrent;
using System.Text;

namespace FanCenter.Core.Diagnostics;

public enum LogLevel
{
    Debug,
    Info,
    Warning,
    Error,
}

public sealed record LogEntry(DateTime Time, LogLevel Level, string Message);

public interface ILogSink
{
    void Write(LogLevel level, string message, Exception? exception = null);
}

public static class LogExtensions
{
    public static void Debug(this ILogSink log, string message) => log.Write(LogLevel.Debug, message);

    public static void Info(this ILogSink log, string message) => log.Write(LogLevel.Info, message);

    public static void Warn(this ILogSink log, string message, Exception? ex = null) => log.Write(LogLevel.Warning, message, ex);

    public static void Error(this ILogSink log, string message, Exception? ex = null) => log.Write(LogLevel.Error, message, ex);
}

/// <summary>執行緒安全的記錄器：寫入每日檔案並保留最近的記錄供 UI 顯示。</summary>
public sealed class AppLog : ILogSink, IDisposable
{
    private const int RingSize = 400;
    private readonly ConcurrentQueue<LogEntry> _ring = new();
    private readonly object _fileLock = new();
    private readonly string? _directory;
    private readonly LogLevel _minimumFileLevel;
    private StreamWriter? _writer;
    private DateTime _writerDate;

    public AppLog(string? directory, LogLevel minimumFileLevel = LogLevel.Info, bool echoToConsole = false)
    {
        _directory = directory;
        _minimumFileLevel = minimumFileLevel;
        EchoToConsole = echoToConsole;
        if (_directory is not null)
        {
            Directory.CreateDirectory(_directory);
        }
    }

    public bool EchoToConsole { get; set; }

    public event Action<LogEntry>? EntryAdded;

    public IReadOnlyList<LogEntry> Recent => _ring.ToArray();

    public void Write(LogLevel level, string message, Exception? exception = null)
    {
        var text = exception is null ? message : $"{message}：{exception.GetType().Name}: {exception.Message}";
        var entry = new LogEntry(DateTime.Now, level, text);
        if (level >= LogLevel.Info)
        {
            _ring.Enqueue(entry);
            while (_ring.Count > RingSize && _ring.TryDequeue(out _))
            {
            }
        }

        if (EchoToConsole)
        {
            Console.WriteLine($"[{entry.Time:HH:mm:ss}] {level,-7} {text}");
        }

        if (_directory is not null && level >= _minimumFileLevel)
        {
            WriteFile(entry, exception);
        }

        if (level >= LogLevel.Info)
        {
            EntryAdded?.Invoke(entry);
        }
    }

    private void WriteFile(LogEntry entry, Exception? exception)
    {
        lock (_fileLock)
        {
            try
            {
                if (_writer is null || _writerDate != entry.Time.Date)
                {
                    _writer?.Dispose();
                    var path = Path.Combine(_directory!, $"fancenter-{entry.Time:yyyyMMdd}.log");
                    _writer = new StreamWriter(new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite), new UTF8Encoding(false))
                    {
                        AutoFlush = true,
                    };
                    _writerDate = entry.Time.Date;
                }

                _writer.WriteLine($"{entry.Time:yyyy-MM-dd HH:mm:ss.fff} [{entry.Level}] {entry.Message}");
                if (exception is not null && entry.Level >= LogLevel.Error)
                {
                    _writer.WriteLine(exception.ToString());
                }
            }
            catch (IOException)
            {
                // 記錄失敗不可影響控制迴圈
            }
        }
    }

    public void Dispose()
    {
        lock (_fileLock)
        {
            _writer?.Dispose();
            _writer = null;
        }
    }
}

public sealed class NullLog : ILogSink
{
    public static readonly NullLog Instance = new();

    public void Write(LogLevel level, string message, Exception? exception = null)
    {
    }
}
