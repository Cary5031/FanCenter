using System.Text.Json;
using FanCenter.Core.Model;

namespace FanCenter.Core.Control;

/// <summary>學習到的熱模型持久化（models.json），讓學習成果跨次啟動保留。</summary>
public sealed class ModelStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = false };
    private readonly string? _path;
    private readonly object _gate = new();
    private readonly Dictionary<string, SteadyStateModel> _models = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, SteadyStateModelState> _stored = new(StringComparer.OrdinalIgnoreCase);
    private volatile bool _dirty;

    public ModelStore(string? path)
    {
        _path = path;
        if (path is null || !File.Exists(path))
        {
            return;
        }

        try
        {
            var stored = JsonSerializer.Deserialize<Dictionary<string, SteadyStateModelState>>(File.ReadAllText(path), JsonOptions);
            if (stored is not null)
            {
                foreach (var (k, v) in stored)
                {
                    _stored[k] = v;
                }
            }
        }
        catch (Exception)
        {
            // 損毀的模型檔：重新學習
        }
    }

    public bool IsDirty => _dirty;

    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _models.Keys.Union(_stored.Keys, StringComparer.OrdinalIgnoreCase).Count();
            }
        }
    }

    public SteadyStateModel GetOrCreate(string key, SensorRole role)
    {
        lock (_gate)
        {
            if (_models.TryGetValue(key, out var model))
            {
                return model;
            }

            var prior = SmartTuningTable.PriorFor(role);
            model = Restore(_stored.GetValueOrDefault(key), prior);
            _models[key] = model;
            return model;
        }
    }

    /// <summary>讀入學到的模型；內容損毀（例如缺欄位）就從先驗重新學習，不讓那個風扇每個週期都失敗。</summary>
    private static SteadyStateModel Restore(SteadyStateModelState? state, ThermalPrior prior)
    {
        if (state is not null)
        {
            try
            {
                return SteadyStateModel.Import(state, prior);
            }
            catch (Exception)
            {
                // 損毀的項目：重新學習
            }
        }

        return new SteadyStateModel(prior);
    }

    public void MarkDirty() => _dirty = true;

    public void Save()
    {
        if (_path is null)
        {
            return;
        }

        lock (_gate)
        {
            foreach (var (k, m) in _models)
            {
                _stored[k] = m.Export();
            }

            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                var tmp = _path + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(_stored, JsonOptions));
                File.Move(tmp, _path, overwrite: true);
                _dirty = false;
            }
            catch (IOException)
            {
            }
        }
    }

    /// <summary>清除所有學習資料（下一次取用時以先驗重新開始）。</summary>
    public void Reset()
    {
        lock (_gate)
        {
            _models.Clear();
            _stored.Clear();
            _dirty = false;
            if (_path is not null && File.Exists(_path))
            {
                File.Delete(_path);
            }
        }
    }
}
