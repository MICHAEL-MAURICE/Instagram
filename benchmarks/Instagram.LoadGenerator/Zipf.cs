namespace Instagram.LoadGenerator;

/// <summary>Zipf(s) sampler over ranks 0..n-1 via a precomputed CDF and binary search (O(log n) per draw).</summary>
public sealed class Zipf
{
    private readonly double[] _cdf;
    public Zipf(int n, double s)
    {
        _cdf = new double[n];
        double sum = 0;
        for (var i = 0; i < n; i++) { sum += 1.0 / Math.Pow(i + 1, s); _cdf[i] = sum; }
        for (var i = 0; i < n; i++) _cdf[i] /= sum;
    }
    public int Next(Random rng)
    {
        var u = rng.NextDouble();
        var i = Array.BinarySearch(_cdf, u);
        return i >= 0 ? i : Math.Min(~i, _cdf.Length - 1);
    }
}
