using System.Globalization;
using System.IO.Compression;
using System.Text.Json;

namespace FanCenter.Web;

/// <summary>
/// 最新的 FanCenter 狀態與歷史資料。
/// <list type="bullet">
/// <item>原始資料：每次讀取一筆，保留 30 分鐘（所有數值感測器、風扇轉速與需求、功耗上限）。</item>
/// <item>每分鐘彙整（平均、最低、最高）：保留 24 小時。</item>
/// <item>重要的序列（有角色的感測器、電壓、風扇、功耗上限）的每分鐘資料定期存檔（gzip），重新啟動後接著畫。</item>
/// </list>
/// </summary>
public sealed class StatusStore
{
    public const int FineSeconds = 1800;
    public const int CoarseMinutes = 1440;
    private const int MaxSeries = 3000;

    /// <summary>不記錄歷史的感測器種類（時脈變化快且數量多，資料量、能量累計值沒有趨勢意義）。</summary>
    private static readonly HashSet<string> SkippedKinds = new(StringComparer.Ordinal) { "Clock", "Data", "Energy", "Other" };

    private readonly object _gate = new();
    private readonly Dictionary<string, Series> _series = new(StringComparer.Ordinal);
    private readonly int _fineCapacity;
    private readonly TimeSpan _staleAfter;
    private byte[]? _report;
    private DateTime? _reportTimeUtc;
    private long _lastSequence = -1;
    private DateTime? _lastOkUtc;
    private string? _error;
    private DateTime? _errorSinceUtc;

    public StatusStore(WebOptions options)
    {
        _fineCapacity = (int)Math.Ceiling(FineSeconds / options.PollInterval.TotalSeconds) + 4;
        _staleAfter = TimeSpan.FromSeconds(Math.Max(30, options.PollInterval.TotalSeconds * 10));
    }

    /// <summary>FanCenter 的狀態：waiting（還沒讀過）、ok、starting（引擎尚未完成第一個週期）、stalled（快照停止更新）、unreachable（讀不到）。</summary>
    public string State(DateTime nowUtc)
    {
        lock (_gate)
        {
            return StateLocked(nowUtc);
        }
    }

    private string StateLocked(DateTime nowUtc)
    {
        if (_error is not null)
        {
            return "unreachable";
        }

        if (_report is null)
        {
            return "waiting";
        }

        if (_reportTimeUtc is not DateTime t)
        {
            return "starting";
        }

        return nowUtc - t > _staleAfter ? "stalled" : "ok";
    }

    /// <summary>讀取成功：保存報告並記錄歷史（快照序號沒變就不重複記錄）。</summary>
    public void Update(byte[] json, DateTime nowUtc)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        DateTime? reportTime = root.TryGetProperty("timeUtc", out var tu) && tu.ValueKind == JsonValueKind.String && tu.TryGetDateTime(out var parsed)
            ? parsed.ToUniversalTime()
            : null;
        var sequence = root.TryGetProperty("sequence", out var sq) && sq.TryGetInt64(out var s) ? s : -1;

