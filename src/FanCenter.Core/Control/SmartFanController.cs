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

/// <param name="SteadyState">模型預測的穩態溫度（已含 <paramref name="Correction"/>）。</param>
/// <param name="ModelConfidence">模型在溫度預測中的可信度：學習的信心度，再依 <paramref name="Correction"/> 打折。</param>
/// <param name="Correction">
/// 模型修正（°C）：實測溫度持續高於模型的穩態預測時，加在模型上的量（0＝模型與實測相符）。
/// </param>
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
    bool Stale,
    double Correction = 0);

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
/// <item>模型修正：實測溫度持續高於模型的穩態預測、而且還在上升時，把差值加到模型上並降低模型的可信度</item>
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

    /// <summary>「實測 − 模型穩態」的平滑時間常數（秒）：濾掉 LLM 推論一陣一陣的功耗造成的漣波。</summary>
    internal const double CorrectionFilterSeconds = 10;

    /// <summary>溫度在「目標 − 此值（°C）」以上才更新模型修正：離目標很遠時，模型準不準不影響控制。</summary>
    internal const double CorrectionBand = 15;

    /// <summary>持續升溫、而且高於模型穩態這麼多秒，才提高模型修正（濾掉瞬間的跳動）。</summary>
    internal const double CorrectionConfirmSeconds = 3;

    /// <summary>模型修正的上限（°C）。</summary>
    internal const double MaxCorrection = 25;

    /// <summary>溫度穩定、而且比「模型＋修正」低超過此值（°C）時，修正才慢慢減少。</summary>
    internal const double CorrectionDecayBand = 2;

    /// <summary>修正減少的速度（°C／秒）。</summary>
    internal const double CorrectionDecayRate = 0.02;

    /// <summary>修正達到此值（°C）時，溫度預測完全不採信模型（只看溫度趨勢）。</summary>
    internal const double CorrectionTrustSpan = 12;

    /// <summary>溫度在「目標 − 此值（°C）」以上、而且沒有在下降時，預測溫度不低於目前溫度。</summary>
    internal const double NoPullBand = 2;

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
                    rt.OffsetReady = false;
                    rt.RisingSeconds = 0;
                }

                var staleCorrection = cfg.UseModel ? rt.Correction : 0;
                stale.Add(new ConstraintStatus(cfg.SensorId, ci.Name, cfg.Role, null, cfg.Target, cfg.Critical, null, null, null, 0, rt.Model.Confidence * Trust(staleCorrection), rt.Model.Samples, double.NegativeInfinity, false, true, staleCorrection));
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
            if (hasPower)
            {
                UpdateCorrection(rt, cfg, input.Ambient, temp, slope, power, load, duty01, dt);
            }

            var terms = EvaluateModel(rt, cfg, input.Ambient, hasPower, temp, slope, power, load, duty01);

            if (input.Learning && hasPower && rt.Detector.Add(temp, power, load, duty01, dt) is { } s)
            {
                var before = CorrectionReference(rt, input.Ambient, power, load, duty01);
                rt.Model.Observe(s.Power, s.Load, s.Duty, s.Temperature - input.Ambient);
                _models?.MarkDirty();

                // 模型學到較高的穩態溫度：那部分偏差已由模型自己解釋，修正量扣掉同樣的量，修正後的穩態不跳動
                var shift = CorrectionReference(rt, input.Ambient, power, load, duty01) - before;
                rt.Offset -= shift;
                if (shift > 0)
                {
                    rt.Correction = Math.Max(0, rt.Correction - shift);
                }

                // 模型更新無跳動：前饋與預測因為「模型變了」而跳的量由積分（模型殘差）吸收，
                // 輸出維持連續；更準的模型在下一次負載變化時才發揮作用
                var updated = EvaluateModel(rt, cfg, input.Ambient, hasPower, temp, slope, power, load, duty01);
                if (rt.Initialized)
                {
                    rt.Integral -= (updated.Feedforward + (tuning.Kp * updated.Error)) - (terms.Feedforward + (tuning.Kp * terms.Error));
                }

                terms = updated;
            }

            var (confidence, correction, steady, predicted, error, feedforward) = terms;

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
            evals.Add(new Evaluation(ci, rt, temp, slope, predicted, steady, feedforward, hasPower, proportional, error, demand, emergency, need, confidence, correction));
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
        // 防飽和：輸出已頂到上下限（含跟隨其他風扇到上限）、跟隨其他風扇、或升速被聲學限速時不積分。
        // 積分區間：溫度遠低於目標（升溫暫態）時不累積負誤差，以免抵銷模型前饋。
        // 趨勢閘：溫度已經自己朝目標移動（低於目標且仍在升溫、或高於目標且正在降溫）時不積分——
        // 那是熱慣性造成的暫態誤差，不是模型誤差；等溫度停下來還有落差才修正。
        var followingAtMax = following && command >= input.MaxDuty - 0.5;
        var saturatedHigh = (rawDemand >= input.MaxDuty || followingAtMax) && selected.Error > 0;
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

        // 飽和＝這個風扇已經不能再為這些溫度加速：自己的需求到上限，或跟隨同組風扇到上限
        // （同一張顯示卡的兩個風扇一起到頂時，功耗調節才看得到「全部風扇都飽和」）
        var saturated = (rawDemand >= input.MaxDuty - 0.5 || followingAtMax) && evals.Any(e => e.Error > 0);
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
                false,
                e.Correction))
            .Concat(stale)
            .ToList();

        // 回授與摘要只描述自己的控制（跟隨的部分由引擎另外說明）
        var feedback = ownCommand - selected.Feedforward;
        var summary = BuildSummary(governing, selected, ownCommand, emergencyAny, saturated);
        return new SmartOutput(command, emergencyAny, false, saturated, governing.Input.Config.SensorId, selected.Feedforward, feedback, statuses, summary, ownCommand);
    }

    /// <param name="Confidence">回報用的模型可信度（學習信心度 × 修正折扣）。</param>
    private readonly record struct ModelTerms(double Confidence, double Correction, double? Steady, double Predicted, double Error, double Feedforward);

    /// <summary>修正量對應的模型可信度折扣：修正越大，越不採信模型的溫度預測。</summary>
    private static double Trust(double correction) => Math.Clamp(1 - (correction / CorrectionTrustSpan), 0, 1);

    /// <summary>
    /// 有效模型的穩態溫度（未含修正）＝學到的模型與物理先驗依信心度加權：資料還少或模型擬合不好（信心低）時
    /// 退回先驗，不會被一個擬合失敗的模型帶著跑。
    /// </summary>
    private static double BlendedSteady(Runtime rt, double ambient, double confidence, double power, double load, double duty01) =>
        ambient + (confidence * rt.Model.PredictRise(power, load, duty01)) + ((1 - confidence) * rt.PriorModel.PredictRise(power, load, duty01));

    /// <summary>模型修正的比較基準：目前的模型穩態（未含修正）＋風扇轉速改變後溫度還沒反映的部分。</summary>
    private static double CorrectionReference(Runtime rt, double ambient, double power, double load, double duty01) =>
        BlendedSteady(rt, ambient, rt.Model.Confidence, power, load, duty01) + rt.FanLag;

    /// <summary>
    /// 模型修正。學到的模型（或先驗）可能低估高功耗時的溫度：模型只用「準穩態」資料學習，
    /// 而 LLM 推論的功耗一陣一陣的，永遠算不上準穩態，所以學到的多半是閒置與穩定負載時的工作點，
    /// 推到高功耗時往往太樂觀（例如預測 76–80°C，實際衝到 92°C 以上還在升）。
    /// <para>
    /// 「實測 − 模型穩態」（平滑後）若在溫度持續上升時仍高於目前的修正量，就代表模型低估了：
    /// 修正量跟上這個差值（前饋與預測都改用「模型＋修正」，可信度也跟著打折）。
    /// 溫度穩定、而且明顯低於「模型＋修正」時，修正慢慢減少；溫度遠低於目標時維持不變，
    /// 下一次負載一來就直接用上。
    /// </para>
    /// </summary>
    private static void UpdateCorrection(Runtime rt, ThermalConstraintConfig cfg, double ambient, double temp, double slope, double power, double load, double duty01, double dt)
    {
        // 風扇轉速的影響要經過熱時間常數才反映到溫度：風扇一加速，模型馬上算出較低的穩態，
        // 實際溫度卻要一兩分鐘才降下來——直接比會把這段延遲誤判成「模型太樂觀」，
        // 修正量提高 → 前饋提高 → 風扇再加速，形成正回饋。所以記下「轉速改變造成、溫度還沒反映」的部分，
        // 依熱時間常數衰減，基準＝目前的模型穩態＋這段延遲。功耗的變化直接反映（升功耗時基準先跳上去，比較保守）。
        var confidence = rt.Model.Confidence;
        var steadyNow = BlendedSteady(rt, ambient, confidence, power, load, duty01);
        if (!rt.OffsetReady)
        {
            rt.FanLag = 0;
        }
        else
        {
            var steadyBefore = BlendedSteady(rt, ambient, confidence, power, load, rt.PreviousDuty);
            rt.FanLag = (rt.FanLag * Math.Exp(-dt / rt.Tuning.TimeConstant)) - (steadyNow - steadyBefore);
        }

        rt.PreviousDuty = duty01;
        var observed = temp - (steadyNow + rt.FanLag);
        if (!rt.OffsetReady)
        {
            rt.Offset = observed;
            rt.OffsetReady = true;
        }
        else
        {
            rt.Offset += (observed - rt.Offset) * (1 - Math.Exp(-dt / CorrectionFilterSeconds));
        }

        // 溫度已經在目標附近（離目標 15°C 以內）才看：離目標很遠時模型準不準不影響控制，
        // 負載結束、溫度往下掉的過程也不會被當成證據
        var settle = rt.Tuning.SteadyMaxSlope;
        var relevant = temp >= cfg.Target - CorrectionBand;
        if (relevant && slope > settle && rt.Offset > rt.Correction)
        {
            // 高於模型的穩態卻還在升溫：模型確實低估（模型正確時，溫度在穩態以上只會往下走）
            rt.RisingSeconds += dt;
            if (rt.RisingSeconds >= CorrectionConfirmSeconds)
            {
                rt.Correction = Math.Min(MaxCorrection, rt.Offset);
            }

            return;
        }

        rt.RisingSeconds = 0;
        if (relevant && Math.Abs(slope) <= settle && rt.Offset < rt.Correction - CorrectionDecayBand)
        {
            rt.Correction = Math.Max(Math.Max(0, rt.Offset + CorrectionDecayBand), rt.Correction - (CorrectionDecayRate * dt));
        }
    }

    /// <summary>以目前的模型狀態（含修正）計算預測溫度、控制誤差與前饋。</summary>
    private static ModelTerms EvaluateModel(Runtime rt, ThermalConstraintConfig cfg, double ambient, bool hasPower, double temp, double slope, double power, double load, double duty01)
    {
        var tuning = rt.Tuning;
        var confidence = hasPower ? rt.Model.Confidence : 0;
        var correction = hasPower ? rt.Correction : 0;

        // 模型被實測推翻得越多（修正越大），溫度預測越不採信它，改看溫度趨勢
        // （和尚未學習的模型一樣，最低保留先驗權重）
        var trust = Trust(correction);
        var predictWeight = hasPower ? Math.Max(confidence * trust, PriorPredictionWeight) : 0;
        double? steady = hasPower ? BlendedSteady(rt, ambient, confidence, power, load, duty01) + correction : null;

        // 預測：模型的一階響應（穩態＋時間常數）與斜率外推加權；模型越可信權重越高。
        // 斜率外推也用一階系統的形式（T + τ·斜率·(1−e^(−H/τ))）：短視窗≈線性外推，
        // 長視窗會收斂到「斜率隱含的穩態」，不會無限放大。
        var decay = Math.Exp(-tuning.Lookahead / tuning.TimeConstant);
        var predictedBySlope = temp + (slope * tuning.TimeConstant * (1 - decay));
        var predictedByModel = steady is double ss ? ss + ((temp - ss) * decay) : predictedBySlope;
        var predicted = Math.Max((predictWeight * predictedByModel) + ((1 - predictWeight) * predictedBySlope), temp - 3);

        // 已經接近或超過目標、溫度也沒有在下降：不讓模型「等一下就會降溫」的預測把需求往下拉——
        // 模型說會降、溫度卻沒降，就是模型錯了
        if (temp >= cfg.Target - NoPullBand && slope >= -tuning.SteadyMaxSlope)
        {
            predicted = Math.Max(predicted, temp);
        }

        var error = (temp - cfg.Target) + (tuning.PredictWeight * (predicted - temp));

        // 前饋：模型（含修正）反推「讓穩態溫度略低於目標」所需的轉速。尚未學習時直接採用物理先驗：
        // 先驗高估只會讓升溫時稍早出力（溫度低於目標時比例項自然會降下來），
        // 低估則會讓溫度衝過目標、等積分慢慢補，所以寧可相信先驗。
        double feedforward = 0;
        if (hasPower)
        {
            var allowedRise = cfg.Target - 1.0 - ambient - correction;
            feedforward = (confidence * RequiredPercent(rt.Model, rt, load, allowedRise))
                          + ((1 - confidence) * RequiredPercent(rt.PriorModel, rt, load, allowedRise));
        }

        return new ModelTerms(confidence * trust, correction, steady, predicted, error, feedforward);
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

        var correction = governing.Correction >= 0.5 ? $"，模型修正 +{governing.Correction:0.0}°C" : string.Empty;
        var head = $"主導：{governing.Input.Name} {governing.Temperature:0.0}°C／目標 {cfg.Target:0}°C（預測 {governing.Predicted:0.0}°C{correction}）";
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
        double Confidence,
        double Correction);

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

        /// <summary>模型修正（°C，≥ 0）：加在模型穩態預測上的量。</summary>
        public double Correction { get; set; }

        /// <summary>平滑後的「實測 − 模型穩態」（°C）。</summary>
        public double Offset { get; set; }

        public bool OffsetReady { get; set; }

        /// <summary>上一週期的風扇轉速（0..1）。</summary>
        public double PreviousDuty { get; set; }

        /// <summary>風扇轉速改變造成、溫度還沒反映的模型穩態變化（°C，依熱時間常數衰減）。</summary>
        public double FanLag { get; set; }

        /// <summary>「升溫中且高於模型＋修正」已持續的秒數。</summary>
        public double RisingSeconds { get; set; }
    }
}
