namespace FanCenter.Core.Hardware.Nvidia;

/// <summary>一路供電輸入在電阻監測裡的設定。</summary>
/// <param name="Name">顯示名稱，例如「8-pin #1」。</param>
/// <param name="RatedAmps">額定電流（A）：驅動的預設功耗上限 ÷ 12 V。</param>
/// <param name="Monitored">是否比對並發出警示；PCIe 插槽只當作比對的參考。</param>
internal sealed record RailSpec(string Name, double RatedAmps, bool Monitored);

/// <summary>一路線材接頭的狀態。</summary>
internal enum RailHealth
{
    /// <summary>還沒學會基準，或還沒有足夠的高負載資料。</summary>
    Unknown,
    Normal,
    Warning,
    Critical,
}

internal abstract record RailMonitorEvent;

/// <summary>學會基準。<paramref name="ResistanceMilliohms"/> 是各路電阻的估計值，只供記錄參考（見 <see cref="RailResistanceMonitor"/>）。</summary>
internal sealed record BaselineLearned(double RmsMillivolts, IReadOnlyList<double> ResistanceMilliohms) : RailMonitorEvent;

/// <summary>資料夠了，但模型誤差太大，不採用，繼續收集。</summary>
internal sealed record BaselineRejected(double RmsMillivolts) : RailMonitorEvent;

/// <summary>一路線材接頭的狀態改變。</summary>
internal sealed record HealthChanged(int Rail, RailHealth From, RailHealth To, double DeltaMilliohms, double HeatWatts) : RailMonitorEvent;

/// <summary>一段高負載結束：各路線材接頭在這段期間的電阻變化中位數（mΩ；沒有足夠資料時為 null）。</summary>
internal sealed record LoadSessionEnded(TimeSpan Duration, IReadOnlyList<(int Rail, double? DeltaMilliohms)> Deltas) : RailMonitorEvent;

/// <summary>電阻監測的持久化狀態（power-rails.json 裡的一張卡）。</summary>
internal sealed class RailMonitorState
{
    public int Version { get; set; } = RailResistanceMonitor.StateVersion;

    /// <summary>各路名稱（依序）；和目前的卡不同就重新學習。</summary>
    public string[] Rails { get; set; } = [];

    public long Samples { get; set; }

    /// <summary>正規方程式 XᵀX（2M × 2M，依列攤平）。</summary>
    public double[] Ata { get; set; } = [];

    /// <summary>正規方程式 Xᵀy（2M）。</summary>
    public double[] Atb { get; set; } = [];

    public double Yty { get; set; }

    /// <summary>各路低負載的取樣數。</summary>
    public int[] Low { get; set; } = [];

    /// <summary>各路高負載的取樣數。</summary>
    public int[] High { get; set; } = [];

    /// <summary>取樣數到這裡才（再）嘗試解出基準。</summary>
    public long NextSolveAt { get; set; }

    /// <summary>學到的基準：前 M 個是各路偏差 c（V），後 M 個是各路電阻 R（Ω）；還沒學會時為 null。</summary>
    public double[]? Theta { get; set; }

    public double? RmsMillivolts { get; set; }

    public DateTime? LearnedUtc { get; set; }
}

/// <summary>
/// 供電線材＋接頭的電阻監測。
/// <para>
/// 模型：第 j 路在顯示卡端量到的電壓 <c>V_j = U + c_j − R_j·I_j</c>。<c>U</c> 是電源輸出（含電源本身隨負載的壓降與接地的偏移），
/// 各路共用而且會隨時間變；<c>c_j</c> 是各通道量測的固定偏差；<c>R_j</c> 是從電源到顯示卡這一路 12 V 的線材＋接頭電阻。
/// 每個取樣先把各路電壓減去平均，共用的 <c>U</c> 就完全消掉，電源電壓的變動不會被誤判成接頭問題。
/// </para>
/// <para>
/// 學習：累積最小平方法的正規方程式，各路的低負載與高負載資料都夠了才解出基準，之後固定不變。
/// 三路電流高度連動時，「各路電阻等比例增減」和「電源電壓變動」分不開；用很弱的先驗（每路約 8 ± 10 mΩ）固定這個方向，
/// 它不影響學過的負載範圍內的預測，所以個別電阻的估計值只供參考，比對用的是預測的殘差。
/// </para>
/// <para>
/// 比對：每筆取樣用基準預測各路電壓，量到的比預測低多少就是多出來的壓降；減去平均時各路共同的部分已經消掉，
/// 所以只能看各路之間的差異。第 k 路和「同一段時間多出來的壓降最小的另一路」比較（假設至少有一路沒變差），
/// <c>ΔR_k = (多出來的壓降_k − 多出來的壓降_參考) ／ I_k</c>：只有一路變差時其他路約為 0；兩條線材一起變差時以 PCIe 插槽為參考，兩路都量得到。
/// 只用這一路電流達額定一半的取樣，取最近 120 筆的中位數，單一突波不會造成誤判。
/// </para>
/// </summary>
internal sealed class RailResistanceMonitor
{
    internal const int StateVersion = 1;

