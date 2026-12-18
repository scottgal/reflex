namespace Reflex;

// EWMA of the probability of each peak, rather than an average of percentiles.
// The caller serialises completed bursts. The last bin represents all peaks >= 33.
public sealed class BurstBaseline
{
    public const int Overflow = 33;
    private const double Weight = 0.02;
    private readonly double[] _mass = new double[Overflow];
    public long Samples { get; private set; }

    public void Record(int peak)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(peak);
        Samples++;
        var weight = Samples <= EndpointBaseline.Minimum ? 1d / Samples : Weight;
        for (var i = 0; i < _mass.Length; i++) _mass[i] *= 1 - weight;
        _mass[Math.Min(peak, Overflow) - 1] += weight;
    }

    public int? UsualPeak
    {
        get
        {
            if (Samples < EndpointBaseline.Minimum) return null;
            double cumulative = 0;
            for (var i = 0; i < _mass.Length - 1; i++)
            {
                cumulative += _mass[i];
                if (cumulative >= .95 - 1e-12) return i + 1;
            }
            return Overflow;
        }
    }
}
