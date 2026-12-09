using FanCenter.Core.Config;
using FanCenter.Core.Model;

namespace FanCenter.Core.Control;

public sealed class ConstraintInput
{
    public required ThermalConstraintConfig Config { get; init; }

    public required string Name { get; init; }

    /// <summary>目前溫度；null 代表感測器失效或過期。</summary>
    public double? Temperature { get; init; }

    /// <summary>熱源功耗（W），前饋用。</summary>
    public double? PowerW { get; init; }

    /// <summary>記憶體控制器負載（0..1）。</summary>
    public double? MemLoad01 { get; init; }
}

public sealed class SmartInput
{
    public double Dt { get; init; } = 1;

    /// <summary>上一輪實際下達的轉速（%）。</summary>
    public double AppliedDuty { get; init; }

    public double MinDuty { get; init; }

    public double MaxDuty { get; init; } = 100;

    public double Ambient { get; init; } = 26;

    public bool Learning { get; init; } = true;

    /// <summary>上一輪輸出被升速率限制（防止積分飽和）。</summary>
    public bool RateLimitedUp { get; init; }

    /// <summary>
    /// 跟隨轉速（雙風扇同步）：輸出不低於此值（仍受 <see cref="MaxDuty"/> 限制）。跟隨期間散熱比自己需要的多，
    /// 「低於目標」的誤差不累積到積分，同步解除時才不會因積分被拉低而轉速不足。
    /// </summary>
    public double FollowDuty { get; init; }

    public IReadOnlyList<ConstraintInput> Constraints { get; init; } = Array.Empty<ConstraintInput>();
}

public sealed record ConstraintStatus(
    string SensorId,
    string Name,
    SensorRole Role,
    double? Temperature,
    double Target,
    double Critical,
    double? Predicted,
    double? SteadyState,
    double? Feedforward,
    double Demand,
    double ModelConfidence,
    int ModelSamples,
    double Need,
    bool Governing,
    bool Stale);

/// <param name="Demand">輸出轉速（含跟隨）。</param>
/// <param name="OwnDemand">只依自己的溫度條件算出的轉速（不含跟隨）。</param>
public sealed record SmartOutput(
    double Demand,
    bool Emergency,
    bool AllStale,
    bool Saturated,
    string? GoverningSensorId,
    double Feedforward,
    double Feedback,
    IReadOnlyList<ConstraintStatus> Constraints,
    string Summary,
    double OwnDemand);

/// <summary>
/// 智慧風扇控制器：多個溫度限制條件（GPU 熱點、記憶體接面、核心、CPU…）同時控制一個風扇。
/// <para>每個限制條件：</para>
/// <list type="number">
/// <item>訊號調理：去尖峰＋平滑＋斜率</item>
/// <item>預測：融合「學習模型的一階響應」與「斜率外推」，信心度越高越相信模型</item>
/// <item>前饋：模型反推「讓穩態溫度等於目標所需的最低轉速」，功耗一跳升就先拉轉速，不等溫度上來</item>
/// <item>回授：PI 控制修正模型誤差，條件式積分防飽和</item>
/// </list>
/// <para>
/// 輸出取各條件需求的最大值（override 控制）；未被選中的條件以「外部重置」追蹤實際輸出，
/// 接手時不跳動（bumpless）。臨界溫度或預測臨界時強制全速。
/// </para>
/// </summary>
public sealed class SmartFanController
{
    /// <summary>尚未學習時，先驗模型在溫度預測中的權重下限。</summary>
    internal const double PriorPredictionWeight = 0.3;

    /// <summary>誤差在 −此值（°C）以上時完整積分。</summary>
    internal const double IntegralZoneFull = 3;

    /// <summary>誤差低於 −此值（°C）時不再累積負誤差。</summary>
    internal const double IntegralZoneEnd = 10;