    // 有效取樣
    internal const double MinAmps = 0.2;
    internal const double MinVolts = 10.5;
    internal const double MaxVolts = 13.5;

    /// <summary>減去平均後超過這個值（V）視為突波，不拿來學習。</summary>
    internal const double MaxLearnDeviation = 0.25;

    // 學習
    internal const double LowFraction = 0.4;
    internal const double HighFraction = 0.6;
    internal const int BandSamples = 180;
    internal const int MinSamples = 600;
    internal const int RetrySamples = 600;
    internal const double MaxRmsMillivolts = 10;
    internal const double PriorOhms = 0.008;

    /// <summary>電阻的脊迴歸權重（A²）＝（量測雜訊 1.5 mV ÷ 先驗寬度 10 mΩ）²。</summary>
    internal const double RidgeResistance = 0.0225;

    /// <summary>偏差的脊迴歸權重：只用來固定「各路偏差同加一個常數」這個量不到的方向。</summary>
    internal const double RidgeOffset = 1e-6;

    // 比對
    internal const double DetectFraction = 0.5;
    internal const int WindowSize = 120;
    internal const int MinWindow = 60;

    /// <summary>以額定電流估算的多出來發熱（W）：達到就「注意」。8-pin（12.5 A）約等於電阻多 3.2 mΩ。</summary>
    internal const double WarningHeatWatts = 0.5;

    /// <summary>以額定電流估算的多出來發熱（W）：達到就「警告」。8-pin 約等於電阻多 9.6 mΩ。</summary>
    internal const double CriticalHeatWatts = 1.5;

    /// <summary>實際多出來的壓降（V）至少要這麼大才判斷，遠大於量測雜訊。</summary>
    internal const double MinDropVolts = 0.015;

    /// <summary>回到較低等級要低於門檻的這個比例，避免在門檻附近反覆切換。</summary>
    internal const double Hysteresis = 0.8;

    // 高負載摘要
    internal static readonly TimeSpan SessionGap = TimeSpan.FromSeconds(120);
    internal const int MinSessionSamples = 120;

    /// <summary>持續高負載超過這個時間就先記錄一次摘要、重新計算（長時間運算時記憶體不會一直增加）。</summary>
    internal static readonly TimeSpan MaxSession = TimeSpan.FromHours(6);

    private readonly int _m;
    private readonly int _p;
    private readonly double[] _row;
    private readonly double[] _y;
    private readonly double[] _amps;
    private readonly Queue<WindowEntry>[] _windows;
    private readonly double?[] _deltas;
    private readonly List<double>[] _sessionDeltas;
    private readonly RailHealth[] _health;
    private readonly List<RailMonitorEvent> _events = new();
    private DateTime? _sessionStart;
    private DateTime _lastHeavy;
    private int _sessionSamples;

    public RailResistanceMonitor(IReadOnlyList<RailSpec> rails, RailMonitorState? stored = null)
    {
        if (rails.Count < 2)
        {
            throw new ArgumentException("至少要兩路有電流讀數", nameof(rails));
        }

        Rails = rails;
        _m = rails.Count;
        _p = 2 * _m;
        _row = new double[_p];
        _y = new double[_m];
        _amps = new double[_m];
        _windows = Enumerable.Range(0, _m).Select(_ => new Queue<WindowEntry>()).ToArray();
        _deltas = new double?[_m];
        _sessionDeltas = Enumerable.Range(0, _m).Select(_ => new List<double>()).ToArray();
        _health = new RailHealth[_m];
        State = IsCompatible(stored) ? stored! : NewState();
    }

    public IReadOnlyList<RailSpec> Rails { get; }

    public RailMonitorState State { get; private set; }

    /// <summary>狀態改過、還沒存檔。</summary>
    public bool Dirty { get; private set; }

    public bool Learned => State.Theta is not null;

