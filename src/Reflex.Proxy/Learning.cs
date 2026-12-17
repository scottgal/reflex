using System.Text.Json;
using Reflex;

// One calibration run for the one route protected by this proxy. Only counts leave memory.
internal sealed class Learning(bool trusted)
{
    public const string Proposal = "reflex.proposed.json";
    public const string Approved = "reflex.json";
    private const string Route = "GET /api/appointments/{id}";
    private readonly Dictionary<Workflow, Dictionary<string, int>> _groups = trusted
        ? new() { [Workflow.Customer] = new(), [Workflow.Dashboard] = new() }
        : new() { [Workflow.Unclassified] = new() };
    private int _unlabelled;
    private int _overflow;

    // Called under the admission lock. Each distinct visit has one vote per workflow.
    public string? Record(Workflow? workflow, string? visit, int concurrency)
    {
        if (visit is null || workflow is null)
        {
            if (++_unlabelled != 1) return null;
            return trusted ? "Missing trusted visit or workflow. Skipping."
                : "Missing visit cookie. Start a visit in the app before requesting appointments.";
        }

        var visits = _groups[workflow.Value];
        if (visits.TryGetValue(visit, out var peak))
            visits[visit] = Math.Max(peak, concurrency);
        else if (visits.Count < EndpointReflex.Window)
        {
            visits.Add(visit, concurrency);
            if (visits.Count is 1 or EndpointReflex.Minimum or EndpointReflex.Window)
                return $"{workflow}: {visits.Count} distinct visits. Minimum {EndpointReflex.Minimum} per group.";
        }
        else
            _overflow++;
        return null;
    }

    // Called once after Kestrel drains. Never write or promote the active policy.
    public void Finish()
    {
        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true }))
        {
            json.WriteStartObject();
            json.WriteString("endpoint", Route);
            foreach (var (group, visits) in _groups)
                WriteGroup(json, group.ToString().ToLowerInvariant(), visits);
            json.WriteNumber("unlabelledRequests", _unlabelled);
            json.WriteNumber("outsideSampleRequests", _overflow);
            json.WriteEndObject();
        }
        var temp = Proposal + ".tmp";
        File.WriteAllBytes(temp, buffer.ToArray());
        File.Move(temp, Proposal, overwrite: true);
        Console.WriteLine($"Saved {Proposal}. Unlabelled requests: {_unlabelled}. Outside sample: {_overflow}.");
        if (_groups.Values.Any(v => v.Count < EndpointReflex.Minimum))
            Console.WriteLine($"Need {EndpointReflex.Minimum} distinct visits per workflow. Repeat learn with enough traffic.");
        else
            Console.WriteLine("Next: reflex-proxy observe. Review the distribution before copying the proposal to reflex.json.");
    }

    private static void WriteGroup(Utf8JsonWriter json, string name, Dictionary<string, int> visits)
    {
        var peaks = visits.Values.Order().ToArray();
        json.WriteStartObject(name);
        json.WriteNumber("visits", peaks.Length);
        json.WriteStartObject("peakCounts");
        foreach (var bucket in peaks.GroupBy(n => n))
            json.WriteNumber(bucket.Key.ToString(), bucket.Count());
        json.WriteEndObject();
        int? limit = EndpointReflex.UsualPeak(peaks);
        if (limit is int value) json.WriteNumber("usualPeak", value);
        else json.WriteNull("usualPeak");
        json.WriteEndObject();
        if (limit is int p95)
            Console.WriteLine($"{name}: {peaks.Length} visits, median {peaks[(peaks.Length - 1) / 2]}, p95 {p95}, max {peaks[^1]}, {peaks.Count(v => v > p95)} above p95.");
        else
            Console.WriteLine($"{name}: {peaks.Length} visits, insufficient sample.");
    }

    public static EndpointReflex Load(string path, bool trusted)
    {
        if (!File.Exists(path)) throw new FormatException($"Missing {path}.");
        using var data = JsonDocument.Parse(File.ReadAllBytes(path));
        var root = data.RootElement;
        if (root.GetProperty("endpoint").GetString() != Route)
            throw new FormatException($"Expected {Route}.");
        if (root.TryGetProperty("unclassified", out _) == trusted)
            throw new FormatException("Grouping differs from the learning run. Check REFLEX_TRUST_INGRESS.");
        return trusted ? EndpointReflex.FromReviewedLimits(Read("customer"), Read("dashboard"))
            : EndpointReflex.FromUnclassifiedLimit(Read("unclassified"));

        int Read(string group)
        {
            var item = root.GetProperty(group);
            if (item.GetProperty("visits").GetInt32() < EndpointReflex.Minimum ||
                item.GetProperty("usualPeak").ValueKind != JsonValueKind.Number ||
                !item.GetProperty("usualPeak").TryGetInt32(out var peak) || peak < 1)
                throw new FormatException($"Need {EndpointReflex.Minimum} visits and a positive usualPeak for {group}.");
            return peak;
        }
    }
}
