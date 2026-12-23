namespace FanCenter.Core.Control;

public sealed record GovernorConstraint(string Name, double? Temperature, double Target, double Critical);

public sealed class GovernorInput
{
    public double Dt { get; init; } = 1;

    public double CurrentLimit { get; init; }

    public double UpperLimit { get; init; }

    public double LowerLimit { get; init; }

    public double Band { get; init; } = 1.5;

    /// <summary>風扇已到上限且仍想更快（或沒有可控風扇）。</summary>
    public bool FansSaturated { get; init; }

    /// <summary>學習模型估計：在風扇上限下可維持目標溫度的最大功耗。</summary>
    public double? ModelPowerCap { get; init; }

    public IReadOnlyList<GovernorConstraint> Constraints { get; init; } = Array.Empty<GovernorConstraint>();
}

public sealed record GovernorOutput(double Limit, bool Throttling, string State, string? GoverningName, double Excess);

/// <summary>
/// 智慧功耗調節器（第二個致動器）：風扇是第一道防線；當風扇已到「噪音上限」而
/// 熱點／記憶體仍超過目標時，逐步降低 GPU 功耗上限；溫度有餘裕後再慢慢恢復。
/// 若學習模型有信心，直接跳到模型估計的功耗（加速收斂）。
/// </summary>
public sealed class PowerGovernor
{
    private readonly Dictionary<string, SignalConditioner> _filters = new();
    private double _overSeconds;
    private double _underSeconds;
    private double _sinceChange = 999;

    public GovernorOutput Step(GovernorInput input)
    {
        var dt = Math.Clamp(input.Dt, 0.05, 5);
        _sinceChange += dt;
        var upper = Math.Max(input.LowerLimit, input.UpperLimit);
        var limit = Math.Clamp(input.CurrentLimit, input.LowerLimit, upper);

        double excess = double.NegativeInfinity;
        string? governingName = null;
        var critical = false;
        var unknown = false;
        foreach (var c in input.Constraints)
        {
            if (c.Temperature is not double raw)
            {
                // 原本有資料、現在讀不到：限制功耗的可能正是它，其他溫度有餘裕不代表它也有
                unknown |= _filters.ContainsKey(c.Name);
                continue;
            }

            if (!_filters.TryGetValue(c.Name, out var filter))
            {
                filter = new SignalConditioner(3, 10);
                _filters[c.Name] = filter;
            }

            var t = filter.Add(raw, dt);
            critical |= raw >= c.Critical;
            var e = t - (c.Target + input.Band);
            if (e > excess)
            {
                excess = e;
                governingName = c.Name;
            }
        }

        if (double.IsNegativeInfinity(excess))
        {
            return new GovernorOutput(limit, limit < upper - 0.5, "沒有可用的溫度感測器", null, 0);
        }

        string state;
        if (critical && _sinceChange >= 2)
        {
            limit = Math.Max(input.LowerLimit, limit * 0.85);
            _sinceChange = 0;
            state = $"⚠ {governingName} 達臨界溫度，緊急降低功耗";
        }
        else if (excess > 0 && input.FansSaturated)
        {
            _overSeconds += dt;
            _underSeconds = 0;
            if (_overSeconds >= 4 && _sinceChange >= 3)
            {
                var next = limit - Math.Clamp(excess * 6, 5, 30);
                if (input.ModelPowerCap is double cap && cap < next)
                {
                    next = Math.Max(cap, limit - 40);
                }

                limit = Math.Max(input.LowerLimit, next);
                _sinceChange = 0;
            }

            state = $"{governingName} 超過目標 {excess:0.0}°C 且風扇已達上限 → 降低功耗";
        }
        else if (limit < upper - 0.5 && excess < -2.5 && !input.FansSaturated && !unknown)
        {
            _underSeconds += dt;
            _overSeconds = 0;
            if (_underSeconds >= 15 && _sinceChange >= 5)
            {
                limit = Math.Min(upper, limit + 5);
                _sinceChange = 0;
            }

            state = "溫度餘裕充足 → 逐步恢復功耗";
        }
        else
        {
            _overSeconds = Math.Max(0, _overSeconds - dt);
            _underSeconds = Math.Max(0, _underSeconds - dt);
            state = limit >= upper - 0.5 ? "全功耗運作" : unknown ? "維持降載（有溫度讀不到）" : "維持降載";
        }

        return new GovernorOutput(Math.Round(limit), limit < upper - 0.5, state, governingName, excess);
    }
}
