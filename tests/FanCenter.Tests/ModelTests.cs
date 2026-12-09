using FanCenter.Core.Control;

namespace FanCenter.Tests;

public class SteadyStateModelTests
{
    // 「真實」熱特性：溫升 = (45·P/100 + 20·M)·g(u; γ=2) + 3
    private const double TrueThetaPower = 45;
    private const double TrueThetaMemory = 20;
    private const double TrueBias = 3;
    private const double TrueGamma = 2;

    private static readonly ThermalPrior Prior = new(40, 0, 0, 400, 900, 36);

    private static double TrueRise(double power, double load, double duty) =>
        (((TrueThetaPower * power / 100) + (TrueThetaMemory * load)) * SteadyStateModel.G(duty, TrueGamma)) + TrueBias;

    private static SteadyStateModel Trained(int samples = 60)
    {
        var model = new SteadyStateModel(Prior);
        var rng = new Random(7);
        double[] powers = { 60, 150, 250, 350 };
        double[] loads = { 0.1, 0.5, 0.9 };
        double[] duties = { 0.3, 0.5, 0.7, 1.0 };
        for (var i = 0; i < samples; i++)
        {
            var p = powers[rng.Next(powers.Length)];
            var m = loads[rng.Next(loads.Length)];
            var u = duties[rng.Next(duties.Length)];
            model.Observe(p, m, u, TrueRise(p, m, u) + ((rng.NextDouble() - 0.5) * 0.6));
        }

        return model;
    }

    [Fact]
    public void LearnsTheThermalCharacteristic()
    {
        var model = Trained();
        Assert.Equal(TrueGamma, model.Gamma);
        Assert.True(model.Confidence > 0.9, $"信心度 {model.Confidence:0.00}");
        foreach (var (p, m, u) in new[] { (320.0, 0.4, 0.55), (200.0, 0.8, 0.9), (100.0, 0.2, 0.35) })
        {
            Assert.InRange(model.PredictRise(p, m, u) - TrueRise(p, m, u), -1.0, 1.0);
        }
    }

    [Fact]
    public void RequiredDutyInvertsThePrediction()
    {
        var model = Trained();
        var rise = model.PredictRise(300, 0.5, 0.55);
        var duty = model.RequiredDuty(300, 0.5, rise);
        Assert.NotNull(duty);
        Assert.InRange(duty!.Value, 0.54, 0.56);

        // 允許的溫升比零風扇還寬鬆 → 不需要風扇；比全速還嚴格 → 回報 > 1（需要降功耗）
        Assert.Equal(0, model.RequiredDuty(300, 0.5, 200));
        Assert.True(model.RequiredDuty(300, 0.5, 5) > 1);
    }

    [Fact]
    public void MaxPowerForInvertsThePrediction()
    {
        var model = Trained();
        var rise = model.PredictRise(280, 0.6, 0.7);
        var watts = model.MaxPowerFor(0.6, 0.7, rise);
        Assert.NotNull(watts);
        Assert.InRange(watts!.Value, 275, 285);
    }

    [Fact]
    public void SingleOutlierDoesNotWreckTheModel()
    {
        var model = Trained();
        var before = model.PredictRise(320, 0.4, 0.55);
        model.Observe(320, 0.4, 0.55, TrueRise(320, 0.4, 0.55) + 15);
        Assert.True(model.Confidence > 0.5, $"一筆異常資料後信心度 {model.Confidence:0.00}");
        Assert.InRange(model.PredictRise(320, 0.4, 0.55) - before, -2.0, 2.0);
    }

    [Fact]
    public void AdaptsWhenTheSystemReallyChanges()
    {
        // 例如重新塗散熱膏後整體降溫 6°C：連續的新資料要能把模型拉過去
        var model = Trained();
        var rng = new Random(3);
        for (var i = 0; i < 40; i++)
        {
            var p = 150 + (rng.NextDouble() * 200);
            var u = 0.3 + (rng.NextDouble() * 0.7);
            model.Observe(p, 0.5, u, TrueRise(p, 0.5, u) - 6);
        }

        Assert.InRange(model.PredictRise(300, 0.5, 0.6) - (TrueRise(300, 0.5, 0.6) - 6), -1.5, 1.5);
    }

    [Fact]
    public void ExportImportRoundTrips()
    {
        var model = Trained();
        var copy = SteadyStateModel.Import(model.Export(), Prior);
        Assert.Equal(model.Samples, copy.Samples);
        Assert.Equal(model.Gamma, copy.Gamma);
        Assert.Equal(model.PredictRise(250, 0.5, 0.6), copy.PredictRise(250, 0.5, 0.6), 6);
        Assert.Equal(model.Confidence, copy.Confidence, 6);
    }
}