    private readonly string _fanId;
    private readonly ModelStore? _models;
    private readonly Dictionary<string, Runtime> _runtimes = new(StringComparer.OrdinalIgnoreCase);

    public SmartFanController(string fanId, ModelStore? models)
    {
        _fanId = fanId;
        _models = models;
    }

    public SteadyStateModel? ModelFor(string sensorId) =>
        _runtimes.TryGetValue(sensorId, out var rt) ? rt.Model : null;

    public void ResetIntegrators()
    {
        foreach (var rt in _runtimes.Values)
        {
            rt.Initialized = false;
        }
    }

    public SmartOutput Compute(SmartInput input)
    {
        var dt = Math.Clamp(input.Dt, 0.05, 5.0);
        var duty01 = Math.Clamp(input.AppliedDuty / 100.0, 0, 1);
        var evals = new List<Evaluation>();
        var stale = new List<ConstraintStatus>();

        foreach (var ci in input.Constraints)
        {
            var cfg = ci.Config;
            if (!cfg.Enabled || string.IsNullOrEmpty(cfg.SensorId))
            {
                continue;
            }

            var rt = GetRuntime(cfg);
            if (ci.Temperature is not double raw)
            {
                rt.StaleTicks++;
                if (rt.StaleTicks > 3)
                {
                    rt.Initialized = false;
                    rt.Temp.Reset();
                }

                stale.Add(new ConstraintStatus(cfg.SensorId, ci.Name, cfg.Role, null, cfg.Target, cfg.Critical, null, null, null, 0, rt.Model.Confidence, rt.Model.Samples, double.NegativeInfinity, false, true));
                continue;
            }

            rt.StaleTicks = 0;
            var tuning = rt.Tuning;
            var temp = rt.Temp.Add(raw, dt);

            var hasPower = cfg.UseModel && ci.PowerW.HasValue;
            var power = ci.PowerW is double pw ? rt.Power.Add(Math.Max(0, pw), dt) : 0;
            var load = ci.MemLoad01 is double ml ? rt.Load.Add(Math.Clamp(ml, 0, 1), dt) : 0;

            // 前饋用的功耗採「峰值保持＋緩慢衰減」：負載一來立即反應，短暫掉功耗不會讓風扇忽快忽慢
            var decay = Math.Exp(-dt / tuning.PowerHoldSeconds);
            rt.PowerHold = Math.Max(power, rt.PowerHold * decay);
            rt.LoadHold = Math.Max(load, rt.LoadHold * decay);

            var slope = Math.Clamp(rt.Temp.Slope, -1.5, 4.0);
            var terms = EvaluateModel(rt, cfg, input.Ambient, hasPower, temp, slope, power, load, duty01);

            if (input.Learning && hasPower && rt.Detector.Add(temp, power, load, duty01, dt) is { } s)
            {
                rt.Model.Observe(s.Power, s.Load, s.Duty, s.Temperature - input.Ambient);
                _models?.MarkDirty();

                // 模型更新無跳動：前饋與預測因為「模型變了」而跳的量由積分（模型殘差）吸收，
                // 輸出維持連續；更準的模型在下一次負載變化時才發揮作用
                var updated = EvaluateModel(rt, cfg, input.Ambient, hasPower, temp, slope, power, load, duty01);
                if (rt.Initialized)
                {
                    rt.Integral -= (updated.Feedforward + (tuning.Kp * updated.Error)) - (terms.Feedforward + (tuning.Kp * terms.Error));
                }

                terms = updated;
            }

            var (confidence, steady, predicted, error, feedforward) = terms;

            // 積分項＝這個條件自己的「模型殘差」：溫度剛好等於目標時，前饋之外還需要多少轉速。
            // 範圍讓「前饋＋積分」落在 0..上限之間。
            var proportional = tuning.Kp * error;
            var integralMin = -feedforward;
            var integralMax = Math.Max(input.MinDuty, input.MaxDuty) - feedforward;
            if (!rt.Initialized)
            {
                // 接近目標時無跳動接手（輸出＝目前轉速）；離目標很遠時：有模型就相信前饋（殘差 0），
                // 沒有模型就以目前轉速作為穩態轉速的初估
                rt.Integral = Math.Abs(error) <= IntegralZoneFull
                    ? input.AppliedDuty - feedforward - proportional
                    : hasPower ? 0 : input.AppliedDuty;
                rt.Initialized = true;
            }

            rt.Integral = Math.Clamp(rt.Integral, integralMin, integralMax);
            var demand = feedforward + proportional + rt.Integral;
            var emergency = Math.Max(raw, temp) >= cfg.Critical || predicted >= cfg.Critical + 2;
            var need = (predicted - cfg.Target) / Math.Max(1, cfg.Critical - cfg.Target);
            evals.Add(new Evaluation(ci, rt, temp, slope, predicted, steady, feedforward, hasPower, proportional, error, demand, emergency, need, confidence));
        }

        if (evals.Count == 0)
        {
            return new SmartOutput(input.AppliedDuty, false, true, false, null, 0, 0, stale, "所有溫度感測器失效", input.AppliedDuty);
        }

        var selected = evals[0];
        foreach (var e in evals)
        {
            if (e.Demand > selected.Demand)
            {
                selected = e;
            }
        }

        var rawDemand = selected.Demand;
        var emergencyAny = evals.Any(e => e.Emergency);
        var ownCommand = emergencyAny ? 100 : Math.Clamp(rawDemand, input.MinDuty, input.MaxDuty);
        var command = Math.Max(ownCommand, Math.Min(input.FollowDuty, input.MaxDuty));
        var following = command > ownCommand + 0.5;

        // 只有主導輸出的條件積分；其他條件凍結（積分只代表自己模型的殘差，不被別的條件污染）。
        // 防飽和：輸出已頂到上下限、跟隨其他風扇、或升速被聲學限速時不積分。
        // 積分區間：溫度遠低於目標（升溫暫態）時不累積負誤差，以免抵銷模型前饋。
        // 趨勢閘：溫度已經自己朝目標移動（低於目標且仍在升溫、或高於目標且正在降溫）時不積分——
        // 那是熱慣性造成的暫態誤差，不是模型誤差；等溫度停下來還有落差才修正。
        var saturatedHigh = rawDemand >= input.MaxDuty && selected.Error > 0;
        var saturatedLow = (rawDemand <= input.MinDuty || following) && selected.Error < 0;
        var rateLimited = input.RateLimitedUp && selected.Error > 0;
        var settleSlope = selected.Runtime.Tuning.SteadyMaxSlope;
        var approaching = (selected.Error < 0 && selected.Slope > settleSlope)
                          || (selected.Error > 0 && selected.Slope < -settleSlope);
        if (!saturatedHigh && !saturatedLow && !rateLimited && !approaching && !emergencyAny)
        {
            var zone = selected.Error >= -IntegralZoneFull
                ? 1.0
                : Math.Clamp(1 - ((-selected.Error - IntegralZoneFull) / (IntegralZoneEnd - IntegralZoneFull)), 0, 1);
            selected.Runtime.Integral = Math.Clamp(
                selected.Runtime.Integral + (selected.Runtime.Tuning.Ki * selected.Error * dt * zone),
                -selected.Feedforward,
                Math.Max(input.MinDuty, input.MaxDuty) - selected.Feedforward);
        }

        var governing = evals[0];
        foreach (var e in evals)
        {
            if (e.Need > governing.Need)
            {
                governing = e;
            }
        }

        var saturated = rawDemand >= input.MaxDuty - 0.5 && evals.Any(e => e.Error > 0);
        var statuses = evals.Select(e => new ConstraintStatus(
                e.Input.Config.SensorId,
                e.Input.Name,
                e.Input.Config.Role,
                e.Temperature,
                e.Input.Config.Target,
                e.Input.Config.Critical,
                e.Predicted,
                e.SteadyState,
                e.HasModel ? e.Feedforward : null,
                Math.Clamp(e.Demand, 0, 125),
                e.Confidence,
                e.Runtime.Model.Samples,
                e.Need,
                ReferenceEquals(e, governing),
                false))
            .Concat(stale)
            .ToList();

        // 回授與摘要只描述自己的控制（跟隨的部分由引擎另外說明）
        var feedback = ownCommand - selected.Feedforward;
        var summary = BuildSummary(governing, selected, ownCommand, emergencyAny, saturated);
        return new SmartOutput(command, emergencyAny, false, saturated, governing.Input.Config.SensorId, selected.Feedforward, feedback, statuses, summary, ownCommand);
    }

