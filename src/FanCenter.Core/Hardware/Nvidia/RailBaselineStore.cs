using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace FanCenter.Core.Hardware.Nvidia;

/// <summary>
/// 接頭電阻監測的持久化（%AppData%\FanCenter\power-rails.json）：每張卡一筆，學習中的累積量與學到的基準。
/// 鍵是 GPU UUID 的雜湊值，不把硬體識別碼原樣寫進檔案。只在控制引擎執行緒存取。
/// </summary>
internal sealed class RailBaselineStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = false };
    private readonly string? _path;
    private readonly bool _readOnly;
    private readonly Dictionary<string, RailMonitorState> _states = new(StringComparer.Ordinal);

    /// <param name="path">存檔位置；null 表示不讀也不寫。</param>
    /// <param name="readOnly">只讀不寫（命令列工具：學習與存檔交給常駐的圖形介面，避免蓋掉它的資料）。</param>
    public RailBaselineStore(string? path, bool readOnly = false)
    {
        _path = path;
        _readOnly = readOnly;
        if (path is null || !File.Exists(path))
        {
            return;
        }

        try
        {
            var stored = JsonSerializer.Deserialize<Dictionary<string, RailMonitorState>>(File.ReadAllText(path), JsonOptions);
            if (stored is not null)
            {
                foreach (var (k, v) in stored)
                {
                    if (v is not null)
                    {
                        _states[k] = v;
                    }
                }
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // 損毀或讀不到：重新學習
        }
    }

    /// <summary>可以寫入檔案（有存檔位置而且不是唯讀）。</summary>
    public bool CanSave => _path is not null && !_readOnly;

    public RailMonitorState? Get(string key) => _states.TryGetValue(key, out var s) ? s : null;

    public void Put(string key, RailMonitorState state) => _states[key] = state;

    /// <summary>寫入檔案（先寫暫存檔再取代）；失敗時丟出例外，由呼叫端記錄。</summary>
    public void Save()
    {
        if (_readOnly || _path is not { } path)
        {
            return;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(_states, JsonOptions));
        File.Move(tmp, path, overwrite: true);
    }

    /// <summary>清除所有卡的基準並刪除檔案。</summary>
    public void Clear()
    {
        _states.Clear();
        if (!_readOnly && _path is { } path && File.Exists(path))
        {
            File.Delete(path);
        }
    }

    /// <summary>以 GPU 識別碼（NVML UUID；讀不到時用名稱與 PCI 位址）的 SHA-256 前 16 個十六進位字元當作鍵。</summary>
    public static string KeyFor(string identity) =>
        "gpu-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)))[..16].ToLowerInvariant();
}
