namespace FanCenter.Core.Control;

/// <summary>
/// 熱模型參數的先驗（RLS 初始值與不確定度）。
/// <paramref name="MemoryFloorRatio"/>：記憶體負載係數的下限＝此比例 × 功耗係數（0＝不可為負）。
/// </summary>
public sealed record ThermalPrior(
    double ThetaPower,
    double ThetaMemory,
    double Bias,
    double VariancePower,
    double VarianceMemory,
    double VarianceBias,
    double MemoryFloorRatio = 0);

public sealed class SteadyStateModelState
{
    public int Samples { get; set; }
    public double MinPower { get; set; }
    public double MaxPower { get; set; }
    public double MinDuty { get; set; }
    public double MaxDuty { get; set; }
    public List<CandidateState> Candidates { get; set; } = new();

    public sealed class CandidateState
    {
        public double Gamma { get; set; }
        public double Mse { get; set; }
        public int Updates { get; set; }
        public double[] Theta { get; set; } = Array.Empty<double>();
        public double[] Covariance { get; set; } = Array.Empty<double>();
    }
}

/// <summary>
/// 穩態熱模型（線上學習）。物理基礎：溫升 = 熱量 × 熱阻，而熱阻隨風扇轉速下降：
/// <code>
///   T_ss − T_amb = (θP·P/100 + θM·M) · g(u) + θ0
///   g(u) = 1 / (1 + γ·u^0.8)      （u：風扇 0..1；0.8 次方近似強制對流）
/// </code>
/// P＝熱源功耗（W），M＝記憶體控制器負載（0..1，讓記憶體溫度模型能區分「AI／挖礦」與「遊戲」）。
/// 風扇有效度 γ 未知：同時維護 γ∈{1,2,4,8} 四個 RLS 模型，取預測誤差最小者（多模型自適應估測）。
/// 只用「準穩態」資料學習，避免熱慣性造成偏差。
/// </summary>
public sealed class SteadyStateModel
{
    public static readonly double[] Gammas = { 1.0, 2.0, 4.0, 8.0 };
    private const double ReferenceGamma = 3.0;

    /// <summary>偏差項每筆資料的過程雜訊（°C²）。</summary>
    private const double BiasDrift = 0.02;
    private const double Exponent = 0.8;
    private readonly Candidate[] _bank;

    public SteadyStateModel(ThermalPrior prior)
    {
        Prior = prior;
        _bank = Gammas.Select(gamma =>
        {
            // 讓不同 γ 的先驗在 u=0.5 時預測相同
            var scale = G(0.5, ReferenceGamma) / G(0.5, gamma);
            // 偏差項（約等於「實際進風溫度 − 設定的環境溫度」）會隨室溫、季節、機殼風量漂移，
            // 給它一點過程雜訊，偏移幾度時幾十筆資料內就能跟上
            var rls = new RecursiveLeastSquares(
                new[] { prior.ThetaPower * scale, prior.ThetaMemory * scale, prior.Bias },
                new[] { prior.VariancePower * scale * scale, prior.VarianceMemory * scale * scale, prior.VarianceBias },
                lambda: 0.995,
                maxTrace: 1e5,
                processNoise: new[] { 0, 0, BiasDrift });
            return new Candidate(gamma, rls);
        }).ToArray();
    }

    public ThermalPrior Prior { get; }

    public int Samples { get; private set; }

    public double MinPower { get; private set; } = double.NaN;

    public double MaxPower { get; private set; } = double.NaN;

    public double MinDuty { get; private set; } = double.NaN;

    public double MaxDuty { get; private set; } = double.NaN;

    public double Gamma => Best.Gamma;

    public double RmsError => Math.Sqrt(Best.Mse);

    public IReadOnlyList<double> Theta => Best.Rls.Theta;

    /// <summary>模型可信度 0..1：樣本數、預測誤差與資料涵蓋範圍的綜合指標。</summary>
    public double Confidence
    {
        get
        {
            if (Samples == 0)
            {
                return 0;
            }

            var nFactor = Math.Clamp((Samples - 2) / 10.0, 0, 1);
            var errFactor = Math.Clamp(1 - ((RmsError - 1.0) / 4.0), 0, 1);
            var hasRange = (MaxPower - MinPower) >= Math.Max(25, 0.25 * MaxPower) || (MaxDuty - MinDuty) >= 0.15;
            return nFactor * errFactor * (hasRange ? 1.0 : 0.6);
        }
    }

    private Candidate Best
    {
        get
        {
            var best = _bank[0];
            foreach (var c in _bank)
            {
                if (c.Mse < best.Mse)
                {
                    best = c;
                }
            }

            return best;
        }
    }

    public static double G(double duty01, double gamma) =>
        1.0 / (1.0 + (gamma * Math.Pow(Math.Clamp(duty01, 0, 1), Exponent)));

