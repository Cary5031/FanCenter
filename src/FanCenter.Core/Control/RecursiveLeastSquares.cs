namespace FanCenter.Core.Control;

/// <summary>
/// 具遺忘因子的遞迴最小平方法（RLS），用於線上辨識熱模型參數。
/// 含共變異數上限保護，避免長時間缺乏激勵時共變異數爆炸（windup）。
/// <para>
/// 可對個別參數加「過程雜訊」（卡爾曼濾波的隨機漫步假設）：例如溫度偏差項會隨室溫、
/// 季節慢慢漂移，讓它單獨保持可調，而不必用很強的遺忘因子讓所有參數一起忘記。
/// </para>
/// </summary>
public sealed class RecursiveLeastSquares
{
    private readonly double _lambda;
    private readonly double _maxTrace;
    private readonly double[]? _processNoise;

    public RecursiveLeastSquares(double[] theta, double[] variance, double lambda = 0.995, double maxTrace = 1e6, double[]? processNoise = null)
    {
        if (theta.Length != variance.Length || (processNoise is not null && processNoise.Length != theta.Length))
        {
            throw new ArgumentException("參數與變異數長度不同");
        }

        Theta = (double[])theta.Clone();
        P = new double[theta.Length, theta.Length];
        for (var i = 0; i < theta.Length; i++)
        {
            P[i, i] = variance[i];
        }

        _lambda = lambda;
        _maxTrace = maxTrace;
        _processNoise = processNoise is null ? null : (double[])processNoise.Clone();
    }

    public double[] Theta { get; }

    public double[,] P { get; }

    public int Dimension => Theta.Length;

    public double Predict(ReadOnlySpan<double> phi)
    {
        var y = 0.0;
        for (var i = 0; i < Theta.Length; i++)
        {
            y += Theta[i] * phi[i];
        }

        return y;
    }

    /// <summary>
    /// 以一筆觀測更新參數，回傳更新前的預測誤差（a-priori residual）。
    /// <paramref name="weight"/>（0..1]：觀測的可信度，小於 1 時這筆資料的影響按比例減弱（加權 RLS，用於穩健估測）。
    /// </summary>
    public double Update(ReadOnlySpan<double> phi, double y, double weight = 1.0)
    {
        var n = Theta.Length;
        Span<double> pphi = stackalloc double[n];
        for (var i = 0; i < n; i++)
        {
            var s = 0.0;
            for (var j = 0; j < n; j++)
            {
                s += P[i, j] * phi[j];
            }

            pphi[i] = s;
        }

        var denom = _lambda / Math.Clamp(weight, 1e-3, 1.0);
        for (var i = 0; i < n; i++)
        {
            denom += phi[i] * pphi[i];
        }

        var error = y - Predict(phi);
        Span<double> k = stackalloc double[n];
        for (var i = 0; i < n; i++)
        {
            k[i] = pphi[i] / denom;
            Theta[i] += k[i] * error;
        }

        for (var i = 0; i < n; i++)
        {
            for (var j = 0; j < n; j++)
            {
                P[i, j] = (P[i, j] - (k[i] * pphi[j])) / _lambda;
            }
        }

        var trace = 0.0;
        for (var i = 0; i < n; i++)
        {
            for (var j = i + 1; j < n; j++)
            {
                var avg = (P[i, j] + P[j, i]) / 2;
                P[i, j] = avg;
                P[j, i] = avg;
            }

            if (_processNoise is not null)
            {
                P[i, i] += _processNoise[i];
            }

            trace += P[i, i];
        }

        if (trace > _maxTrace)
        {
            var scale = _maxTrace / trace;
            for (var i = 0; i < n; i++)
            {
                for (var j = 0; j < n; j++)
                {
                    P[i, j] *= scale;
                }
            }
        }

        return error;
    }

    public double[] ExportCovariance()
    {
        var n = Theta.Length;
        var flat = new double[n * n];
        for (var i = 0; i < n; i++)
        {
            for (var j = 0; j < n; j++)
            {
                flat[(i * n) + j] = P[i, j];
            }
        }

        return flat;
    }

    public void Import(double[] theta, double[] covariance)
    {
        var n = Theta.Length;
        if (theta.Length != n || covariance.Length != n * n)
        {
            return;
        }

        Array.Copy(theta, Theta, n);
        for (var i = 0; i < n; i++)
        {
            for (var j = 0; j < n; j++)
            {
                P[i, j] = covariance[(i * n) + j];
            }
        }
    }
}
