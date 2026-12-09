using System.Text.Json;
using FanCenter.Core.Hardware.Msi;

namespace FanCenter.Core.Engine;

/// <summary>
/// 當程式取得硬體控制權時記錄「需要還原的東西」。正常結束會清除；
/// 若程式當掉，下次啟動時依記錄把風扇交還硬體、還原功耗上限與 EC 風扇曲線。
/// </summary>
public sealed class RecoveryState
{
    public DateTime UpdatedUtc { get; set; }

    public List<string> OwnedFans { get; set; } = new();

    public Dictionary<string, double> PowerLimitRestore { get; set; } = new();

    public Dictionary<string, string> PowerModeRestore { get; set; } = new();

    public MsiRecoveryState? Msi { get; set; }

    /// <summary>
    /// Ryzen SMU 的 CPU 功耗上限在 FanCenter 第一次修改前的三個值（W：STAPM、Fast、Slow）。
    /// 一個功耗通道背後有三個上限，<see cref="PowerLimitRestore"/> 只記得代表值，當機後要靠這裡還原各自的原值。
    /// </summary>
    public double[]? SmuLimits { get; set; }

    public bool IsEmpty => OwnedFans.Count == 0 && PowerLimitRestore.Count == 0 && PowerModeRestore.Count == 0 && Msi is null && SmuLimits is null;
}

public sealed class RecoveryJournal
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly string? _path;
    private readonly object _gate = new();
    private readonly RecoveryState _current = new();

    public RecoveryJournal(string? path)
    {
        _path = path;
        if (path is not null && File.Exists(path))
        {
            try
            {
                var previous = JsonSerializer.Deserialize<RecoveryState>(File.ReadAllText(path));
                if (previous is not null && !previous.IsEmpty)
                {
                    Previous = previous;
                }
            }
            catch (Exception)
            {
                // 損毀的記錄檔：忽略
            }
        }
    }

    /// <summary>上次執行未正常清除的記錄（代表上次異常結束）。</summary>
    public RecoveryState? Previous { get; private set; }

    public void ClearPrevious() => Previous = null;

    public void Update(Action<RecoveryState> mutate)
    {
        lock (_gate)
        {
            mutate(_current);
            _current.UpdatedUtc = DateTime.UtcNow;
            Persist();
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _current.OwnedFans.Clear();
            _current.PowerLimitRestore.Clear();
            _current.PowerModeRestore.Clear();
            _current.Msi = null;
            _current.SmuLimits = null;
            Persist();
        }
    }

    private void Persist()
    {
        if (_path is null)
        {
            return;
        }

        try
        {
            if (_current.IsEmpty)
            {
                if (File.Exists(_path))
                {
                    File.Delete(_path);
                }

                return;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var tmp = _path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(_current, JsonOptions));
            File.Move(tmp, _path, overwrite: true);
        }
        catch (IOException)
        {
            // 不影響控制
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