    public void Observe(double powerW, double memLoad01, double duty01, double rise)
    {
        Span<double> phi = stackalloc double[3];
        foreach (var c in _bank)
        {
            Features(phi, powerW, memLoad01, duty01, c.Gamma);

            // Huber 穩健估測：誤差超過 2.5 倍均方根的資料降低權重，誤差統計也截斷，
            // 單一筆異常樣本不會讓模型或信心度瞬間崩掉；若是真的換了狀況（換散熱膏、換機殼），
            // 連續幾筆大誤差仍會讓模型在幾次更新內跟上。
            var threshold = Math.Max(2.0, 2.5 * Math.Sqrt(c.Mse));
            var residual = rise - c.Rls.Predict(phi);
            var weight = Math.Abs(residual) <= threshold ? 1.0 : threshold / Math.Abs(residual);
            var error = Math.Clamp(c.Rls.Update(phi, rise, weight), -threshold, threshold);
            c.Mse = c.Updates == 0 ? error * error : (0.85 * c.Mse) + (0.15 * error * error);
            c.Updates++;
            Project(c.Rls.Theta, Prior.MemoryFloorRatio);
        }

        Samples++;
        MinPower = double.IsNaN(MinPower) ? powerW : Math.Min(MinPower, powerW);
        MaxPower = double.IsNaN(MaxPower) ? powerW : Math.Max(MaxPower, powerW);
        MinDuty = double.IsNaN(MinDuty) ? duty01 : Math.Min(MinDuty, duty01);
        MaxDuty = double.IsNaN(MaxDuty) ? duty01 : Math.Max(MaxDuty, duty01);
    }

    /// <summary>預測穩態溫升（相對環境溫度）。</summary>
    public double PredictRise(double powerW, double memLoad01, double duty01)
    {
        var c = Best;
        Span<double> phi = stackalloc double[3];
        Features(phi, powerW, memLoad01, duty01, c.Gamma);
        return c.Rls.Predict(phi);
    }

    /// <summary>
    /// 要讓穩態溫升不超過 allowedRise 所需的最低風扇比例（0..1）。
    /// 回傳值 &gt; 1 代表即使全速也達不到（需要降低功耗）。
    /// </summary>
    public double? RequiredDuty(double powerW, double memLoad01, double allowedRise)
    {
        var c = Best;
        var theta = c.Rls.Theta;
        var heat = (theta[0] * powerW / 100.0) + (theta[1] * memLoad01);
        if (heat <= 1e-6)
        {
            return 0;
        }

        var r = (allowedRise - theta[2]) / heat;
        if (r >= 1)
        {
            return 0;
        }

        var gMin = G(1, c.Gamma);
        if (r <= gMin)
        {
            return 1.25;
        }

        var x = ((1 / r) - 1) / c.Gamma;
        return Math.Pow(x, 1 / Exponent);
    }

    /// <summary>在指定風扇比例下，維持溫升不超過 allowedRise 的最大功耗（W）。</summary>
    public double? MaxPowerFor(double memLoad01, double duty01, double allowedRise)
    {
        var c = Best;
        var theta = c.Rls.Theta;
        if (theta[0] <= 0.01)
        {
            return null;
        }

        var g = G(duty01, c.Gamma);
        var allowedHeat = ((allowedRise - theta[2]) / g) - (theta[1] * memLoad01);
        return Math.Max(0, allowedHeat / theta[0] * 100.0);
    }

    public SteadyStateModelState Export() => new()
    {
        Samples = Samples,
        MinPower = double.IsNaN(MinPower) ? 0 : MinPower,
        MaxPower = double.IsNaN(MaxPower) ? 0 : MaxPower,
        MinDuty = double.IsNaN(MinDuty) ? 0 : MinDuty,
        MaxDuty = double.IsNaN(MaxDuty) ? 0 : MaxDuty,
        Candidates = _bank.Select(c => new SteadyStateModelState.CandidateState
        {
            Gamma = c.Gamma,
            Mse = c.Mse,
            Updates = c.Updates,
            Theta = (double[])c.Rls.Theta.Clone(),
            Covariance = c.Rls.ExportCovariance(),
        }).ToList(),
    };

    public static SteadyStateModel Import(SteadyStateModelState state, ThermalPrior prior)
    {
        var model = new SteadyStateModel(prior);
        if (state.Samples <= 0)
        {
            return model;
        }

        foreach (var cs in state.Candidates)
        {
            var c = model._bank.FirstOrDefault(b => Math.Abs(b.Gamma - cs.Gamma) < 1e-9);
            if (c is null)
            {
                continue;
            }

            c.Rls.Import(cs.Theta, cs.Covariance);
            c.Mse = cs.Mse;
            c.Updates = cs.Updates;
        }

        model.Samples = state.Samples;
        model.MinPower = state.MinPower;
        model.MaxPower = state.MaxPower;
        model.MinDuty = state.MinDuty;
        model.MaxDuty = state.MaxDuty;
        return model;
    }

