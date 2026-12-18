using System.Text.Json;
using Reflex;

internal sealed record ProbeRule(int After, int Seconds, bool WordPress);
internal sealed record DirectoryProfile(Dictionary<string, long> Extensions, bool Block);

internal sealed class PathRules
{
    private readonly Dictionary<string, DirectoryProfile> _directories = new();
    public ProbeRule? Probes { get; private set; }
    public bool KeepExtension { get; private set; } = true;
    public int Count => _directories.Count;

    // Check the actual path even when the route inventory is full or skips this path.
    public bool IsProbe(string path)
    {
        if (Probes == null) return false;
        var parts = path.Replace("%2F", "/", StringComparison.OrdinalIgnoreCase).Replace('\\', '/').AsSpan();
        foreach (var range in parts.Split('/'))
        {
            var segment = parts[range];
            if (segment.Equals(".git", StringComparison.OrdinalIgnoreCase) ||
                segment.Equals(".env", StringComparison.OrdinalIgnoreCase) ||
                segment.StartsWith(".env.", StringComparison.OrdinalIgnoreCase) ||
                Probes.WordPress && segment.StartsWith("wp-", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    public static string Extension(string leaf)
    {
        var dot = leaf.LastIndexOf('.');
        if (dot <= 0 || leaf.Length - dot is < 2 or > 13) return "";
        var suffix = leaf[(dot + 1)..];
        return suffix.All(char.IsAsciiLetterOrDigit) && suffix.Any(char.IsAsciiLetter)
            ? "." + suffix.ToLowerInvariant() : "";
    }

    private static (string Parent, string Type) Shape(string route)
    {
        var start = route.LastIndexOf('/') + 1;
        var suffix = Extension(route[start..]);
        return (route[..start], suffix == "" ? "(none)" : suffix);
    }

    // Build from checkpointed, ungrouped observations so a family never votes twice.
    public void Learn(Dictionary<string, RouteState> routes)
    {
        Probes = new(1, 300, false);
        foreach (var (route, state) in routes)
        {
            if (state.Request.Successes == 0 || route.EndsWith('/') || IsProbe(route)) continue;
            var (parent, type) = Shape(route);
            if (!_directories.TryGetValue(parent, out var profile))
                _directories[parent] = profile = new(new(), false);
            profile.Extensions[type] = profile.Extensions.GetValueOrDefault(type) + state.Request.Successes;
        }
        foreach (var (parent, profile) in _directories)
            if (profile.Extensions.Values.Sum() < EndpointBaseline.Minimum || profile.Extensions.Keys.All(k => k == "(none)"))
                _directories.Remove(parent);
    }

    public bool Unusual(string route, out bool block)
    {
        block = false;
        if (_directories.Count == 0 || route.EndsWith('/')) return false;
        var (parent, type) = Shape(route);
        if (!_directories.TryGetValue(parent, out var profile) || profile.Extensions.ContainsKey(type)) return false;
        block = profile.Block;
        return true;
    }

    public void Write(Utf8JsonWriter json)
    {
        if (Probes is { } rule)
        {
            json.WriteStartObject("probes");
            json.WriteNumber("after", rule.After);
            json.WriteNumber("seconds", rule.Seconds);
            json.WriteBoolean("wordpress", rule.WordPress);
            json.WriteEndObject();
        }
        json.WriteStartObject("directories");
        foreach (var (parent, profile) in _directories)
        {
            json.WriteStartObject(parent);
            json.WriteBoolean("block", profile.Block);
            json.WriteStartObject("extensions");
            foreach (var (type, count) in profile.Extensions) json.WriteNumber(type, count);
            json.WriteEndObject();
            json.WriteEndObject();
        }
        json.WriteEndObject();
    }

    public void Read(JsonElement root)
    {
        if (root.TryGetProperty("probes", out var probes))
        {
            Learning.CheckNames(probes, "after", "seconds", "wordpress");
            Probes = new(Learning.Positive(probes, "after"), Learning.Positive(probes, "seconds"),
                probes.GetProperty("wordpress").GetBoolean());
            if (Probes.Seconds > 3600) throw new FormatException("Probe blocks cannot exceed 3600 seconds.");
        }
        // Older policies used the hash alone for unusual filenames.
        KeepExtension = root.TryGetProperty("directories", out var dirs);
        if (!KeepExtension) return;
        var entries = 0;
        foreach (var dir in dirs.EnumerateObject())
        {
            Learning.CheckNames(dir.Value, "block", "extensions");
            var counts = new Dictionary<string, long>();
            foreach (var ext in dir.Value.GetProperty("extensions").EnumerateObject())
            {
                if (++entries > Discovery.MaxRoutes || ext.Value.GetInt64() < 1 ||
                    ext.Name != "(none)" && (ext.Name.Length < 2 || Extension("x" + ext.Name) != ext.Name))
                    throw new FormatException("Invalid extension profile.");
                counts.Add(ext.Name, ext.Value.GetInt64());
            }
            if (!dir.Name.EndsWith('/') || counts.Values.Sum() < EndpointBaseline.Minimum)
                throw new FormatException("Invalid directory profile or insufficient observations.");
            _directories.Add(dir.Name, new(counts, dir.Value.GetProperty("block").GetBoolean()));
        }
    }
}
