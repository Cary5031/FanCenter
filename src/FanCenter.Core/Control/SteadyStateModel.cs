namespace FanCenter.Core.Control;

/// <summary>
/// 熱模型參數的先驗（RLS 初始值與不確定度）。
/// <paramref name="MemoryFloorRatio"/>：記憶體負載係數的下限＝此比例 × 功耗係數（0＝不可為負）。
/// <paramref name="MemoryCeilingRatio"/>：記憶體負載係數的上限＝此比例 × 功耗係數（無限大＝不限制）。
/// </summary>
public sealed record ThermalPrior(
    double ThetaPower,
    double ThetaMemory,
    double Bias,
    double VariancePower,
    double VarianceMemory,
    double VarianceBias,
    double MemoryFloorRatio = 0,
    double MemoryCeilingRatio = double.PositiveInfinity);

public sealed class SteadyStateModelState
{
    public int Samples { get; set; }
    public double MinPower { get; set; }
    public double MaxPower { get; set; }
    public double MinDuty { get; set; }
    public double MaxDuty { get; set; }

    /// <summary>物理先驗在同一批資料上的均方誤差；舊版的檔案沒有這一項。</summary>
    public double? PriorMse { get; set; }

    public List<CandidateState> Candidates { get; set; } = new();

    public sealed class CandidateState
    {
        public double Gamma { get; set; }
        public double Mse { get; set; }

        /// <summary>評比用的誤差（見 <see cref="SteadyStateModel.SelectionSpread"/>）；舊版的檔案沒有這一項。</summary>
        public double? Score { get; set; }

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

    /// <summary>功耗係數的下限：功耗一定加熱。</summary>
    internal const double MinThetaPower = 0.5;

    /// <summary>偏差項的範圍（°C）：約等於「實際進風溫度 − 設定的環境溫度」。</summary>
    internal const double MaxBias = 15;

    /// <summary>
    /// 功耗係數超過「先驗 × 此倍數」就視為發散：參數已經沿著資料無法區分的方向跑掉，
    /// 預測在學過的工作點之外毫無意義。該候選模型重設回先驗重新學習。
    /// </summary>
    internal const double DivergenceFactor = 20;

    /// <summary>
    /// 各候選模型的預測相差不到此值（°C）時，這筆資料分不出誰比較準，不列入評比。
    /// 閒置時四個候選都一樣準（誤差只剩感測器雜訊），讓雜訊決定用哪一個的話，
    /// 高負載的預測會在閒置中無故跳動（實機：同一個條件 82°C ↔ 100°C）。
    /// </summary>
    internal const double SelectionSpread = 0.3;

    /// <summary><see cref="RequiredDuty"/> 的上限：1＝全速，超過 1 代表全速也不夠，超出的部分表示差多少。</summary>
    internal const double MaxRequiredDuty = 1.25;

    private readonly Candidate[] _bank;

    public SteadyStateModel(ThermalPrior prior)
    {
        Prior = prior;
        _bank = Gammas.Select(gamma => new Candidate(gamma, CreateRls(gamma), MaxThetaPowerFor(gamma))).ToArray();
    }

    /// <summary>讓不同 γ 的先驗在 u=0.5 時預測相同。</summary>
    private static double PriorScale(double gamma) => G(0.5, ReferenceGamma) / G(0.5, gamma);

    private double MaxThetaPowerFor(double gamma) =>
        Math.Max(50, Prior.ThetaPower * PriorScale(gamma) * DivergenceFactor);

    private (double[] Theta, double[] Variance) PriorParameters(double gamma)
    {
        var scale = PriorScale(gamma);
        return (new[] { Prior.ThetaPower * scale, Prior.ThetaMemory * scale, Prior.Bias },
            new[] { Prior.VariancePower * scale * scale, Prior.VarianceMemory * scale * scale, Prior.VarianceBias });
    }

    private RecursiveLeastSquares CreateRls(double gamma)
    {
        var (theta, variance) = PriorParameters(gamma);

        // 偏差項（約等於「實際進風溫度 − 設定的環境溫度」）會隨室溫、季節、機殼風量漂移，
        // 給它一點過程雜訊，偏移幾度時幾十筆資料內就能跟上
        return new RecursiveLeastSquares(theta, variance, lambda: 0.995, maxTrace: 1e5, processNoise: new[] { 0, 0, BiasDrift });
    }

    /// <summary>發散而重設回先驗的次數（累計，含讀入模型檔時丟棄的候選模型）。</summary>
    public int Resets { get; private set; }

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
    public double Confidence => DataFactor * ErrorFactor;

    /// <summary>
    /// 穩態預測與前饋採用學習結果的比重 0..1（其餘用物理先驗）。可信度低只代表學到的模型誤差大，不代表先驗比較準：
    /// 先驗在同一批資料上錯得更多時，退回先驗只會更糟，所以比重依兩者的均方誤差分配，不低於可信度。
    /// </summary>
    public double LearnedShare =>
        DataFactor * (PriorMse is double prior && prior > 0 ? Math.Max(ErrorFactor, prior / (prior + Best.Mse)) : ErrorFactor);