    private static void Features(Span<double> phi, double powerW, double memLoad01, double duty01, double gamma)
    {
        var g = G(duty01, gamma);
        phi[0] = powerW / 100.0 * g;
        phi[1] = memLoad01 * g;
        phi[2] = 1.0;
    }

    /// <summary>參數投影：維持物理合理性（功耗一定加熱、偏差有限）。</summary>
    private static void Project(double[] theta, double memoryFloorRatio)
    {
        theta[0] = Math.Max(theta[0], 0.5);
        theta[1] = Math.Max(theta[1], memoryFloorRatio * theta[0]);
        theta[2] = Math.Clamp(theta[2], -15, 15);
    }

    private sealed class Candidate
    {
        public Candidate(double gamma, RecursiveLeastSquares rls)
        {
            Gamma = gamma;
            Rls = rls;
        }

        public double Gamma { get; }

        public RecursiveLeastSquares Rls { get; }

        public double Mse { get; set; } = 25;

        public int Updates { get; set; }
    }
}

/// <summary>
/// 準穩態偵測：視窗內溫度變異小、斜率小、功耗穩定、風扇穩定時，輸出一筆平均值供模型學習。
/// <para>
/// 散熱器與記憶體的熱時間常數可達數分鐘，溫度感測器又常有 1–2°C 的量化，
/// 「看起來平」不代表已經到穩態。所以另外要求：功耗／負載／風扇在最後一次明顯變化後
/// 已經穩定 <c>settleSeconds</c>，並用一階系統補償剩下的漂移（T_ss ≈ T + τ·斜率）。
/// </para>
/// </summary>
public sealed class QuasiSteadyDetector
{
    private readonly double _window;
    private readonly double _maxStd;
    private readonly double _maxSlope;
    private readonly double _settle;
    private readonly double _timeConstant;
    private readonly Queue<Sample> _samples = new();
    private double _time;
    private double _lastEmit = double.NegativeInfinity;
    private double _settledSince;
    private double _refPower = double.NaN;
    private double _refLoad;
    private double _refDuty;

    public QuasiSteadyDetector(double windowSeconds, double maxTemperatureStd, double maxSlope, double settleSeconds = 0, double timeConstant = 0)
    {
        _window = windowSeconds;
        _maxStd = maxTemperatureStd;
        _maxSlope = maxSlope;
        _settle = settleSeconds;
        _timeConstant = timeConstant;
    }

    public readonly record struct Sample(double Time, double Temperature, double Power, double Load, double Duty);

    public Sample? Add(double temperature, double power, double load, double duty01, double dt)
    {
        _time += dt;
        if (double.IsNaN(_refPower)
            || Math.Abs(power - _refPower) > Math.Max(15, 0.12 * _refPower)
            || Math.Abs(load - _refLoad) > 0.12
            || Math.Abs(duty01 - _refDuty) > 0.05)
        {
            // 工作點有明顯變化：重新計算穩定時間
            _refPower = power;
            _refLoad = load;
            _refDuty = duty01;
            _settledSince = _time;
        }

        _samples.Enqueue(new Sample(_time, temperature, power, load, duty01));
        while (_samples.Count > 0 && _samples.Peek().Time < _time - _window)
        {
            _samples.Dequeue();
        }

        if (_samples.Count < 5
            || _time - _samples.Peek().Time < _window * 0.85
            || _time - _lastEmit < _window / 2
            || _time - _settledSince < _settle)
        {
            return null;
        }

        double n = 0, mt = 0, mp = 0, ml = 0, mu = 0;
        double minU = double.MaxValue, maxU = double.MinValue;
        foreach (var s in _samples)
        {
            n++;
            mt += s.Temperature;
            mp += s.Power;
            ml += s.Load;
            mu += s.Duty;
            minU = Math.Min(minU, s.Duty);
            maxU = Math.Max(maxU, s.Duty);
        }

        mt /= n;
        mp /= n;
        ml /= n;
        mu /= n;

        double vt = 0, vp = 0, st = 0, stt = 0, stv = 0;
        var t0 = _samples.Peek().Time;
        foreach (var s in _samples)
        {
            vt += (s.Temperature - mt) * (s.Temperature - mt);
            vp += (s.Power - mp) * (s.Power - mp);
            var x = s.Time - t0;
            st += x;
            stt += x * x;
            stv += x * s.Temperature;
        }

        var stdT = Math.Sqrt(vt / n);
        var stdP = Math.Sqrt(vp / n);
        var den = (n * stt) - (st * st);
        var slope = Math.Abs(den) < 1e-9 ? 0 : ((n * stv) - (st * mt * n)) / den;

        if (stdT > _maxStd || Math.Abs(slope) > _maxSlope || stdP > Math.Max(4, 0.08 * mp) || maxU - minU > 0.04)
        {
            return null;
        }

        _lastEmit = _time;
        var drift = Math.Clamp(slope * _timeConstant, -3, 3);
        return new Sample(_time, mt + drift, mp, ml, mu);
    }
}