    private readonly record struct ModelTerms(double Confidence, double? Steady, double Predicted, double Error, double Feedforward);

    /// <summary>以目前的模型狀態計算預測溫度、控制誤差與前饋。</summary>
    private static ModelTerms EvaluateModel(Runtime rt, ThermalConstraintConfig cfg, double ambient, bool hasPower, double temp, double slope, double power, double load, double duty01)
    {
        var tuning = rt.Tuning;

        // 有效模型＝學到的模型與物理先驗依信心度加權：資料還少或模型擬合不好（信心低）時退回先驗，
        // 不會被一個擬合失敗的模型帶著跑
        var confidence = hasPower ? rt.Model.Confidence : 0;
        var predictWeight = hasPower ? Math.Max(confidence, PriorPredictionWeight) : 0;
        double? steady = hasPower
            ? ambient + (confidence * rt.Model.PredictRise(power, load, duty01)) + ((1 - confidence) * rt.PriorModel.PredictRise(power, load, duty01))
            : null;

        // 預測：模型的一階響應（穩態＋時間常數）與斜率外推加權；模型越可信權重越高。
        // 斜率外推也用一階系統的形式（T + τ·斜率·(1−e^(−H/τ))）：短視窗≈線性外推，
        // 長視窗會收斂到「斜率隱含的穩態」，不會無限放大。
        var decay = Math.Exp(-tuning.Lookahead / tuning.TimeConstant);
        var predictedBySlope = temp + (slope * tuning.TimeConstant * (1 - decay));
        var predictedByModel = steady is double ss ? ss + ((temp - ss) * decay) : predictedBySlope;
        var predicted = Math.Max((predictWeight * predictedByModel) + ((1 - predictWeight) * predictedBySlope), temp - 3);
        var error = (temp - cfg.Target) + (tuning.PredictWeight * (predicted - temp));

        // 前饋：模型反推「讓穩態溫度略低於目標」所需的轉速。尚未學習時直接採用物理先驗：
        // 先驗高估只會讓升溫時稍早出力（溫度低於目標時比例項自然會降下來），
        // 低估則會讓溫度衝過目標、等積分慢慢補，所以寧可相信先驗。
        double feedforward = 0;
        if (hasPower)
        {
            var allowedRise = cfg.Target - 1.0 - ambient;
            feedforward = (confidence * RequiredPercent(rt.Model, rt, load, allowedRise))
                          + ((1 - confidence) * RequiredPercent(rt.PriorModel, rt, load, allowedRise));
        }

        return new ModelTerms(confidence, steady, predicted, error, feedforward);
    }

