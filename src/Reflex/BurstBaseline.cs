namespace Reflex;

// EWMA of the probability of each peak, rather than an average of percentiles.
// The caller serialises completed bursts. The last bin represents all peaks >= 33.
public sealed class BurstBaseline
{
    public const int Overflow = 33;
    private const double Weight = 0.02;
    private readonly double[] _mass = new double[Overflow];
    public long Samples { get; private set; }

    public double[] Snapshot() => (double[])_mass.Clone();

    public static BurstBaseline Restore(long samples, double[] mass)
    {
        if (samples < 1 || mass.Length != Overflow || mass.Any(n => !double.IsFinite(n) || n < 0)
            || Math.Abs(mass.Sum() - 1) > 1e-9)
            throw new InvalidDataException("Invalid saved burst distribution.");
        var result = new BurstBaseline { Samples = samples };
        mass.CopyTo(result._mass, 0);
        return result;
    }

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