    /// <summary>學習進度（0–1）；學會後為 1。</summary>
    public double LearningProgress
    {
        get
        {
            if (Learned)
            {
                return 1;
            }

            var bands = 1.0;
            for (var k = 0; k < _m; k++)
            {
                if (Rails[k].Monitored)
                {
                    bands = Math.Min(bands, (Math.Min(State.Low[k], BandSamples) + Math.Min(State.High[k], BandSamples)) / (2.0 * BandSamples));
                }
            }

            return Math.Min(0.99, Math.Min(bands, (double)State.Samples / MinSamples));
        }
    }

    public RailHealth Health(int rail) => _health[rail];

    /// <summary>最近的高負載取樣換算的電阻變化（mΩ，中位數）；資料不足時為 null。</summary>
    public double? DeltaMilliohms(int rail) => _deltas[rail];

    /// <summary>以額定電流估算的多出來發熱（W）；資料不足時為 null。</summary>
    public double? HeatWatts(int rail) =>
        DeltaMilliohms(rail) is double d ? d / 1000 * Rails[rail].RatedAmps * Rails[rail].RatedAmps : null;

    public void MarkSaved() => Dirty = false;

    /// <summary>清除學到的基準與累積量，重新學習。</summary>
    public void Reset()
    {
        State = NewState();
        foreach (var w in _windows)
        {
            w.Clear();
        }

        Array.Clear(_deltas);
        Array.Clear(_health);
        EndSession();
        Dirty = true;
    }

    /// <summary>加入一個取樣（各路的電壓與電流，順序和 <see cref="Rails"/> 相同），回傳這次發生的事件。</summary>
    public IReadOnlyList<RailMonitorEvent> Add(IReadOnlyList<double?> volts, IReadOnlyList<double?> amps, DateTime nowUtc)
    {
        _events.Clear();
        if (!TryCenter(volts, amps))
        {
            return _events;
        }

        if (Learned)
        {
            Detect(nowUtc);
        }
        else
        {
            Learn(nowUtc);
        }

        return _events;
    }

    private bool TryCenter(IReadOnlyList<double?> volts, IReadOnlyList<double?> amps)
    {
        if (volts.Count != _m || amps.Count != _m)
        {
            return false;
        }

        var sum = 0.0;
        for (var j = 0; j < _m; j++)
        {
            if (volts[j] is not double v || amps[j] is not double a || !double.IsFinite(v) || !double.IsFinite(a)
                || a < MinAmps || v < MinVolts || v > MaxVolts)
            {
                return false;
            }

            _y[j] = v;
            _amps[j] = a;
            sum += v;
        }

        var mean = sum / _m;
        for (var j = 0; j < _m; j++)
        {
            _y[j] -= mean;
        }

        return true;
    }

    /// <summary>第 j 路的設計矩陣列：[P_j·, −P_j·∘I]，P 是減去平均的矩陣（δ − 1/M）。</summary>
    private void BuildRow(int j)
    {
        for (var i = 0; i < _m; i++)
        {
            var pji = (i == j ? 1.0 : 0.0) - (1.0 / _m);
            _row[i] = pji;
            _row[_m + i] = -pji * _amps[i];
        }
    }

    private void Learn(DateTime nowUtc)
    {
        for (var j = 0; j < _m; j++)
        {
            if (Math.Abs(_y[j]) > MaxLearnDeviation)
            {
                return;
            }
        }

        var s = State;
        for (var j = 0; j < _m; j++)
        {
            BuildRow(j);
            for (var a = 0; a < _p; a++)
            {
                s.Atb[a] += _row[a] * _y[j];
                for (var b = 0; b < _p; b++)
                {
                    s.Ata[(a * _p) + b] += _row[a] * _row[b];
                }
            }

            s.Yty += _y[j] * _y[j];
        }

        s.Samples++;
        for (var k = 0; k < _m; k++)
        {
            if (!Rails[k].Monitored)
            {
                continue;
            }

            if (_amps[k] < LowFraction * Rails[k].RatedAmps)
            {
                s.Low[k]++;
            }
            else if (_amps[k] >= HighFraction * Rails[k].RatedAmps)
            {
                s.High[k]++;
            }
        }

        Dirty = true;
        if (HasEnoughData() && s.Samples >= s.NextSolveAt)
        {
            TrySolve(nowUtc);
        }
    }

    private bool HasEnoughData()
    {
        if (State.Samples < MinSamples)
        {
            return false;
        }

        for (var k = 0; k < _m; k++)
        {
            if (Rails[k].Monitored && (State.Low[k] < BandSamples || State.High[k] < BandSamples))
            {
                return false;
            }
        }

        return true;
    }