    /// <summary>
    /// 模型反推的所需轉速（%）。功耗用峰值保持（負載一來立即反應，短暫掉功耗不會忽快忽慢）；
    /// 記憶體負載見 <see cref="FeedforwardLoad"/>。
    /// </summary>
    private static double RequiredPercent(SteadyStateModel model, Runtime rt, double load, double allowedRise)
    {
        var loadForFeedforward = FeedforwardLoad(model, load, rt.LoadHold);
        return model.RequiredDuty(rt.PowerHold, loadForFeedforward, allowedRise) is double r
            ? Math.Clamp(r, 0, 1.25) * 100
            : 0;
    }

    /// <summary>
    /// 前饋用的記憶體負載。只有「記憶體負載本身就是主要熱源」的模型（顯示記憶體接面，先驗係數為正）
    /// 才用峰值保持；熱點、核心等模型的記憶體係數只是修正項，用目前值——
    /// LLM 推論的記憶體負載一陣一陣的，峰值保持會把每個短暫高峰當成持續負載，前饋因此暴衝。
    /// </summary>
    internal static double FeedforwardLoad(SteadyStateModel model, double current, double hold) =>
        model.Prior.ThetaMemory > 0 && model.Theta[1] >= 0 ? hold : current;

    private static string BuildSummary(Evaluation governing, Evaluation selected, double command, bool emergency, bool saturated)
    {
        var cfg = governing.Input.Config;
        if (emergency)
        {
            return $"⚠ 臨界保護：{governing.Input.Name} {governing.Temperature:0.0}°C（臨界 {cfg.Critical:0}°C）→ 全速";
        }

        var head = $"主導：{governing.Input.Name} {governing.Temperature:0.0}°C／目標 {cfg.Target:0}°C（預測 {governing.Predicted:0.0}°C）";
        var mix = selected.Feedforward > 0.5
            ? $"前饋 {selected.Feedforward:0}% {(command - selected.Feedforward >= 0 ? "+" : "−")} 回授 {Math.Abs(command - selected.Feedforward):0}%"
            : $"回授 {command:0}%";
        var tail = saturated ? "（已達轉速上限）" : string.Empty;
        return $"{head} · {mix} → {command:0}%{tail}";
    }

