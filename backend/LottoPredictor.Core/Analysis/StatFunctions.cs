namespace LottoPredictor.Core.Analysis;

/// <summary>Statistical helpers used by the bias tests and the honesty checks.</summary>
public static class StatFunctions
{
    /// <summary>Abramowitz &amp; Stegun 7.1.26 approximation, |error| &lt; 1.5e-7.</summary>
    public static double Erf(double x)
    {
        double sign = x < 0 ? -1 : 1;
        x = Math.Abs(x);
        const double a1 = 0.254829592, a2 = -0.284496736, a3 = 1.421413741,
                     a4 = -1.453152027, a5 = 1.061405429, p = 0.3275911;
        double t = 1.0 / (1.0 + p * x);
        double y = 1.0 - ((((a5 * t + a4) * t + a3) * t + a2) * t + a1) * t * Math.Exp(-x * x);
        return sign * y;
    }

    public static double NormalCdf(double z) => 0.5 * (1.0 + Erf(z / Math.Sqrt(2.0)));

    /// <summary>Acklam's inverse normal CDF approximation (relative error ~1e-9).</summary>
    public static double InverseNormalCdf(double p)
    {
        if (p <= 0) return double.NegativeInfinity;
        if (p >= 1) return double.PositiveInfinity;

        double[] a = [-3.969683028665376e+01, 2.209460984245205e+02, -2.759285104469687e+02,
                      1.383577518672690e+02, -3.066479806614716e+01, 2.506628277459239e+00];
        double[] b = [-5.447609879822406e+01, 1.615858368580409e+02, -1.556989798598866e+02,
                      6.680131188771972e+01, -1.328068155288572e+01];
        double[] c = [-7.784894002430293e-03, -3.223964580411365e-01, -2.400758277161838e+00,
                      -2.549732539343734e+00, 4.374664141464968e+00, 2.938163982698783e+00];
        double[] d = [7.784695709041462e-03, 3.224671290700398e-01, 2.445134137142996e+00,
                      3.754408661907416e+00];

        const double pLow = 0.02425, pHigh = 1 - pLow;
        double q, r;
        if (p < pLow)
        {
            q = Math.Sqrt(-2 * Math.Log(p));
            return (((((c[0] * q + c[1]) * q + c[2]) * q + c[3]) * q + c[4]) * q + c[5]) /
                   ((((d[0] * q + d[1]) * q + d[2]) * q + d[3]) * q + 1);
        }
        if (p <= pHigh)
        {
            q = p - 0.5;
            r = q * q;
            return (((((a[0] * r + a[1]) * r + a[2]) * r + a[3]) * r + a[4]) * r + a[5]) * q /
                   (((((b[0] * r + b[1]) * r + b[2]) * r + b[3]) * r + b[4]) * r + 1);
        }
        q = Math.Sqrt(-2 * Math.Log(1 - p));
        return -(((((c[0] * q + c[1]) * q + c[2]) * q + c[3]) * q + c[4]) * q + c[5]) /
                ((((d[0] * q + d[1]) * q + d[2]) * q + d[3]) * q + 1);
    }

    /// <summary>Chi-square survival function via the Wilson–Hilferty normal approximation.</summary>
    public static double ChiSquarePValue(double chiSquare, int df)
    {
        if (df <= 0) return 1.0;
        double t = 2.0 / (9.0 * df);
        double z = (Math.Cbrt(chiSquare / df) - (1.0 - t)) / Math.Sqrt(t);
        return Math.Clamp(1.0 - NormalCdf(z), 0.0, 1.0);
    }

    /// <summary>Exact one-sided P(X &gt;= hits) for X ~ Binomial(trials, probability).
    /// This remains reliable when the expected number of events is far below five, where a
    /// normal approximation is unsuitable.</summary>
    public static double BinomialUpperTail(int trials, int hits, double probability)
    {
        if (trials < 0) throw new ArgumentOutOfRangeException(nameof(trials));
        if (!double.IsFinite(probability) || probability < 0 || probability > 1)
            throw new ArgumentOutOfRangeException(nameof(probability));
        if (hits <= 0) return 1.0;
        if (hits > trials || probability <= 0) return 0.0;
        if (probability >= 1) return 1.0;

        double term = LogChoose(trials, hits) + hits * Math.Log(probability) +
            (trials - hits) * Log1p(-probability);
        double sum = term;
        for (int k = hits + 1; k <= trials; k++)
        {
            term += Math.Log((double)(trials - k + 1) / k) + Math.Log(probability) - Log1p(-probability);
            double max = Math.Max(sum, term);
            sum = max + Log1p(Math.Exp(Math.Min(sum, term) - max));
        }
        return Math.Clamp(Math.Exp(sum), 0.0, 1.0);
    }

    private static double LogChoose(int n, int k)
    {
        k = Math.Min(k, n - k);
        double result = 0;
        for (int i = 1; i <= k; i++)
            result += Math.Log(n - k + i) - Math.Log(i);
        return result;
    }

    /// <summary>Exact upper tail for independent hit events whose probabilities vary by era.</summary>
    public static double PoissonBinomialUpperTail(IReadOnlyList<double> probabilities, int hits)
    {
        if (probabilities.Any(p => !double.IsFinite(p) || p < 0 || p > 1))
            throw new ArgumentOutOfRangeException(nameof(probabilities));
        if (hits <= 0) return 1;
        if (hits > probabilities.Count) return 0;
        var distribution = new double[hits + 1];
        distribution[0] = 1;
        int processed = 0;
        foreach (double p in probabilities)
        {
            for (int k = Math.Min(++processed, hits); k >= 1; k--)
                distribution[k] = k == hits
                    ? distribution[k] + distribution[k - 1] * p
                    : distribution[k] * (1 - p) + distribution[k - 1] * p;
            distribution[0] *= 1 - p;
        }
        return Math.Clamp(distribution[hits], 0, 1);
    }

    private static double Log1p(double x)
    {
        if (Math.Abs(x) > 1e-4)
            return Math.Log(1.0 + x);

        double term = x;
        double sum = 0;
        for (int n = 1; n <= 12; n++)
        {
            sum += (n % 2 == 1 ? term : -term) / n;
            term *= x;
        }
        return sum;
    }
}
