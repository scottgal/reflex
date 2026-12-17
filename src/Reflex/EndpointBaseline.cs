namespace Reflex;

public static class EndpointBaseline
{
    public const int Minimum = 20;
    public const int Window = 100;

    public static int? UsualPeak(ReadOnlySpan<int> sortedPeaks) =>
        sortedPeaks.Length < Minimum ? null : sortedPeaks[(int)Math.Ceiling(0.95 * sortedPeaks.Length) - 1];
}