    private Runtime GetRuntime(ThermalConstraintConfig cfg)
    {
        if (_runtimes.TryGetValue(cfg.SensorId, out var rt) && rt.Role == cfg.Role)
        {
            return rt;
        }

        var model = _models?.GetOrCreate($"{_fanId}|{cfg.SensorId}", cfg.Role)
                    ?? new SteadyStateModel(SmartTuningTable.PriorFor(cfg.Role));
        rt = new Runtime(cfg.Role, model);
        _runtimes[cfg.SensorId] = rt;
        return rt;
    }

    private sealed record Evaluation(
        ConstraintInput Input,
        Runtime Runtime,
        double Temperature,
        double Slope,
        double Predicted,
        double? SteadyState,
        double Feedforward,
        bool HasModel,
        double Proportional,
        double Error,
        double Demand,
        bool Emergency,
        double Need,
        double Confidence);

    private sealed class Runtime
    {
        public Runtime(SensorRole role, SteadyStateModel model)
        {
            Role = role;
            Tuning = SmartTuningTable.For(role);
            Temp = new SignalConditioner(Tuning.FilterTau, Tuning.SlopeWindow);
            Power = new SignalConditioner(2.0, 10);
            Load = new SignalConditioner(2.0, 10);
            Detector = new QuasiSteadyDetector(Tuning.SteadyWindow, Tuning.SteadyMaxStd, Tuning.SteadyMaxSlope, 2 * Tuning.TimeConstant, Tuning.TimeConstant);
            Model = model;
            PriorModel = new SteadyStateModel(model.Prior);
        }

        /// <summary>只含物理先驗、永不更新的模型（學到的模型信心不足時的後備）。</summary>
        public SteadyStateModel PriorModel { get; }

        public SensorRole Role { get; }

        public SmartTuning Tuning { get; }

        public SignalConditioner Temp { get; }

        public SignalConditioner Power { get; }

        public SignalConditioner Load { get; }

        public QuasiSteadyDetector Detector { get; }

        public SteadyStateModel Model { get; }

        public double Integral { get; set; }

        public bool Initialized { get; set; }

        public double PowerHold { get; set; }

        public double LoadHold { get; set; }

        public int StaleTicks { get; set; }
    }
}
