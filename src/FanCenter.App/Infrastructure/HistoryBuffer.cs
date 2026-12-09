using FanCenter.App.Controls;
using FanCenter.Core.Engine;

namespace FanCenter.App.Infrastructure;

/// <summary>
/// 各感測器的歷史數值（環形緩衝）。由控制引擎執行緒寫入，UI 執行緒讀取副本。
/// 除了感測器 Id，也記錄 <c>demand:風扇Id</c>（智慧需求）與 <c>limit:通道Id</c>（功耗上限）。
/// </summary>
public sealed class HistoryBuffer
{
    private readonly object _gate = new();
    private readonly Dictionary<string, Ring> _series = new(StringComparer.OrdinalIgnoreCase);
    private readonly int _capacity;

    public HistoryBuffer(int capacity = 1800)
    {
        _capacity = capacity;
    }

    public static string DemandKey(string fanId) => "demand:" + fanId;

    public static string LimitKey(string channelId) => "limit:" + channelId;

    public void Record(EngineSnapshot snapshot)
    {
        var t = snapshot.TimeUtc;
        lock (_gate)
        {
            foreach (var (id, sample) in snapshot.Sensors)
            {
                if (sample.Value is double v)
                {
                    Add(id, t, v);
                }
            }

            foreach (var fan in snapshot.Fans)
            {
                if (fan.DemandPercent is double d)
                {
                    Add(DemandKey(fan.FanId), t, d);
                }
            }

            foreach (var limit in snapshot.PowerLimits)
            {
                if (limit.LimitWatts is double w)
                {
                    Add(LimitKey(limit.ChannelId), t, w);
                }
            }
        }
    }

    /// <summary>取得 <paramref name="since"/> 之後的資料（副本）。</summary>
    public IReadOnlyList<ChartPoint> Get(string? id, DateTime since)
    {
        if (id is null)
        {
            return Array.Empty<ChartPoint>();
        }

        lock (_gate)
        {
            return _series.TryGetValue(id, out var ring) ? ring.Since(since) : Array.Empty<ChartPoint>();
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _series.Clear();
        }
    }

    private void Add(string id, DateTime t, double v)
    {
        if (!_series.TryGetValue(id, out var ring))
        {
            ring = new Ring(_capacity);
            _series[id] = ring;
        }

        ring.Add(new ChartPoint(t, v));
    }

    private sealed class Ring
    {
        private readonly ChartPoint[] _items;
        private int _start;
        private int _count;

        public Ring(int capacity)
        {
            _items = new ChartPoint[capacity];
        }

        public void Add(ChartPoint p)
        {
            if (_count > 0 && p.Time <= this[_count - 1].Time)
            {
                return; // 時間倒退（不應發生）：略過
            }

            if (_count < _items.Length)
            {
                _items[(_start + _count) % _items.Length] = p;
                _count++;
            }
            else
            {
                _items[_start] = p;
                _start = (_start + 1) % _items.Length;
            }
        }

        private ChartPoint this[int i] => _items[(_start + i) % _items.Length];

        public IReadOnlyList<ChartPoint> Since(DateTime since)
        {
            // 二分搜尋第一個 >= since 的點，多帶一個點讓曲線從左邊界接進來
            int lo = 0, hi = _count;
            while (lo < hi)
            {
                var mid = (lo + hi) / 2;
                if (this[mid].Time < since)
                {
                    lo = mid + 1;
                }
                else
                {
                    hi = mid;
                }
            }

            var first = Math.Max(0, lo - 1);
            var result = new ChartPoint[_count - first];
            for (var i = first; i < _count; i++)
            {
                result[i - first] = this[i];
            }

            return result;
        }
    }
}