    /// <summary>物理先驗在同一批資料上的均方誤差（最近幾筆）；null＝還沒有資料可比較。</summary>
    public double? PriorMse { get; private set; }

    /// <summary>資料是否足夠：樣本數與涵蓋範圍。</summary>
    private double DataFactor
    {
        get
        {
            if (Samples == 0)
            {
                return 0;
            }

            var hasRange = (MaxPower - MinPower) >= Math.Max(25, 0.25 * MaxPower) || (MaxDuty - MinDuty) >= 0.15;
            return Math.Clamp((Samples - 2) / 10.0, 0, 1) * (hasRange ? 1.0 : 0.6);
        }
    }

    private double ErrorFactor => Math.Clamp(1 - ((RmsError - 1.0) / 4.0), 0, 1);

    private Candidate Best
    {
        get
        {
            var best = _bank[0];
            foreach (var c in _bank)
            {
                if (c.Score < best.Score)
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
        double lowest = double.PositiveInfinity, highest = double.NegativeInfinity;
        foreach (var c in _bank)
        {
            Features(phi, powerW, memLoad01, duty01, c.Gamma);
            var predicted = c.Rls.Predict(phi);
            lowest = Math.Min(lowest, predicted);
            highest = Math.Max(highest, predicted);
        }

        // 先驗也在同一筆資料上評分（和控制器的後備模型相同：γ 取第一個候選），用來決定退回先驗是否有幫助
        Features(phi, powerW, memLoad01, duty01, Gammas[0]);
        var (priorTheta, _) = PriorParameters(Gammas[0]);
        var priorError = rise - ((priorTheta[0] * phi[0]) + (priorTheta[1] * phi[1]) + (priorTheta[2] * phi[2]));
        PriorMse = PriorMse is double mse ? (0.85 * mse) + (0.15 * priorError * priorError) : priorError * priorError;

        var comparable = Samples == 0 || highest - lowest >= SelectionSpread;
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
            if (comparable)
            {
                c.Score = c.Updates == 0 ? error * error : (0.85 * c.Score) + (0.15 * error * error);
            }

            c.Updates++;
            Constrain(c.Rls, Prior);
            if (!IsPlausible(c.Rls.Theta, Prior, c.MaxThetaPower))
            {
                Reset(c);
            }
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
    /// 回傳值 &gt; 1 代表即使全速也達不到（需要降低功耗）；沿用同一條公式往上延伸，跨過全速時不會跳一階——
    /// 跳階會讓功耗或修正量的微小變動，變成風扇二十幾 % 的起落。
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

        if (r <= 0)
        {
            return MaxRequiredDuty;
        }

        var x = ((1 / r) - 1) / c.Gamma;
        return Math.Min(MaxRequiredDuty, Math.Pow(x, 1 / Exponent));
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
        PriorMse = PriorMse,
        Candidates = _bank.Select(c => new SteadyStateModelState.CandidateState
        {
            Gamma = c.Gamma,
            Mse = c.Mse,
            Score = c.Score,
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

        var kept = 0;
        foreach (var cs in state.Candidates)
        {
            var c = model._bank.FirstOrDefault(b => Math.Abs(b.Gamma - cs.Gamma) < 1e-9);
            if (c is null)
            {
                continue;
            }

            // 舊版（沒有上限、只夾單一座標）可能存下已經發散或違反物理限制的參數：丟棄，從先驗重新學
            if (cs.Theta.Length != 3 || !IsPlausible(cs.Theta, prior, c.MaxThetaPower)
                || !IsWithinBounds(cs.Theta, prior) || !cs.Covariance.All(double.IsFinite) || !double.IsFinite(cs.Mse))
            {
                model.Resets++;
                continue;
            }

            c.Rls.Import(cs.Theta, cs.Covariance);

            // 舊版在閒置時會把高負載的資訊忘光（共變異數比先驗還大）：那些係數已經沒有依據，退回先驗
            var (theta, variance) = model.PriorParameters(c.Gamma);
            if (c.Rls.AnchorTo(theta, variance))
            {
                Constrain(c.Rls, prior);
            }

            c.Mse = cs.Mse;
            c.Score = cs.Score is double score && double.IsFinite(score) ? score : cs.Mse;
            c.Updates = cs.Updates;
            kept++;
        }

        if (kept == 0)
        {
            return model;
        }

        model.Samples = state.Samples;
        model.MinPower = state.MinPower;
        model.MaxPower = state.MaxPower;
        model.MinDuty = state.MinDuty;
        model.MaxDuty = state.MaxDuty;
        model.PriorMse = state.PriorMse is double priorMse && double.IsFinite(priorMse) ? priorMse : null;
        if (state.Candidates.All(cs => cs.Score is null))
        {
            model.PreferConservativeCandidate();
        }

        return model;
    }

    /// <summary>
    /// 舊版的檔案沒有評比用的誤差：閒置一段時間後，各候選最近的誤差都只剩感測器雜訊，最小的那個不代表比較準。
    /// 誤差差不多的候選裡先用高負載時預測最熱的（風扇多轉一點，好過衝過目標），之後再由分得出高下的資料決定。
    /// </summary>
    private void PreferConservativeCandidate()
    {
        double Hot(Candidate c)
        {
            Span<double> phi = stackalloc double[3];
            Features(phi, MaxPower, 0.5, 0.6, c.Gamma);
            return c.Rls.Predict(phi);
        }

        var best = _bank.Min(c => c.Mse);
        var limit = (1.25 * best) + 0.25;
        var chosen = _bank.Where(c => c.Mse <= limit).MaxBy(Hot)!;
        foreach (var c in _bank)
        {
            c.Score = ReferenceEquals(c, chosen) ? best : c.Mse + 1e-6;
        }
    }

    private static void Features(Span<double> phi, double powerW, double memLoad01, double duty01, double gamma)
    {
        var g = G(duty01, gamma);
        phi[0] = powerW / 100.0 * g;
        phi[1] = memLoad01 * g;
        phi[2] = 1.0;
    }

    /// <summary>
    /// 參數投影：維持物理合理性——功耗一定加熱、記憶體負載係數在先驗允許的比例內、偏差有限。
    /// 以共變異數為度量投影（見 <see cref="RecursiveLeastSquares.Constrain"/>），不破壞已學到的擬合。
    /// </summary>
    private static void Constrain(RecursiveLeastSquares rls, ThermalPrior prior)
    {
        Span<double> floor = stackalloc double[] { prior.MemoryFloorRatio, -1, 0 };       // θM ≥ 下限比例·θP
        Span<double> ceiling = stackalloc double[] { -prior.MemoryCeilingRatio, 1, 0 };   // θM ≤ 上限比例·θP
        Span<double> power = stackalloc double[] { -1, 0, 0 };                           // θP ≥ 下限

        // 投影一個限制可能讓另一個稍微超出：做兩輪，最後再以單一座標夾住，確保結果一定在範圍內
        for (var pass = 0; pass < 2; pass++)
        {
            rls.Constrain(floor, 0);
            if (double.IsFinite(prior.MemoryCeilingRatio))
            {
                rls.Constrain(ceiling, 0);
            }

            rls.Constrain(power, -MinThetaPower);
        }

        rls.Theta[2] = Math.Clamp(rls.Theta[2], -MaxBias, MaxBias);
        rls.Theta[0] = Math.Max(rls.Theta[0], MinThetaPower);
        rls.Theta[1] = Math.Max(rls.Theta[1], prior.MemoryFloorRatio * rls.Theta[0]);
        if (double.IsFinite(prior.MemoryCeilingRatio))
        {
            rls.Theta[1] = Math.Min(rls.Theta[1], prior.MemoryCeilingRatio * rls.Theta[0]);
        }
    }

    /// <summary>參數是有限值、功耗係數沒有發散。</summary>
    internal static bool IsPlausible(IReadOnlyList<double> theta, ThermalPrior prior, double maxThetaPower) =>
        theta.All(double.IsFinite) && theta[0] <= maxThetaPower;

    /// <summary>參數在物理限制之內（讀入模型檔時檢查；容許捨入誤差）。</summary>
    private static bool IsWithinBounds(IReadOnlyList<double> theta, ThermalPrior prior)
    {
        const double tolerance = 1e-6;
        var slack = tolerance * Math.Max(1, Math.Abs(theta[0]));
        return theta[0] >= MinThetaPower - tolerance
               && theta[1] >= (prior.MemoryFloorRatio * theta[0]) - slack
               && (!double.IsFinite(prior.MemoryCeilingRatio) || theta[1] <= (prior.MemoryCeilingRatio * theta[0]) + slack)
               && Math.Abs(theta[2]) <= MaxBias + tolerance;
    }

    private void Reset(Candidate c)
    {
        c.Rls = CreateRls(c.Gamma);
        c.Mse = 25;
        c.Score = 25;
        c.Updates = 0;
        Resets++;
    }

    private sealed class Candidate
    {
        public Candidate(double gamma, RecursiveLeastSquares rls, double maxThetaPower)
        {
            Gamma = gamma;
            Rls = rls;
            MaxThetaPower = maxThetaPower;
        }

        public double Gamma { get; }

        public double MaxThetaPower { get; }

        public RecursiveLeastSquares Rls { get; set; }

        /// <summary>最近幾筆資料的均方誤差（信心度用）。</summary>
        public double Mse { get; set; } = 25;

        /// <summary>只計入分得出高下的資料的均方誤差（挑選候選模型用）。</summary>
        public double Score { get; set; } = 25;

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

    /// <summary>丟掉視窗內的樣本並重新計算穩定時間（控制中斷過，前後的資料不連續）。</summary>
    public void Reset()
    {
        _samples.Clear();
        _refPower = double.NaN;
    }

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
