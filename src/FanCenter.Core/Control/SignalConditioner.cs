namespace FanCenter.Core.Control;

/// <summary>
/// 感測訊號調理：3 點中位數去除尖峰 → 指數平滑（EMA）→ 視窗最小平方法估計斜率（°C/秒）。
/// 熱點溫度跳動大、記憶體接面溫度解析度粗（常為 1–2°C 一階），斜率要用夠長的視窗才可靠。
/// <para>
/// 量化感知：自動學習感測器的解析度 q（相鄰讀值最小的非零差），視窗中間跳一階
/// 會產生約 1.5·q／視窗 的假斜率，這個量以內視為雜訊扣掉——否則每跳一階，
/// 長預測視窗就會把它放大成好幾度的「預測升溫」，風扇跟著忽快忽慢。
/// </para>
/// </summary>
public sealed class SignalConditioner
{
    private readonly double _tau;
    private readonly double _slopeWindow;
    private readonly Queue<(double Time, double Value)> _history = new();
    private readonly double[] _median = new double[3];
    private int _medianCount;
    private int _medianIndex;
    private double _time;
    private double? _lastRaw;

    public SignalConditioner(double tauSeconds, double slopeWindowSeconds)
    {
        _tau = Math.Max(0.01, tauSeconds);
        _slopeWindow = Math.Max(1, slopeWindowSeconds);
    }

    public double? Value { get; private set; }

    /// <summary>平滑後訊號的斜率（單位／秒），已扣除量化雜訊。</summary>
    public double Slope { get; private set; }

    /// <summary>學到的感測器解析度（相鄰讀值最小的非零差）；0＝尚未觀察到。</summary>
    public double Resolution { get; private set; }

    public double Add(double raw, double dt)
    {
        _time += Math.Max(0, dt);
        if (_lastRaw is double previous && Math.Abs(raw - previous) is var step && step >= 0.05)
        {
            Resolution = Resolution == 0 ? step : Math.Min(Resolution, step);
        }

        _lastRaw = raw;
        _median[_medianIndex] = raw;
        _medianIndex = (_medianIndex + 1) % 3;
        if (_medianCount < 3)
        {
            _medianCount++;
        }

        var m = _medianCount < 3 ? raw : Median3(_median[0], _median[1], _median[2]);
        Value = Value is null ? m : Value.Value + ((1 - Math.Exp(-dt / _tau)) * (m - Value.Value));

        _history.Enqueue((_time, Value.Value));
        while (_history.Count > 0 && _history.Peek().Time < _time - _slopeWindow)
        {
            _history.Dequeue();
        }

        var slope = ComputeSlope();
        var deadband = 1.5 * Resolution / _slopeWindow;
        Slope = Math.Sign(slope) * Math.Max(0, Math.Abs(slope) - deadband);
        return Value.Value;
    }

    public void Reset()
    {
        _history.Clear();
        _medianCount = 0;
        _medianIndex = 0;
        _lastRaw = null;
        Value = null;
        Slope = 0;
    }

    private double ComputeSlope()
    {
        if (_history.Count < 3)
        {
            return 0;
        }

        var first = _history.Peek().Time;
        if (_time - first < _slopeWindow * 0.3)
        {
            return 0;
        }

        double n = 0, st = 0, sv = 0, stt = 0, stv = 0;
        foreach (var (t, v) in _history)
        {
            var x = t - first;
            n++;
            st += x;
            sv += v;
            stt += x * x;
            stv += x * v;
        }

        var den = (n * stt) - (st * st);
        return Math.Abs(den) < 1e-9 ? 0 : ((n * stv) - (st * sv)) / den;
    }

    private static double Median3(double a, double b, double c) =>
        Math.Max(Math.Min(a, b), Math.Min(Math.Max(a, b), c));
}