public class QuasiSteadyDetectorTests
{
    [Fact]
    public void EmitsOnlyAfterTheSystemHasSettled()
    {
        var d = new QuasiSteadyDetector(25, 0.8, 0.03, settleSeconds: 120, timeConstant: 60);
        double? firstEmit = null;
        for (var t = 1; t <= 300; t++)
        {
            if (d.Add(70, 300, 0.5, 0.5, 1) is not null)
            {
                firstEmit ??= t;
            }
        }

        Assert.NotNull(firstEmit);
        Assert.InRange(firstEmit!.Value, 120, 140);
    }

    [Fact]
    public void PowerStepRestartsTheSettleTimer()
    {
        var d = new QuasiSteadyDetector(25, 0.8, 0.03, settleSeconds: 120, timeConstant: 60);
        for (var t = 1; t <= 200; t++)
        {
            d.Add(70, 300, 0.5, 0.5, 1);
        }

        for (var t = 1; t <= 110; t++)
        {
            Assert.Null(d.Add(70, 200, 0.5, 0.5, 1));
        }
    }

    [Fact]
    public void FanStepRestartsTheSettleTimer()
    {
        var d = new QuasiSteadyDetector(25, 0.8, 0.03, settleSeconds: 120, timeConstant: 60);
        for (var t = 1; t <= 200; t++)
        {
            d.Add(70, 300, 0.5, 0.5, 1);
        }

        for (var t = 1; t <= 110; t++)
        {
            Assert.Null(d.Add(70, 300, 0.5, 0.6, 1));
        }
    }

    [Fact]
    public void CompensatesRemainingFirstOrderDrift()
    {
        // 一階系統往 80°C 收斂（τ=60 秒）：視窗平均還差一點，補償後應接近真正的穩態
        const double tau = 60;
        var d = new QuasiSteadyDetector(25, 0.8, 0.03, settleSeconds: 120, timeConstant: tau);
        QuasiSteadyDetector.Sample? sample = null;
        for (var t = 1; t <= 200 && sample is null; t++)
        {
            sample = d.Add(80 - (10 * Math.Exp(-t / tau)), 300, 0.5, 0.5, 1);
        }

        Assert.NotNull(sample);
        Assert.InRange(sample!.Value.Temperature, 79.6, 80.4);
    }
}

public class PowerGovernorTests
{
    private static GovernorInput Input(double current, double temperature, bool saturated, double dt = 1) => new()
    {
        Dt = dt,
        CurrentLimit = current,
        UpperLimit = 350,
        LowerLimit = 230,
        Band = 1.5,
        FansSaturated = saturated,
        Constraints = new[] { new GovernorConstraint("記憶體", temperature, 94, 106) },
    };

    [Fact]
    public void LowersPowerWhenFansAreSaturatedAndTooHot()
    {
        var g = new PowerGovernor();
        var limit = 350.0;
        for (var t = 0; t < 30; t++)
        {
            limit = g.Step(Input(limit, 99, saturated: true)).Limit;
        }

        Assert.True(limit < 350, $"功耗上限沒有下降：{limit}");
        Assert.True(limit >= 230);
    }

    [Fact]
    public void LeavesPowerAloneWhileFansStillHaveHeadroom()
    {
        var g = new PowerGovernor();
        var output = g.Step(Input(350, 99, saturated: false));
        for (var t = 0; t < 30; t++)
        {
            output = g.Step(Input(output.Limit, 99, saturated: false));
        }

        Assert.Equal(350, output.Limit);
        Assert.False(output.Throttling);
    }

    [Fact]
    public void RestoresPowerSlowlyWhenCool()
    {
        var g = new PowerGovernor();
        var limit = 260.0;
        for (var t = 0; t < 60; t++)
        {
            limit = g.Step(Input(limit, 85, saturated: false)).Limit;
        }

        // 每 5 秒 +5 W（15 秒確認期後開始）
        Assert.InRange(limit, 300, 315);
    }

    [Fact]
    public void CriticalTemperatureCutsPowerImmediately()
    {
        var g = new PowerGovernor();
        var output = g.Step(Input(350, 107, saturated: false));
        Assert.Equal(298, output.Limit);
        Assert.True(output.Throttling);
    }

    [Fact]
    public void NeverGoesBelowTheLowerBound()
    {
        var g = new PowerGovernor();
        var limit = 350.0;
        for (var t = 0; t < 300; t++)
        {
            limit = g.Step(Input(limit, 107, saturated: true)).Limit;
        }

        Assert.Equal(230, limit);
    }
}
