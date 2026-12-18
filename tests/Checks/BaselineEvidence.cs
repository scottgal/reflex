using Reflex;

// Synthetic rollout. Each visit contains one burst. Both scenarios present the
// same ordered peaks to the proxy. Only the app's release assignments differ.
internal static class BaselineEvidence
{
    public static void Check()
    {
        var visits = new List<(int Peak, bool Rollout, bool Control)>();
        var recent = new BurstBaseline();
        for (var window = 0; window < 5; window++)
        {
            for (var i = 0; i < 20; i++)
            {
                var three = i < 2 * window;
                // Of the 20 visits with three lookups, four saw the new build in
                // the control case. Each window still has the same rollout size.
                var shared = new[] { 0, 0, 1, 1, 2 }[window];
                var control = i >= 2 * window - shared && i < 4 * window - shared;
                visits.Add((three ? 3 : 2, three, control));
                recent.Record(three ? 3 : 2);
            }
        }
        var peak = EndpointBaseline.UsualPeak(visits.Select(v => v.Peak).Order().ToArray());
        Console.WriteLine($"Rollout check: {visits.Count} visits, pooled p95 {peak}, recent burst p95 {recent.UsualPeak}.");
        if (peak != 3 || recent.UsualPeak != 3) throw new InvalidOperationException("Unexpected aggregate.");
        foreach (var (name, rollout) in new[] { ("Aligned", true), ("Unrelated", false) })
        {
            var changed = visits.Where(v => rollout ? v.Rollout : v.Control).ToArray();
            var triples = changed.Count(v => v.Peak == 3);
            if (changed.Length != 20 || triples != (rollout ? 20 : 4))
                throw new InvalidOperationException("Invalid release labels.");
            Console.WriteLine($"{name}: new {triples}/20, old {20 - triples}/80 with three lookups.");
        }
    }
}