        lock (_gate)
        {
            _report = json;
            _reportTimeUtc = reportTime;
            _lastOkUtc = nowUtc;
            _error = null;
            _errorSinceUtc = null;
            if (reportTime is null || sequence == _lastSequence)
            {
                return;
            }

            _lastSequence = sequence;
            var unix = new DateTimeOffset(nowUtc).ToUnixTimeMilliseconds();
            foreach (var (id, value, important) in Samples(root))
            {
                if (GetSeries(id, important) is { } series)
                {
                    series.Add(unix, value);
                }
            }
        }
    }

    /// <summary>讀取失敗（FanCenter 沒有執行、沒開本機狀態 API，或逾時）。</summary>
    public bool Fail(string error, DateTime nowUtc)
    {
        lock (_gate)
        {
            var first = _error is null;
            _error = error;
            _errorSinceUtc ??= nowUtc;
            return first;
        }
    }

    /// <summary><c>GET /api/status</c> 的回應：網頁服務資訊、FanCenter 狀態，以及最後一份報告（原樣嵌入）。</summary>
    public byte[] StatusJson(ServiceInfo service, DateTime nowUtc)
    {
        byte[]? report;
        string state;
        DateTime? lastOk, errorSince, reportTime;
        string? error;
        lock (_gate)
        {
            report = _report;
            state = StateLocked(nowUtc);
            lastOk = _lastOkUtc;
            error = _error;
            errorSince = _errorSinceUtc;
            reportTime = _reportTimeUtc;
        }

        using var stream = new MemoryStream(report?.Length + 1024 ?? 1024);
        using (var w = new Utf8JsonWriter(stream))
        {
            w.WriteStartObject();
            w.WriteStartObject("web");
            w.WriteString("version", service.Version);
            w.WriteString("title", service.Title);
            w.WriteString("startedUtc", service.StartedUtc);
            w.WriteString("bootUtc", service.BootUtc());
            w.WriteString("nowUtc", nowUtc);
            w.WriteNumber("pollSeconds", service.PollSeconds);
            w.WriteEndObject();

            w.WriteStartObject("fanCenter");
            w.WriteString("state", state);
            WriteTime(w, "lastOkUtc", lastOk);
            WriteTime(w, "reportTimeUtc", reportTime);
            if (error is not null)
            {
                w.WriteString("error", error);
            }

            WriteTime(w, "errorSinceUtc", errorSince);
            w.WriteEndObject();

            if (report is not null)
            {
                w.WritePropertyName("report");
                w.WriteRawValue(report, skipInputValidation: true);
            }

            w.WriteEndObject();
        }

        return stream.ToArray();
    }

    /// <summary>
    /// <c>GET /api/history</c>：30 分鐘內是原始資料 <c>[秒, 值]</c>，更長是每分鐘彙整 <c>[秒, 平均, 最低, 最高]</c>。
    /// </summary>
    public byte[] HistoryJson(IReadOnlyList<string> ids, int seconds, DateTime nowUtc)
    {
        seconds = Math.Clamp(seconds, 60, CoarseMinutes * 60);
        var fine = seconds <= FineSeconds;
        var nowUnix = new DateTimeOffset(nowUtc).ToUnixTimeSeconds();
        var since = nowUnix - seconds;
        using var stream = new MemoryStream();
        using (var w = new Utf8JsonWriter(stream))
        {
            w.WriteStartObject();
            w.WriteNumber("now", nowUnix);
            w.WriteNumber("seconds", seconds);
            w.WriteString("resolution", fine ? "raw" : "minute");
            w.WriteStartObject("series");
            lock (_gate)
            {
                foreach (var id in ids.Distinct(StringComparer.Ordinal))
                {
                    if (!_series.TryGetValue(id, out var series))
                    {
                        continue;
                    }

                    w.WriteStartArray(id);
                    if (fine)
                    {
                        foreach (var p in series.Fine)
                        {
                            if (p.UnixMs / 1000 < since)
                            {
                                continue;
                            }

                            w.WriteStartArray();
                            w.WriteNumberValue(Math.Round(p.UnixMs / 1000.0, 1));
                            w.WriteNumberValue(Math.Round(p.Value, 2));
                            w.WriteEndArray();
                        }
                    }
                    else
                    {
                        foreach (var b in series.Buckets())
                        {
                            if (b.Minute + 60 < since)
                            {
                                continue;
                            }

                            w.WriteStartArray();
                            w.WriteNumberValue(b.Minute + 30); // 畫在這一分鐘的中間
                            w.WriteNumberValue(Math.Round(b.Average, 2));
                            w.WriteNumberValue(Math.Round(b.Min, 2));
                            w.WriteNumberValue(Math.Round(b.Max, 2));
                            w.WriteEndArray();
                        }
                    }

                    w.WriteEndArray();
                }
            }

            w.WriteEndObject();
            w.WriteEndObject();
        }

        return stream.ToArray();
    }

    /// <summary>把重要序列的每分鐘資料存檔（先寫暫存檔再取代，寫到一半當機也不會壞掉）。</summary>
    public void Save(string path)
    {
        List<(string Id, List<Bucket> Buckets)> data;
        lock (_gate)
        {
            data = _series.Where(s => s.Value.Important)
                          .Select(s => (s.Key, s.Value.Buckets().ToList()))
                          .Where(s => s.Item2.Count > 0)
                          .ToList();
        }

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + ".tmp";
        using (var file = File.Create(temp))
        using (var gzip = new GZipStream(file, CompressionLevel.Optimal))
        using (var w = new Utf8JsonWriter(gzip))
        {
            w.WriteStartObject();
            w.WriteNumber("v", 1);
            w.WriteStartObject("series");
            foreach (var (id, buckets) in data)
            {
                w.WriteStartArray(id);
                foreach (var b in buckets)
                {
                    w.WriteStartArray();
                    w.WriteNumberValue(b.Minute);
                    w.WriteNumberValue(Math.Round(b.Average, 3));
                    w.WriteNumberValue(Math.Round(b.Min, 3));
                    w.WriteNumberValue(Math.Round(b.Max, 3));
                    w.WriteEndArray();
                }

                w.WriteEndArray();
            }

            w.WriteEndObject();
            w.WriteEndObject();
        }

        File.Move(temp, path, overwrite: true);
    }

    /// <summary>載入上次存檔的每分鐘資料（只取 24 小時內）。回傳載入的序列數。</summary>
    public int Load(string path, DateTime nowUtc)
    {
        if (!File.Exists(path))
        {
            return 0;
        }

        var oldest = new DateTimeOffset(nowUtc).ToUnixTimeSeconds() - CoarseMinutes * 60;
        using var file = File.OpenRead(path);
        using var gzip = new GZipStream(file, CompressionMode.Decompress);
        using var doc = JsonDocument.Parse(gzip);
        if (!doc.RootElement.TryGetProperty("series", out var all) || all.ValueKind != JsonValueKind.Object)
        {
            return 0;
        }

        var count = 0;
        lock (_gate)
        {
            foreach (var property in all.EnumerateObject())
            {
                if (GetSeries(property.Name, important: true) is not { } series)
                {
                    break;
                }

                foreach (var item in property.Value.EnumerateArray())
                {
                    if (item.GetArrayLength() < 4)
                    {
                        continue;
                    }

                    var minute = item[0].GetInt64();
                    if (minute >= oldest)
                    {
                        series.AddBucket(new Bucket(minute, item[1].GetDouble(), 1, item[2].GetDouble(), item[3].GetDouble()));
                    }
                }

                count++;
            }
        }

        return count;
    }

    private Series? GetSeries(string id, bool important)
    {
        if (_series.TryGetValue(id, out var series))
        {
            series.Important |= important;
            return series;
        }

        if (_series.Count >= MaxSeries)
        {
            return null;
        }

        series = new Series(_fineCapacity) { Important = important };
        _series[id] = series;
        return series;
    }

    /// <summary>從報告取出要記錄的數值：(序列 Id, 數值, 是否重要)。</summary>
    private static IEnumerable<(string Id, double Value, bool Important)> Samples(JsonElement root)
    {
        if (!root.TryGetProperty("devices", out var devices) || devices.ValueKind != JsonValueKind.Array)
        {
            yield break;
        }

        foreach (var device in devices.EnumerateArray())
        {
            if (device.TryGetProperty("sensors", out var sensors))
            {
                foreach (var sensor in sensors.EnumerateArray())
                {
                    var kind = Text(sensor, "kind");
                    if (kind is null || SkippedKinds.Contains(kind) || Number(sensor, "value") is not double v || Text(sensor, "id") is not { } id)
                    {
                        continue;
                    }

                    var role = Text(sensor, "role");
                    yield return (id, v, (role is not null && role != "None") || kind == "Voltage");
                }
            }

            if (device.TryGetProperty("fans", out var fans))
            {
                foreach (var fan in fans.EnumerateArray())
                {
                    if (Text(fan, "id") is not { } id)
                    {
                        continue;
                    }

                    if ((Number(fan, "dutyPercent") ?? Number(fan, "commandedPercent")) is double duty)
                    {
                        yield return ("fan:" + id, duty, true);
                    }

                    if (Number(fan, "demandPercent") is double demand)
                    {
                        yield return ("demand:" + id, demand, true);
                    }
                }
            }

            if (device.TryGetProperty("powerLimits", out var limits))
            {
                foreach (var limit in limits.EnumerateArray())
                {
                    if (Text(limit, "id") is { } id && Number(limit, "limitWatts") is double watts)
                    {
                        yield return ("limit:" + id, watts, true);
                    }
                }
            }
        }
    }

    private static string? Text(JsonElement e, string name) =>
        e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;

    private static double? Number(JsonElement e, string name) =>
        e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetDouble(out var v) && double.IsFinite(v) ? v : null;

    private static void WriteTime(Utf8JsonWriter w, string name, DateTime? value)
    {
        if (value is DateTime t)
        {
            w.WriteString(name, t.ToString("O", CultureInfo.InvariantCulture));
        }
    }

    private readonly record struct Point(long UnixMs, float Value);

    private readonly record struct Bucket(long Minute, double Sum, int Count, double Min, double Max)
    {
        public double Average => Count == 0 ? 0 : Sum / Count;
    }

    private sealed class Series
    {
        private readonly Ring<Point> _fine;
        private readonly Ring<Bucket> _coarse = new(CoarseMinutes);
        private Bucket? _current;

        public Series(int fineCapacity)
        {
            _fine = new Ring<Point>(fineCapacity);
        }

        public bool Important { get; set; }

        public IEnumerable<Point> Fine => _fine;

        public void Add(long unixMs, double value)
        {
            _fine.Add(new Point(unixMs, (float)value));
            var minute = unixMs / 1000 / 60 * 60;
            if (_current is { } c && c.Minute == minute)
            {
                _current = new Bucket(minute, c.Sum + value, c.Count + 1, Math.Min(c.Min, value), Math.Max(c.Max, value));
                return;
            }

            if (_current is { } done)
            {
                AddBucket(done);
            }

            _current = new Bucket(minute, value, 1, value, value);
        }

        public void AddBucket(Bucket bucket)
        {
            if (_coarse.Last is { } last && bucket.Minute <= last.Minute)
            {
                return;
            }

            _coarse.Add(bucket);
        }

        /// <summary>每分鐘彙整（含進行中的這一分鐘）。</summary>
        public IEnumerable<Bucket> Buckets()
        {
            foreach (var b in _coarse)
            {
                yield return b;
            }

            if (_current is { } c)
            {
                yield return c;
            }
        }
    }

    /// <summary>固定容量的環形緩衝（只在鎖內存取）。</summary>
    private sealed class Ring<T> : IEnumerable<T>
        where T : struct
    {
        private readonly T[] _items;
        private int _start;
        private int _count;

        public Ring(int capacity)
        {
            _items = new T[Math.Max(1, capacity)];
        }

        public T? Last => _count == 0 ? null : _items[(_start + _count - 1) % _items.Length];

        public void Add(T item)
        {
            if (_count < _items.Length)
            {
                _items[(_start + _count) % _items.Length] = item;
                _count++;
            }
            else
            {
                _items[_start] = item;
                _start = (_start + 1) % _items.Length;
            }
        }

        public IEnumerator<T> GetEnumerator()
        {
            for (var i = 0; i < _count; i++)
            {
                yield return _items[(_start + i) % _items.Length];
            }
        }

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }
}

/// <summary>網頁服務本身的資訊。</summary>
public sealed record ServiceInfo(string Version, string Title, DateTime StartedUtc, double PollSeconds)
{
    /// <summary>這台電腦的開機時間（由系統運作時間推算）。</summary>
    public DateTime BootUtc() => DateTime.UtcNow - TimeSpan.FromMilliseconds(Environment.TickCount64);
}
