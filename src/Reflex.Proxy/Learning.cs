using System.Security.Cryptography;
using System.Text.Json;
using Reflex;

internal sealed class Learning(string origin, string grouping)
{
    public const string Proposal = "reflex.proposed.json";
    public const string Approved = "reflex.json";
    public const string Inventory = "reflex.inventory.json";
    public readonly Dictionary<string, RouteState> Routes = new();
    public readonly Dictionary<string, RouteState> Candidates = new();
    public readonly Dictionary<string, string> Aliases = new();
    private readonly HashSet<string> _protectedPaths = new();
    public RateLimits Limits = new();
    public long Skipped;
    public readonly Transitions Sequences = new(TimeProvider.System);
    public readonly PathRules Paths = new();
    public readonly FailureTracker Failures = new();
    public string PolicyDigest { get; private set; } = "";

    // Called under the same lock as the individual route's admission.
    public RouteState? Candidate(string route)
    {
        if (Discovery.Family(route) is not { } name) return null;
        if (!Candidates.TryGetValue(name, out var state))
            Candidates.Add(name, state = new RouteState { Members = new() });
        state.Members!.Add(route);
        state.Requests++;
        return state;
    }

    public void Finish()
    {
        if (Routes.Count == 0) return;
        Paths.Learn(Routes);
        Save(Inventory, Serialize(out _));
        foreach (var (name, state) in Candidates)
        {
            var kind = name.EndsWith("/{slug}", StringComparison.Ordinal) ? "page" : "resource";
            if (state.Members!.Count < 5 || state.Responses.GetValueOrDefault(kind) != state.Requests) continue;
            // Preserve any route that already has an independent baseline.
            if (state.Members.Any(key => Routes[key].Groups.Values.Any(g => g.Peaks.Count >= EndpointBaseline.Minimum))) continue;
            foreach (var member in state.Members) Routes.Remove(member);
            Routes.Add(name, state);
            Console.WriteLine($"Proposed {name} for {state.Members.Count} observed paths.");
        }
        var bytes = Serialize(out var ready);
        Console.WriteLine($"{Routes.Count} routes, {ready} ready groups, {Paths.Count} directory profiles, {Skipped} untracked requests.");
        foreach (var (route, state) in Routes.OrderByDescending(x => x.Value.Requests).Take(10))
            Console.WriteLine($"{route}  {state.Requests} requests  {string.Join(", ", state.Responses.Select(p => $"{p.Key} {p.Value}"))}");
        if (ready == 0 && Paths.Count == 0)
        {
            Console.WriteLine($"See {Inventory}. No policy changed. Need {EndpointBaseline.Minimum} samples in one route group or file directory.");
            return;
        }
        Save(Proposal, bytes);
        Console.WriteLine($"Saved {Proposal}. Run reflex-proxy again to preview it on fresh traffic.");
    }