    private void TrySolve(DateTime nowUtc)
    {
        var s = State;
        var a = new double[_p, _p];
        var b = new double[_p];
        for (var i = 0; i < _p; i++)
        {
            b[i] = s.Atb[i];
            for (var j = 0; j < _p; j++)
            {
                a[i, j] = s.Ata[(i * _p) + j];
            }

            var ridge = i < _m ? RidgeOffset : RidgeResistance;
            a[i, i] += ridge;
            if (i >= _m)
            {
                b[i] += ridge * PriorOhms;
            }
        }

        var theta = SolveSymmetric(a, b);
        if (theta is null)
        {
            s.NextSolveAt = s.Samples + RetrySamples;
            return;
        }

        var rms = RmsMillivolts(s, theta, _p, _m);
        if (rms > MaxRmsMillivolts)
        {
            s.NextSolveAt = s.Samples + RetrySamples;
            _events.Add(new BaselineRejected(rms));
            return;
        }

        s.Theta = theta;
        s.RmsMillivolts = rms;
        s.LearnedUtc = nowUtc;
        _events.Add(new BaselineLearned(rms, theta.Skip(_m).Select(r => r * 1000).ToList()));
    }

    /// <summary>每一個獨立方程式的殘差 RMS（mV）：RSS = yᵀy − 2θᵀ(Xᵀy) + θᵀ(XᵀX)θ，每個取樣 M−1 個獨立方程式。</summary>
    internal static double RmsMillivolts(RailMonitorState s, double[] theta, int p, int m)
    {
        var rss = s.Yty;
        for (var i = 0; i < p; i++)
        {
            rss -= 2 * theta[i] * s.Atb[i];
            for (var j = 0; j < p; j++)
            {
                rss += theta[i] * s.Ata[(i * p) + j] * theta[j];
            }
        }

        var dof = Math.Max(1, s.Samples * (m - 1));
        return Math.Sqrt(Math.Max(0, rss) / dof) * 1000;
    }

    private void Detect(DateTime nowUtc)
    {
        var theta = State.Theta!;
        double[]? drops = null;
        var heavy = false;
        for (var k = 0; k < _m; k++)
        {
            if (!Rails[k].Monitored || _amps[k] < DetectFraction * Rails[k].RatedAmps)
            {
                continue;
            }

            drops ??= ExtraDrops(theta);
            var window = _windows[k];
            window.Enqueue(new WindowEntry(drops, _amps[k]));
            if (window.Count > WindowSize)
            {
                window.Dequeue();
            }

            var (delta, reference) = Estimate(k);
            _deltas[k] = delta * 1000;
            if (reference >= 0)
            {
                _sessionDeltas[k].Add((drops[k] - drops[reference]) / _amps[k]);
            }

            heavy = true;
            UpdateHealth(k);
        }

        if (heavy)
        {
            _sessionStart ??= nowUtc;
            _lastHeavy = nowUtc;
            _sessionSamples++;
            if (nowUtc - _sessionStart >= MaxSession)
            {
                EndSession(report: true);
            }
        }
        else if (_sessionStart is not null && nowUtc - _lastHeavy >= SessionGap)
        {
            EndSession(report: true);
        }
    }

    /// <summary>各路比基準預測多出來的壓降（V）。各路共同的部分（電源電壓的變動）已經消掉，只有各路之間的差異有意義。</summary>
    private double[] ExtraDrops(double[] theta)
    {
        var drops = new double[_m];
        for (var j = 0; j < _m; j++)
        {
            BuildRow(j);
            var predicted = 0.0;
            for (var a = 0; a < _p; a++)
            {
                predicted += _row[a] * theta[a];
            }

            drops[j] = predicted - _y[j];
        }

        return drops;
    }

    /// <summary>
    /// 第 k 路最近的電阻變化（Ω）與比較的參考：同一段時間多出來的壓降（中位數）最小的另一路。資料不足時為 (null, −1)。
    /// </summary>
    private (double? Delta, int Reference) Estimate(int k)
    {
        var window = _windows[k];
        if (window.Count < MinWindow)
        {
            return (null, -1);
        }

        var reference = -1;
        var lowest = double.PositiveInfinity;
        for (var j = 0; j < _m; j++)
        {
            if (j == k)
            {
                continue;
            }

            var drop = Median(window.Select(e => e.Drops[j]));
            if (drop < lowest)
            {
                lowest = drop;
                reference = j;
            }
        }

        return (Median(window.Select(e => (e.Drops[k] - e.Drops[reference]) / e.Amps)), reference);
    }

