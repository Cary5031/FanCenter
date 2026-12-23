namespace FanCenter.Core.Control;

/// <summary>
/// 具遺忘因子的遞迴最小平方法（RLS），用於線上辨識熱模型參數。
/// <para>
/// 遺忘是「方向性」的（Cao 與 Schwartz，2000）：每筆資料只忘掉它自己正在更新的那個方向的舊資訊。
/// 一般的遺忘因子讓所有參數一起忘記：長時間閒置時工作點固定，高負載時學到的係數得不到補充，
/// 資訊卻照樣以 λ^n 消失（λ＝0.995 時約 1000 筆就只剩千分之七），參數改由雜訊決定。
/// 從來沒有資料的參數則讓共變異數一路累積到上限（windup），上限的等比例縮小又抵銷其他參數的遺忘，使它們學不動。
/// 共變異數上限只留作最後的保護。
/// </para>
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
        ForgetAlong(phi);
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

        var denom = 1 / Math.Clamp(weight, 1e-3, 1.0);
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
                P[i, j] -= k[i] * pphi[j];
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

    /// <summary>
    /// 方向性遺忘：把 φ 方向上的資訊量（φᵀP⁻¹φ）打 λ 折，其他方向的資訊不動。
    /// 以共變異數表示為 P ← P ＋ (1−λ)/λ · φφᵀ／(φᵀP⁻¹φ)。
    /// </summary>
    private void ForgetAlong(ReadOnlySpan<double> phi)
    {
        var n = Theta.Length;
        Span<double> x = stackalloc double[n];
        if (_lambda >= 1 || !TrySolve(phi, x))
        {
            return;
        }

        var information = 0.0;
        for (var i = 0; i < n; i++)
        {
            information += phi[i] * x[i];
        }

        if (!double.IsFinite(information) || information <= 1e-12)
        {
            return;
        }

        var scale = (1 - _lambda) / _lambda / information;
        for (var i = 0; i < n; i++)
        {
            for (var j = 0; j < n; j++)
            {
                P[i, j] += scale * phi[i] * phi[j];
            }
        }
    }

    /// <summary>解 P·x = b（Cholesky 分解）；P 不是正定（捨入誤差、毀損的檔案）時回傳 false。</summary>
    private bool TrySolve(ReadOnlySpan<double> b, Span<double> x)
    {
        var n = Theta.Length;
        Span<double> l = stackalloc double[n * n];
        for (var i = 0; i < n; i++)
        {
            for (var j = 0; j <= i; j++)
            {
                var s = P[i, j];
                for (var k = 0; k < j; k++)
                {
                    s -= l[(i * n) + k] * l[(j * n) + k];
                }

                if (i != j)
                {
                    l[(i * n) + j] = s / l[(j * n) + j];
                }
                else if (s > 0 && double.IsFinite(s))
                {
                    l[(i * n) + i] = Math.Sqrt(s);
                }
                else
                {
                    return false;
                }
            }
        }

        for (var i = 0; i < n; i++)
        {
            var s = b[i];
            for (var k = 0; k < i; k++)
            {
                s -= l[(i * n) + k] * x[k];
            }

            x[i] = s / l[(i * n) + i];
        }

        for (var i = n - 1; i >= 0; i--)
        {
            var s = x[i];
            for (var k = i + 1; k < n; k++)
            {
                s -= l[(k * n) + i] * x[k];
            }

            x[i] = s / l[(i * n) + i];
        }

        return true;
    }

    /// <summary>
    /// 比先驗還不確定的參數（舊版的遺忘因子讓它失去所有資料的支撐）退回先驗：
    /// 把先驗當成一筆觀測融合進來，已經確定的參數組合（例如閒置時的溫度）不受影響。回傳是否有調整。
    /// </summary>
    public bool AnchorTo(ReadOnlySpan<double> theta, ReadOnlySpan<double> variance)
    {
        var n = Theta.Length;
        var changed = false;
        Span<double> column = stackalloc double[n];
        for (var i = 0; i < n; i++)
        {
            if (!(P[i, i] > variance[i] * (1 + 1e-9)))
            {
                continue;
            }

            changed = true;
            for (var j = 0; j < n; j++)
            {
                column[j] = P[j, i];
            }

            var denom = column[i] + variance[i];
            var error = theta[i] - Theta[i];
            for (var j = 0; j < n; j++)
            {
                Theta[j] += column[j] / denom * error;
                for (var k = 0; k < n; k++)
                {
                    P[j, k] -= column[j] * column[k] / denom;
                }
            }
        }

        return changed;
    }

    /// <summary>
    /// 把參數投影到線性限制 aᵀθ ≤ b 之內，回傳是否有移動。
    /// <para>
    /// 以共變異數 P 為度量（θ ← θ − P·a·(aᵀθ − b)／(aᵀP·a)）：沿「資料最不確定」的方向移動，
    /// 資料已經確定的參數組合不受影響。只夾單一座標的話，兩個高度相關的特徵（例如 AI 負載下的
    /// 板卡功耗與記憶體控制器負載）會在「夾回去 → 下一筆資料又推出去」之間沿著限制邊界一路漂移。
    /// 共變異數不變：限制只是邊界，之後資料把參數帶回可行域內時它就不再作用。
    /// </para>
    /// </summary>
    public bool Constrain(ReadOnlySpan<double> a, double b)
    {
        var n = Theta.Length;
        var violation = -b;
        for (var i = 0; i < n; i++)
        {
            violation += a[i] * Theta[i];
        }

        if (violation <= 0)
        {
            return false;
        }

        Span<double> pa = stackalloc double[n];
        var apa = 0.0;
        for (var i = 0; i < n; i++)
        {
            var s = 0.0;
            for (var j = 0; j < n; j++)
            {
                s += P[i, j] * a[j];
            }

            pa[i] = s;
            apa += a[i] * s;
        }

        if (apa > 1e-12 && double.IsFinite(apa))
        {
            for (var i = 0; i < n; i++)
            {
                Theta[i] -= pa[i] * violation / apa;
            }
        }
        else
        {
            // 共變異數在這個方向已經退化：退回歐氏投影
            var aa = 0.0;
            for (var i = 0; i < n; i++)
            {
                aa += a[i] * a[i];
            }

            for (var i = 0; i < n; i++)
            {
                Theta[i] -= a[i] * violation / aa;
            }
        }

        return true;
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