    private byte[] Serialize(out int ready)
    {
        ready = 0;
        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true }))
        {
            json.WriteStartObject();
            json.WriteString("origin", origin);
            json.WriteString("grouping", grouping);
            Paths.Write(json);
            Sequences.Write(json);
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
                if (state.Members != null)
                {
                    json.WriteStartArray("members");
                    foreach (var member in state.Members.Order(StringComparer.Ordinal)) json.WriteStringValue(member);
                    json.WriteEndArray();
                }
                state.Request.Write(json, state.Groups.Values.Any(g => g.Peaks.Count >= EndpointBaseline.Minimum));
                json.WriteNumber("requests", state.Requests);
                json.WriteNumber("unlinked", state.Unlinked);
                json.WriteNumber("outsideSample", state.OutsideSample);
                json.WriteStartObject("responses");
                foreach (var (kind, count) in state.Responses) json.WriteNumber(kind, count);
                json.WriteEndObject();
                json.WriteStartObject("statusCodes");
                foreach (var (status, count) in state.StatusCodes) json.WriteNumber(status.ToString(), count);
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
        return buffer.ToArray();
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

    public void Load(string path, bool approve = false, string? expected = null)
    {
        if (!File.Exists(path)) throw new FormatException($"Missing {path}.");
        using var file = File.OpenRead(path);
        if (file.Length > 8_388_608) throw new FormatException("Policy exceeds 8 MiB.");
        var bytes = new byte[(int)file.Length];
        file.ReadExactly(bytes);
        var digest = PolicyDigest = Convert.ToHexString(SHA256.HashData(bytes));
        if (expected != null && !digest.Equals(expected, StringComparison.OrdinalIgnoreCase))
            throw new FormatException("Policy SHA-256 mismatch. Check the reviewed file.");
        using var data = JsonDocument.Parse(bytes, new JsonDocumentOptions { AllowDuplicateProperties = false, MaxDepth = 12 });
        var root = data.RootElement;
        if (!root.TryGetProperty("routes", out var routes))
            throw new FormatException("Run learn again to discover the application's routes.");
        CheckNames(root, "origin", "grouping", "requestsPerSecond", "routes", "untrackedRequests", "probes", "directories", "transitions");
        Paths.Read(root);
        if (root.GetProperty("origin").GetString() != origin || root.GetProperty("grouping").GetString() != grouping)
            throw new FormatException("Origin or grouping differs from the learning run.");
        var rates = root.GetProperty("requestsPerSecond");
        CheckNames(rates, "perIp", "perEndpoint", "global");
        Limits = new RateLimits(Positive(rates, "perIp"), Positive(rates, "perEndpoint"), Positive(rates, "global"));
        var ready = 0;
        foreach (var route in routes.EnumerateObject())
        {
            if (Routes.Count >= Discovery.MaxRoutes) throw new FormatException("Too many routes.");
            CheckNames(route.Value, "request", "members", "requests", "unlinked", "outsideSample", "responses", "statusCodes", "groups", "rate", "pressure", "capacity", "ban", "deferUnseen");
            var state = new RouteState();
            if (route.Value.TryGetProperty("request", out var profile)) state.Request.Read(profile);
            foreach (var response in route.Value.GetProperty("responses").EnumerateObject())
            {
                if (response.Name is not ("page" or "resource" or "json" or "other" or "error" or "forwardingError")
                    || response.Value.GetInt64() <= 0) throw new FormatException("Invalid response inventory.");
                state.KnownKinds.Add(response.Name);
            }
            if (route.Value.TryGetProperty("statusCodes", out var codes))
                foreach (var code in codes.EnumerateObject())
                    if (!int.TryParse(code.Name, out var status) || status is < 100 or > 999 || code.Value.GetInt64() <= 0)
                        throw new FormatException("Invalid response status inventory.");
            if (route.Value.TryGetProperty("ban", out var ban))
            {
                CheckNames(ban, "status", "after", "seconds");
                var rule = new BanRule(Positive(ban, "status"), Positive(ban, "after"), Positive(ban, "seconds"));
                if (rule.Status is < 400 or > 499 || rule.After < 2 || rule.Seconds > 3600)
                    throw new FormatException("Use a 4xx origin status, at least two failures and at most 3600 seconds.");
                state.Ban = rule;
            }
            if (Aliases.ContainsKey(route.Name)) throw new FormatException("Overlapping routes.");
            Routes.Add(route.Name, state);
            if (route.Value.TryGetProperty("members", out var members))
            {
                if (members.GetArrayLength() < 5) throw new FormatException("Too few family members.");
                foreach (var item in members.EnumerateArray())
                {
                    var member = item.GetString();
                    if (member == null || Aliases.Count >= Discovery.MaxRoutes || Discovery.Family(member) != route.Name ||
                        Routes.ContainsKey(member) || !Aliases.TryAdd(member, route.Name))
                        throw new FormatException("Invalid or overlapping route family.");
                }
            }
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
            if (route.Value.TryGetProperty("deferUnseen", out var defer) && defer.GetBoolean())
            {
                if (grouping == "ip" || !route.Name.StartsWith("GET ", StringComparison.Ordinal) ||
                    state.Groups.Count == 0 || !root.TryGetProperty("transitions", out var pairs) || pairs.GetArrayLength() == 0)
                    throw new FormatException("deferUnseen requires a reviewed GET with visit transitions.");
                state.DeferUnseen = true;
            }
            if (state.Request.Block)
            {
                if (state.Groups.Count == 0) throw new FormatException("Request blocking requires a reviewed group.");
                if (route.Value.TryGetProperty("members", out var keys))
                    foreach (var item in keys.EnumerateArray()) _protectedPaths.Add(PathOf(item.GetString()!));
                else _protectedPaths.Add(PathOf(route.Name));
            }
        }
        Sequences.Read(root, grouping, this);
        if (ready == 0 && Paths.Count == 0) throw new FormatException("No reviewed baselines.");
        Console.WriteLine($"{Routes.Count} routes, {ready} active baselines, {Paths.Count} directory profiles.");
        Console.WriteLine($"{path} SHA-256 {digest}");
        if (!approve) return;
        if (File.Exists(Approved))
        {
            if (new FileInfo(Approved).Length > 8_388_608) throw new FormatException("Existing policy too large to back up.");
            var previous = File.ReadAllBytes(Approved);
            if (!bytes.AsSpan().SequenceEqual(previous))
            {
                using var old = JsonDocument.Parse(previous, new JsonDocumentOptions { AllowDuplicateProperties = false, MaxDepth = 12 });
                Compare(old.RootElement, root);
                if (expected == null)
                    throw new FormatException($"Approved policy unchanged. Review the differences, then run reflex-proxy approve {digest}");
            }
            Save(Approved + ".previous", previous);
        }
        Save(Approved, bytes);
    }

    private static string PathOf(string route) => route[(route.IndexOf(' ') + 1)..];

    public int CheckRequest(string? route, RouteState? state, HttpRequest request, string format)
    {
        if (route == null) return 0;
        // Check exact observed operations before treating a new method as a path-level change.
        if (state == null || state.Request.Successes == 0)
        {
            if (HttpMethods.IsOptions(request.Method) || HttpMethods.IsHead(request.Method)) return 0;
            return _protectedPaths.Contains(PathOf(route)) ? 403 : 0;
        }
        if (!state.Request.Block) return 0;
        if (request.ContentLength > state.Request.MaxDeclaredBytes) return 413;
        return state.Request.Formats.Contains(format) ? 0 : 415;
    }

    private static void Compare(JsonElement previous, JsonElement proposal)
    {
        static string Value(JsonElement item, string field) =>
            item.ValueKind == JsonValueKind.Object && item.TryGetProperty(field, out var v) ? v.ToString() : "default";
        static void Change(string label, string before, string after)
        {
            if (before != after) Console.WriteLine($"Review {label}: {before} -> {after}");
        }
        foreach (var field in new[] { "origin", "grouping", "probes" })
            Change(field, Value(previous, field), Value(proposal, field));
        if (Value(previous, "transitions") != Value(proposal, "transitions"))
            Console.WriteLine("Review changed route transitions.");
        if (Value(previous, "directories") != Value(proposal, "directories"))
            Console.WriteLine("Review changed directory profiles and extension blocking settings.");
        foreach (var field in new[] { "perIp", "perEndpoint", "global" })
            Change(field, Value(previous.GetProperty("requestsPerSecond"), field), Value(proposal.GetProperty("requestsPerSecond"), field));
        if (!previous.TryGetProperty("routes", out var oldRoutes))
        {
            Console.WriteLine("Review full migration from a single-route policy.");
            return;
        }
        var next = proposal.GetProperty("routes");
        foreach (var old in oldRoutes.EnumerateObject())
        {
            if (!next.TryGetProperty(old.Name, out var current))
            {
                Console.WriteLine($"Removed route: {old.Name}");
                continue;
            }
            foreach (var field in new[] { "rate", "pressure", "capacity", "ban", "deferUnseen" })
                Change($"{old.Name} {field}", Value(old.Value, field), Value(current, field));
            if (old.Value.TryGetProperty("request", out var prior) && current.TryGetProperty("request", out var later))
            {
                foreach (var field in new[] { "blockVariance", "formats", "maxDeclaredBytes" })
                    Change($"{old.Name} {field}", Value(prior, field), Value(later, field));
            }
            else if (Value(old.Value, "request") != Value(current, "request"))
                Console.WriteLine($"Review {old.Name}: request profile added or removed.");
            if (Value(old.Value, "members") != Value(current, "members"))
                Console.WriteLine($"Review {old.Name}: membership changed.");
            var groups = current.GetProperty("groups");
            var original = old.Value.GetProperty("groups");
            foreach (var group in original.EnumerateObject())
            {
                var after = groups.TryGetProperty(group.Name, out var item) ? Value(item, "usualPeak") : "removed";
                Change($"{old.Name} [{group.Name}] peak", Value(group.Value, "usualPeak"), after);
            }
            foreach (var group in groups.EnumerateObject())
                if (!original.TryGetProperty(group.Name, out _)) Console.WriteLine($"New group: {old.Name} [{group.Name}]");
        }
        foreach (var route in next.EnumerateObject())
            if (!oldRoutes.TryGetProperty(route.Name, out _)) Console.WriteLine($"New route: {route.Name}");
    }

    internal static void CheckNames(JsonElement obj, params string[] names)
    {
        foreach (var property in obj.EnumerateObject())
            if (!names.Contains(property.Name)) throw new FormatException("Unrecognised policy field. Check the proposal.");
    }

    internal static int Positive(JsonElement item, string key) =>
        item.GetProperty(key).GetInt32() is > 0 and var n ? n : throw new FormatException($"{key} must be positive.");
}
