using System.Text.Json;
using Reflex;

internal sealed class Learning(string origin, string grouping)
{
    public const string Proposal = "reflex.proposed.json";
    public const string Approved = "reflex.json";
    public const string Inventory = "reflex.inventory.json";
    public readonly Dictionary<string, RouteState> Routes = new();
    public RateLimits Limits = new();
    public long Skipped;

    public void Finish()
    {
        var ready = 0;
        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true }))
        {
            json.WriteStartObject();
            json.WriteString("origin", origin);
            json.WriteString("grouping", grouping);
            json.WriteStartObject("requestsPerSecond");
            json.WriteNumber("perIp", Limits.PerIp);
            json.WriteNumber("perEndpoint", Limits.PerEndpoint);
            json.WriteNumber("global", Limits.Global);
            json.WriteEndObject();
            json.WriteNumber("untrackedRequests", Skipped);
            json.WriteStartObject("routes");
            foreach (var (route, state) in Routes.OrderByDescending(x => x.Value.Requests))
            {
                json.WriteStartObject(route);
                json.WriteNumber("requests", state.Requests);
                json.WriteNumber("unlinked", state.Unlinked);
                json.WriteNumber("outsideSample", state.OutsideSample);
                json.WriteStartObject("responses");
                foreach (var (kind, count) in state.Responses) json.WriteNumber(kind, count);
                json.WriteEndObject();
                json.WriteStartObject("groups");
                foreach (var (group, observations) in state.Groups)
                {
                    var peaks = observations.Peaks.Values.Order().ToArray();
                    json.WriteStartObject(group);
                    json.WriteNumber("samples", peaks.Length);
                    json.WriteStartObject("peakCounts");
                    foreach (var bucket in peaks.GroupBy(n => n))
                        json.WriteNumber(bucket.Key.ToString(), bucket.Count());
                    json.WriteEndObject();
                    if (EndpointBaseline.UsualPeak(peaks) is int limit)
                    {
                        ready++;
                        json.WriteNumber("usualPeak", limit);
                    }
                    else json.WriteNull("usualPeak");
                    json.WriteEndObject();
                }
                json.WriteEndObject();
                json.WriteEndObject();
            }
            json.WriteEndObject();
            json.WriteEndObject();
        }
        Console.WriteLine($"{Routes.Count} routes, {ready} ready groups, {Skipped} untracked requests.");
        foreach (var (route, state) in Routes.OrderByDescending(x => x.Value.Requests).Take(10))
            Console.WriteLine($"{route}  {state.Requests} requests  {string.Join(", ", state.Responses.Select(p => $"{p.Key} {p.Value}"))}");
        if (Routes.Count == 0) return;
        var bytes = buffer.ToArray();
        Save(Inventory, bytes);
        if (ready == 0)
        {
            Console.WriteLine($"See {Inventory}. No policy changed. Need {EndpointBaseline.Minimum} samples in one route group.");
            return;
        }
        Save(Proposal, bytes);
        Console.WriteLine($"Saved {Proposal}. Run reflex-proxy again to preview it on fresh traffic.");
    }

    private static void Save(string path, byte[] bytes)
    {
        var temp = path + "." + Path.GetRandomFileName() + ".tmp";
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var file = new FileStream(temp, options))
                file.Write(bytes);
            File.Move(temp, path, overwrite: true);
        }
        finally { File.Delete(temp); }
    }

    public void Load(string path, bool approve = false)
    {
        if (!File.Exists(path)) throw new FormatException($"Missing {path}.");
        using var file = File.OpenRead(path);
        if (file.Length > 8_388_608) throw new FormatException("Policy exceeds 8 MiB.");
        var bytes = new byte[(int)file.Length];
        file.ReadExactly(bytes);
        using var data = JsonDocument.Parse(bytes, new JsonDocumentOptions { AllowDuplicateProperties = false, MaxDepth = 12 });
        var root = data.RootElement;
        if (!root.TryGetProperty("routes", out var routes))
            throw new FormatException("Run learn again to discover the application's routes.");
        CheckNames(root, "origin", "grouping", "requestsPerSecond", "routes", "untrackedRequests");
        if (root.GetProperty("origin").GetString() != origin || root.GetProperty("grouping").GetString() != grouping)
            throw new FormatException("Origin or grouping differs from the learning run.");
        var rates = root.GetProperty("requestsPerSecond");
        CheckNames(rates, "perIp", "perEndpoint", "global");
        Limits = new RateLimits(Positive(rates, "perIp"), Positive(rates, "perEndpoint"), Positive(rates, "global"));
        var ready = 0;
        foreach (var route in routes.EnumerateObject())
        {
            if (Routes.Count >= Discovery.MaxRoutes) throw new FormatException("Too many routes.");
            CheckNames(route.Value, "requests", "unlinked", "outsideSample", "responses", "groups", "rate", "pressure", "capacity");
            var state = new RouteState();
            Routes.Add(route.Name, state);
            if (route.Value.TryGetProperty("rate", out _)) state.Rate = Positive(route.Value, "rate");
            if (route.Value.TryGetProperty("pressure", out _)) state.Pressure = Positive(route.Value, "pressure");
            if (route.Value.TryGetProperty("capacity", out _)) state.Capacity = Positive(route.Value, "capacity");
            if (state.Pressure >= state.Capacity) throw new FormatException("Pressure must be below capacity.");
            foreach (var group in route.Value.GetProperty("groups").EnumerateObject())
            {
                var value = group.Value;
                CheckNames(value, "usualPeak", "samples", "peakCounts");
                if (value.GetProperty("usualPeak").ValueKind == JsonValueKind.Null) continue;
                var count = Positive(value, "samples");
                if (count is < EndpointBaseline.Minimum or > EndpointBaseline.Window || state.Groups.Count >= Discovery.MaxGroups)
                    throw new FormatException("Invalid group or insufficient samples.");
                long recorded = 0;
                foreach (var bucket in value.GetProperty("peakCounts").EnumerateObject())
                {
                    if (!int.TryParse(bucket.Name, out var peak) || peak < 1 || bucket.Value.GetInt32() < 1)
                        throw new FormatException("Invalid peak histogram.");
                    recorded += bucket.Value.GetInt32();
                }
                if (recorded != count) throw new FormatException("Sample count and histogram disagree.");
                if (grouping != "ingress" && group.Name != "all") throw new FormatException("Unexpected group.");
                state.Groups.Add(group.Name, new GroupState { Limit = Positive(value, "usualPeak") });
                ready++;
            }
        }
        if (ready == 0) throw new FormatException("No reviewed baselines.");
        Console.WriteLine($"{Routes.Count} routes, {ready} active baselines.");
        if (!approve) return;
        if (File.Exists(Approved))
        {
            if (new FileInfo(Approved).Length > 8_388_608) throw new FormatException("Existing policy too large to back up.");
            Save(Approved + ".previous", File.ReadAllBytes(Approved));
        }
        Save(Approved, bytes);
    }

    private static void CheckNames(JsonElement obj, params string[] names)
    {
        foreach (var property in obj.EnumerateObject())
            if (!names.Contains(property.Name)) throw new FormatException("Unrecognised policy field. Check the proposal.");
    }

    private static int Positive(JsonElement item, string key) =>
        item.GetProperty(key).GetInt32() is > 0 and var n ? n : throw new FormatException($"{key} must be positive.");
}
