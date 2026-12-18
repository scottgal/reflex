using Reflex;

internal sealed partial class Firewall
{
    public void Report(string preview)
    {
        var limits = policy.Limits;
        var sample = rates.Snapshot();
        var refused = Refusals;
        Console.WriteLine($"{(enabled ? "Refused" : "Would refuse")} {refused} of {sample.Requests} requests{(learning ? " (rates only during learning)" : "")}.");
        Console.WriteLine($"Peak arrivals in one second: IP {(sample.IpSampleLimited ? "at least " : "")}{sample.PeakIp}/{limits.PerIp}, busiest endpoint {sample.PeakEndpoint}, global {sample.PeakGlobal}/{limits.Global}.");
        Console.WriteLine($"{(enabled ? "Actual" : "Preview")} rate limits: {hits[1]} IP (429), {hits[2]} endpoint (503), {hits[3]} global (503). Forwarding errors: {failures}.");
        if (!learning)
            Console.WriteLine($"{(enabled ? "Blocked" : "Would block")} for variance: {methods} method (403), {sizes} size (413), {formats} format (415), {extreme} over 4x peak (429).");
        if (!learning)
            Console.WriteLine($"{(enabled ? "Blocked" : "Would block")} for paths: {probes} probes, {extensionBlocks} extensions (403).");
        foreach (var ((route, status), reason) in examples)
            Console.WriteLine(status == 0 ? $"Review {route}: {reason}." : $"{status} {route}: {reason}.");
        // Summarise after drain. These observations never participate in admission.
        var reports = 0;
        foreach (var (name, state) in policy.Routes)
        {
            foreach (var (label, group) in state.Groups)
            {
                if (group.Recent?.UsualPeak is not int recent) continue;
                var reference = learning ? EndpointBaseline.UsualPeak(group.Peaks.Values.Order().ToArray()) : group.Limit;
                if (reference == null || reference == recent && recent != BurstBaseline.Overflow) continue;
                if (++reports <= 10)
                    Console.WriteLine($"Review {name} [{label}]: policy peak {reference}, recent burst p95 {recent}{(recent == BurstBaseline.Overflow ? "+" : "")} ({group.Recent.Samples} successful bursts).");
            }
            if (learning) continue;
            foreach (var (kind, count) in state.Responses)
            {
                if (kind is not ("page" or "json" or "resource") || state.KnownKinds.Contains(kind)) continue;
                if (++reports <= 10) Console.WriteLine($"Review {name}: new response kind {kind} ({count}).");
            }
        }
        if (reports > 10) Console.WriteLine($"{reports - 10} more changes.");
        foreach (var (name, count) in newRoutes.OrderByDescending(x => x.Value).Take(5))
            Console.WriteLine($"Outside policy: {name} ({count}).");
        policy.Sequences.Report(learning);
        if (learning) return;
        if (unseenDeferred > 0)
            Console.WriteLine($"Of the concurrency 429s, {unseenDeferred} for transitions unseen under pressure.");
        Console.WriteLine($"Temporary bans: {banned} {(enabled ? "blocked" : "would block")} (429), {untrackedFailures} failures outside tracking capacity.");
        Console.WriteLine($"{(enabled ? "Actual" : "Preview")} concurrency limits: 429: {deferred}, 503: {capacity}. Outside inventory: {policy.Skipped}.");
        foreach (var (name, state) in policy.Routes.Where(r => r.Value.Requests > 0).OrderByDescending(r => r.Value.Refused).Take(10))
        {
            var statuses = string.Join(", ", state.StatusCodes.OrderBy(x => x.Key).Select(x => $"{x.Key}={x.Value}"));
            Console.WriteLine($"{name}: {state.Requests} requests, {state.Assessed} assessed, {state.Above} above peak, {state.Refused} concurrency refusals. Origin totals: {statuses}.");
        }
        if (!enabled && policy.Paths.Count == 0 && policy.Routes.Values.All(x => x.Assessed == 0))
            Console.WriteLine("No assessed traffic. Check grouping and route coverage before enabling.");
        else if (!enabled && preview == Learning.Proposal)
            Console.WriteLine("If the impact is acceptable, run reflex-proxy approve, then reflex-proxy enable.");
    }
}
