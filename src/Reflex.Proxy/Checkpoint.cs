using System.Text.Json.Serialization;
using Reflex;

// Only completed peaks and observations cross the process boundary. Never restore
// open connections, active requests, per-second budgets or policy settings from SQLite.
internal sealed record Checkpoint(long Skipped, SavedRoute[] Routes, FailureSnapshot? Failures,
    Transitions.Pair[]? Pairs)
{
    public static Checkpoint Capture(Learning policy, bool learning)
    {
        var routes = policy.Routes.Concat(policy.Candidates)
            .Select(pair => SavedRoute.Capture(pair.Key, pair.Value, learning)).ToArray();
        return new(policy.Skipped, routes, policy.Failures.Capture(DateTimeOffset.UtcNow.ToUnixTimeSeconds()),
            learning ? policy.Sequences.Snapshot() : null);
    }

    public void Restore(Learning policy, bool learning)
    {
        if (!learning && Failures != null) policy.Failures.Restore(Failures, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        if (learning && Pairs != null) policy.Sequences.Restore(Pairs);
        if (learning) policy.Skipped = Skipped;
        foreach (var route in Routes) route.Restore(policy, learning);
    }
}

internal sealed record SavedRoute(string Name, string[]? Members, long Requests, long Unlinked,
    long OutsideSample, Dictionary<string, long> Responses, long Successes, string[] Formats,
    long[] Lengths, Dictionary<string, SavedGroup> Groups, Dictionary<int, long>? StatusCodes)
{
    public static SavedRoute Capture(string name, RouteState state, bool learning) =>
        new(name, state.Members?.ToArray(), state.Requests, state.Unlinked, state.OutsideSample,
            new(state.Responses), state.Request.Successes, state.Request.Formats.ToArray(),
            state.Request.Lengths.ToArray(), state.Groups.ToDictionary(p => p.Key, p =>
                new SavedGroup(learning ? new(p.Value.Peaks) : new(), p.Value.Recent?.Samples ?? 0,
                    p.Value.Recent?.Snapshot(), p.Value.Recent?.UsualPeak)), new(state.StatusCodes));

    public void Restore(Learning policy, bool learning)
    {
        RouteState state;
        if (learning)
        {
            var map = Members == null ? policy.Routes : policy.Candidates;
            state = new RouteState { Members = Members?.ToHashSet(), Requests = Requests,
                Unlinked = Unlinked, OutsideSample = OutsideSample };
            map.Add(Name, state);
            foreach (var pair in Responses) state.Responses.Add(pair.Key, pair.Value);
            state.Request.Successes = Successes;
            state.Request.Formats.UnionWith(Formats);
            state.Request.Lengths.AddRange(Lengths);
        }
        else state = policy.Routes[Name];

        if (StatusCodes != null)
            foreach (var pair in StatusCodes) state.StatusCodes.Add(pair.Key, pair.Value);

        foreach (var (label, saved) in Groups)
        {
            var group = state.Group(label, learning) ?? throw new InvalidDataException("Unknown saved group.");
            if (learning)
                foreach (var (key, peak) in saved.Peaks) group.Peaks.Add(key, peak);
            if (saved.Mass != null) group.Recent = BurstBaseline.Restore(saved.Samples, saved.Mass);
        }
    }
}

internal sealed record SavedGroup(Dictionary<string, int> Peaks, long Samples, double[]? Mass, int? P95);

[JsonSerializable(typeof(Checkpoint))]
internal partial class StateJson : JsonSerializerContext;
