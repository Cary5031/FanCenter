using FanCenter.Core.Config;
using FanCenter.Core.Control;

namespace FanCenter.Tests;

public class SignalConditionerTests
{
    [Fact]
    public void ConstantInputHasZeroSlope()
    {
        var c = new SignalConditioner(2, 10);
        for (var i = 0; i < 30; i++)
        {
            c.Add(60, 1);
        }

        Assert.Equal(60, c.Value!.Value, 3);
        Assert.Equal(0, c.Slope, 6);
    }

    [Fact]
    public void LinearRampSlopeIsRecovered()
    {
        var c = new SignalConditioner(1, 10);
        for (var i = 0; i < 400; i++)
        {
            c.Add(40 + (0.05 * i), 0.1); // 0.5°C/秒，細解析度
        }

        Assert.InRange(c.Slope, 0.45, 0.55);
    }

    [Fact]
    public void SingleSpikeIsRejectedByMedian()
    {
        var c = new SignalConditioner(0.01, 10);
        c.Add(70, 1);
        c.Add(70, 1);
        c.Add(70, 1);
        var value = c.Add(110, 1); // 單點尖峰
        Assert.Equal(70, value, 3);
    }

    [Fact]
    public void QuantizationStepsDoNotLookLikeHeating()
    {
        // 記憶體接面溫度常見 2°C 一階：慢慢升 2°C 不該被看成明顯的升溫斜率
        var c = new SignalConditioner(4, 40);
        for (var t = 0; t < 120; t++)
        {
            c.Add(80, 1);
        }

        var maxSlope = 0.0;
        for (var t = 0; t < 60; t++)
        {
            c.Add(82, 1);
            maxSlope = Math.Max(maxSlope, c.Slope);
        }

        Assert.Equal(2, c.Resolution, 6);
        Assert.True(maxSlope < 0.02, $"單一量化階造成的斜率 {maxSlope:0.000} °C/s 太大");
    }

    [Fact]
    public void RealHeatingIsStillDetectedOnQuantizedSensor()
    {
        var c = new SignalConditioner(4, 40);
        for (var t = 0; t < 60; t++)
        {
            c.Add(80, 1);
        }

        // 0.25°C/秒的實際升溫，以 2°C 解析度回報
        for (var t = 0; t < 60; t++)
        {
            c.Add(80 + (Math.Floor(0.25 * t / 2) * 2), 1);
        }

        Assert.InRange(c.Slope, 0.12, 0.3);
    }
}

public class OutputShaperTests
{
    [Fact]
    public void RampUpIsRateLimited()
    {
        var s = new OutputShaper();
        s.Sync(30);
        var v = s.Step(80, 1, 8, 1.5, 20, emergency: false);
        Assert.Equal(38, v, 6);
        Assert.True(s.LastRateLimitedUp);
    }

    [Fact]
    public void SpinDownWaitsForDelayThenRamps()
    {
        var s = new OutputShaper();
        s.Sync(80);
        for (var i = 0; i < 19; i++)
        {
            Assert.Equal(80, s.Step(30, 1, 8, 1.5, 20, emergency: false), 6);
        }

        var after = s.Step(30, 1, 8, 1.5, 20, emergency: false);
        Assert.Equal(78.5, after, 6);
    }

    [Fact]
    public void EmergencyJumpsImmediately()
    {
        var s = new OutputShaper();
        s.Sync(30);
        Assert.Equal(100, s.Step(100, 1, 8, 1.5, 20, emergency: true), 6);
    }

    [Fact]
    public void TinyChangesAreIgnored()
    {
        var s = new OutputShaper();
        s.Sync(50);
        Assert.Equal(50, s.Step(50.5, 1, 8, 1.5, 0, emergency: false), 6);
        Assert.Equal(50, s.Step(49.5, 1, 8, 1.5, 0, emergency: false), 6);
    }
}

public class CurveEvaluatorTests
{
    private static readonly CurvePoint[] Points =
    {
        new(40, 30),
        new(60, 50),
        new(80, 100),
    };

    [Theory]
    [InlineData(20, 30)]
    [InlineData(40, 30)]
    [InlineData(50, 40)]
    [InlineData(70, 75)]
    [InlineData(95, 100)]
    public void InterpolatesAndClamps(double temperature, double expected) =>
        Assert.Equal(expected, CurveEvaluator.Interpolate(Points, temperature), 6);

    [Fact]
    public void HysteresisDelaysSpinDown()
    {
        var c = new CurveEvaluator();
        Assert.Equal(75, c.Evaluate(Points, 70, 3), 6);
        // 降 2°C（小於遲滯 3°C）：維持
        Assert.Equal(75, c.Evaluate(Points, 68, 3), 6);
        // 降超過遲滯：跟著降，但保留遲滯量
        Assert.Equal(CurveEvaluator.Interpolate(Points, 63), c.Evaluate(Points, 60, 3), 6);
        // 升溫立即反應
        Assert.Equal(87.5, c.Evaluate(Points, 75, 3), 6);
    }
}