    private void EndSession(bool report = false)
    {
        if (report && _sessionStart is DateTime start && _sessionSamples >= MinSessionSamples)
        {
            var deltas = Enumerable.Range(0, _m)
                .Where(k => Rails[k].Monitored)
                .Select(k => (k, _sessionDeltas[k].Count >= MinWindow ? Median(_sessionDeltas[k]) * 1000 : (double?)null))
                .ToList();
            _events.Add(new LoadSessionEnded(_lastHeavy - start, deltas));
        }

        _sessionStart = null;
        _sessionSamples = 0;
        foreach (var d in _sessionDeltas)
        {
            d.Clear();
        }
    }

    private void UpdateHealth(int k)
    {
        if (DeltaMilliohms(k) is not double deltaMilliohms)
        {
            return;
        }

        var meanAmps = _windows[k].Average(w => w.Amps);
        var heat = HeatWatts(k)!.Value;
        var drop = deltaMilliohms / 1000 * meanAmps;
        var next = Classify(heat, drop, _health[k]);
        if (next != _health[k])
        {
            _events.Add(new HealthChanged(k, _health[k], next, deltaMilliohms, heat));
            _health[k] = next;
        }
    }

    /// <summary>依多出來的發熱與壓降分級；已在某個等級時，要低於門檻的 <see cref="Hysteresis"/> 才降級。</summary>
    internal static RailHealth Classify(double heatWatts, double dropVolts, RailHealth current)
    {
        bool Above(double heatLimit, double factor) => heatWatts >= heatLimit * factor && dropVolts >= MinDropVolts * factor;

        if (Above(CriticalHeatWatts, 1) || (current == RailHealth.Critical && Above(CriticalHeatWatts, Hysteresis)))
        {
            return RailHealth.Critical;
        }

        if (Above(WarningHeatWatts, 1) || (current >= RailHealth.Warning && Above(WarningHeatWatts, Hysteresis)))
        {
            return RailHealth.Warning;
        }

        return RailHealth.Normal;
    }

    private RailMonitorState NewState() => new()
    {
        Rails = Rails.Select(r => r.Name).ToArray(),
        Ata = new double[_p * _p],
        Atb = new double[_p],
        Low = new int[_m],
        High = new int[_m],
        NextSolveAt = MinSamples,
    };

    private bool IsCompatible(RailMonitorState? s) =>
        s is not null
        && s.Version == StateVersion
        && s.Rails.SequenceEqual(Rails.Select(r => r.Name))
        && s.Ata.Length == _p * _p
        && s.Atb.Length == _p
        && s.Low.Length == _m
        && s.High.Length == _m
        && (s.Theta is null || s.Theta.Length == _p)
        && s.Ata.All(double.IsFinite)
        && s.Atb.All(double.IsFinite)
        && double.IsFinite(s.Yty)
        && (s.Theta is null || s.Theta.All(double.IsFinite));

    /// <summary>一筆高負載取樣：各路多出來的壓降（V），以及這一路的電流（A）。</summary>
    private readonly record struct WindowEntry(double[] Drops, double Amps);

    internal static double Median(IEnumerable<double> values)
    {
        var sorted = values.OrderBy(v => v).ToList();
        var n = sorted.Count;
        return n == 0 ? double.NaN : n % 2 == 1 ? sorted[n / 2] : (sorted[(n / 2) - 1] + sorted[n / 2]) / 2;
    }

    /// <summary>對稱正定矩陣的線性方程式（Cholesky 分解）；不是正定時回傳 null。</summary>
    internal static double[]? SolveSymmetric(double[,] a, double[] b)
    {
        var n = b.Length;
        var l = new double[n, n];
        for (var i = 0; i < n; i++)
        {
            for (var j = 0; j <= i; j++)
            {
                var sum = a[i, j];
                for (var k = 0; k < j; k++)
                {
                    sum -= l[i, k] * l[j, k];
                }

                if (i == j)
                {
                    if (!(sum > 0))
                    {
                        return null;
                    }

                    l[i, i] = Math.Sqrt(sum);
                }
                else
                {
                    l[i, j] = sum / l[j, j];
                }
            }
        }

        var z = new double[n];
        for (var i = 0; i < n; i++)
        {
            var sum = b[i];
            for (var k = 0; k < i; k++)
            {
                sum -= l[i, k] * z[k];
            }

            z[i] = sum / l[i, i];
        }

        var x = new double[n];
        for (var i = n - 1; i >= 0; i--)
        {
            var sum = z[i];
            for (var k = i + 1; k < n; k++)
            {
                sum -= l[k, i] * x[k];
            }

            x[i] = sum / l[i, i];
        }

        return x;
    }
}
