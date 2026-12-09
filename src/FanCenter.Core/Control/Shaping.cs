using FanCenter.Core.Config;

namespace FanCenter.Core.Control;

/// <summary>
/// 輸出整形（聲學）：非對稱升降速率、降速延遲（避免負載短暫中斷就降速）、死區（避免微小抖動）。
/// 緊急狀態立即拉到目標值。
/// </summary>
public sealed class OutputShaper
{
    private double _belowSeconds;

    public double? Current { get; private set; }

    public bool LastRateLimitedUp { get; private set; }

    public void Sync(double value)
    {
        Current = value;
        _belowSeconds = 0;
    }

    public void Reset()
    {
        Current = null;
        _belowSeconds = 0;
        LastRateLimitedUp = false;
    }

    public double Step(double target, double dt, double rampUpPerSecond, double rampDownPerSecond, double spinDownDelaySeconds, bool emergency, double deadband = 0.8)
    {
        LastRateLimitedUp = false;
        if (Current is null || (emergency && target > Current.Value))
        {
            Current = target;
            _belowSeconds = 0;
            return target;
        }

        var current = Current.Value;
        if (target > current + deadband)
        {
            _belowSeconds = 0;
            var next = Math.Min(target, current + (rampUpPerSecond * dt));
            LastRateLimitedUp = next < target - 0.01;
            current = next;
        }
        else if (target < current - deadband)
        {
            _belowSeconds += dt;
            if (_belowSeconds >= spinDownDelaySeconds)
            {
                current = Math.Max(target, current - (rampDownPerSecond * dt));
            }
        }

        Current = current;
        return current;
    }
}

/// <summary>風扇曲線（分段線性）＋遲滯：升溫立即反應，降溫需降超過遲滯值才跟著降。</summary>
public sealed class CurveEvaluator
{
    private double? _effective;

    public double? EffectiveTemperature => _effective;

    public double Evaluate(IReadOnlyList<CurvePoint> points, double temperature, double hysteresis)
    {
        if (_effective is null || temperature > _effective.Value)
        {
            _effective = temperature;
        }
        else if (temperature < _effective.Value - hysteresis)
        {
            _effective = temperature + hysteresis;
        }

        return Interpolate(points, _effective.Value);
    }

    public void Reset() => _effective = null;

    public static double Interpolate(IReadOnlyList<CurvePoint> points, double temperature)
    {
        if (points.Count == 0)
        {
            return 100;
        }

        var sorted = points.OrderBy(p => p.Temperature).ToList();
        if (temperature <= sorted[0].Temperature)
        {
            return sorted[0].Percent;
        }

        for (var i = 1; i < sorted.Count; i++)
        {
            if (temperature <= sorted[i].Temperature)
            {
                var a = sorted[i - 1];
                var b = sorted[i];
                var span = b.Temperature - a.Temperature;
                return span <= 1e-9 ? b.Percent : a.Percent + ((b.Percent - a.Percent) * (temperature - a.Temperature) / span);
            }
        }

        return sorted[^1].Percent;
    }
}
