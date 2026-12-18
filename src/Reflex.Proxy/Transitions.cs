using System.Text.Json;
using Reflex;

// Calls are serialised by the firewall gate. A step stores a route, never a link
// to an earlier step. Only aggregate counts cross a process boundary.
internal sealed class Transitions(TimeProvider clock)
{
    private const int MaxVisits = 1024;
    private const int MaxPairs = 1024;
    private readonly Dictionary<string, LinkedListNode<Step>> _visits = new();
    private readonly LinkedList<Step> _recent = new();
    private readonly Dictionary<(string Group, string Source, string Target), long> _counts = new();
    private readonly Dictionary<(string Group, string Source), long> _departures = new();
    private readonly Dictionary<(string Group, string Source, string Target), long> _unseen = new();
    private readonly Dictionary<(string Group, string Target), long> _arrivals = new();
    private long _extra;

    public sealed class Step(string key, string group, long arrived, string? previous)
    {
        public string Key { get; } = key;
        public string Group { get; } = group;
        public long Arrived { get; } = arrived;
        public string? Previous { get; } = previous;
        public string? Completed;
    }

    public Step? Begin(string? key, string group, bool tracked, bool learning)
    {
        if (key == null || !learning && _counts.Count == 0) return null;
        var now = clock.GetTimestamp();
        while (_recent.First is { } oldest && clock.GetElapsedTime(oldest.Value.Arrived, now) >= TimeSpan.FromMinutes(15))
        {
            _visits.Remove(oldest.Value.Key);
            _recent.RemoveFirst();
        }
        string? previous = null;
        if (_visits.Remove(key, out var prior))
        {
            _recent.Remove(prior);
            if (prior.Value.Group == group)
                previous = prior.Value.Completed;
        }
        if (!tracked) return null;
        if (_visits.Count == MaxVisits)
        {
            _visits.Remove(_recent.First!.Value.Key);
            _recent.RemoveFirst();
        }
        // Until this request completes its successor sees a gap. Refused,
        // failed and overlapping requests therefore cannot invent a pair.
        var step = new Step(key, group, now, previous);
        _visits.Add(key, _recent.AddLast(step));
        return step;
    }

    // Admission has no response yet. Require evidence at both ends of the
    // proposed pair and skip a sample frozen at the storage limit.
    public bool ShouldDefer(Step step, string target) =>
        _counts.Count < MaxPairs && step.Previous is { } from &&
        _arrivals.GetValueOrDefault((step.Group, target)) >= EndpointBaseline.Minimum &&
        Unseen(step.Group, from, target);

    private bool Unseen(string group, string from, string to) =>
        !_counts.ContainsKey((group, from, to)) &&
        _departures.GetValueOrDefault((group, from)) >= EndpointBaseline.Minimum;

    public void Complete(Step step, string route, string kind, bool learning)
    {
        if (kind == "resource")
        {
            step.Completed = step.Previous;
            return;
        }
        if (kind is not ("page" or "json")) return;
        step.Completed = route;
        if (step.Previous is not { } from) return;

        var pair = (step.Group, from, route);
        if (learning)
        {
            // Freeze the whole sample at capacity to preserve the denominator.
            if (_counts.Count < MaxPairs) _counts[pair] = _counts.GetValueOrDefault(pair) + 1;
        }
        else if (Unseen(step.Group, from, route))
        {
            if (_unseen.TryGetValue(pair, out var count) || _unseen.Count < 10) _unseen[pair] = count + 1;
            else _extra++;
        }
    }

    public void Report(bool learning)
    {
        if (learning && _counts.Count == MaxPairs)
            Console.WriteLine("Transition sample frozen at 1024 pairs. Review coverage before approval.");
        foreach (var ((group, from, to), count) in _unseen)
            Console.WriteLine($"Review transition [{group}]: {from} -> {to} (0 of {_departures[(group, from)]} reviewed departures, {count} this run).");
        if (_extra > 0) Console.WriteLine($"{_extra} additional unseen transitions outside the report.");
    }

    public record Pair(string Group, string Source, string Target, long Count);

    public Pair[] Snapshot() => _counts.Select(p =>
        new Pair(p.Key.Group, p.Key.Source, p.Key.Target, p.Value)).ToArray();

    public void Restore(Pair[] pairs)
    {
        foreach (var pair in pairs) Add(pair);
    }

    private void Add(Pair pair)
    {
        if (_counts.Count >= MaxPairs || pair.Count < 1 ||
            !_counts.TryAdd((pair.Group, pair.Source, pair.Target), pair.Count))
            throw new FormatException("Invalid or duplicate transition.");
        var key = (pair.Group, pair.Source);
        _departures[key] = checked(_departures.GetValueOrDefault(key) + pair.Count);
        var destination = (pair.Group, pair.Target);
        _arrivals[destination] = checked(_arrivals.GetValueOrDefault(destination) + pair.Count);
    }

    public void Write(Utf8JsonWriter json)
    {
        if (_counts.Count == 0) return;
        json.WriteStartArray("transitions");
        foreach (var ((group, from, to), count) in _counts)
        {
            json.WriteStartObject();
            json.WriteString("group", group);
            json.WriteString("source", from);
            json.WriteString("target", to);
            json.WriteNumber("count", count);
            json.WriteEndObject();
        }
        json.WriteEndArray();
    }

    public void Read(JsonElement root, string grouping, Learning policy)
    {
        if (!root.TryGetProperty("transitions", out var array)) return;
        bool Known(string route) => policy.Routes.ContainsKey(route) || policy.Aliases.ContainsKey(route);
        foreach (var item in array.EnumerateArray())
        {
            Learning.CheckNames(item, "group", "source", "target", "count");
            var group = item.GetProperty("group").GetString() ?? "";
            var from = item.GetProperty("source").GetString() ?? "";
            var to = item.GetProperty("target").GetString() ?? "";
            if (grouping == "ip" || grouping != "ingress" && group != "all" ||
                group.Length is 0 or > 48 || !group.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') ||
                !Known(from) || !Known(to))
                throw new FormatException("Check transition grouping and route membership.");
            Add(new(group, from, to, item.GetProperty("count").GetInt64()));
        }
    }
}
