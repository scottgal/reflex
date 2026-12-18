using System.Security.Cryptography;
using System.Text;
using Reflex;

internal static class Discovery
{
    public const int MaxRoutes = 512;
    public const int MaxGroups = 8;

    // Preserve case. The origin may treat /Files and /files differently.
    public static string? Route(HttpRequest request, bool keepExtension)
    {
        var path = request.Path.Value ?? "/";
        if (request.Method.Length > 16 || path.Length > 512 || path.Contains("//")) return null;
        var parts = path.TrimEnd('/').Split('/');
        if (parts.Length > 17) return null;
        for (var i = 1; i < parts.Length; i++)
        {
            var part = parts[i];
            if (part.All(char.IsAsciiDigit) || Guid.TryParseExact(part, "D", out _) ||
                (part.Length is 24 or 32 or 40 or 64 && part.All(char.IsAsciiHexDigit)))
                parts[i] = "{id}";
            else if (part.Length > 64 || part.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.')))
                parts[i] = "~" + Digest(part)[..16] + (keepExtension && i == parts.Length - 1 ? PathRules.Extension(part) : "");
        }
        return request.Method + " " + (parts.Length == 1 ? "/" : string.Join('/', parts));
    }

    // Propose only a varying final segment below a shared directory.
    // Actual membership always comes from observed requests.
    public static string? Family(string route)
    {
        if (!route.StartsWith("GET /", StringComparison.Ordinal)) return null;
        var start = route.LastIndexOf('/') + 1;
        if (start <= 5) return null;
        var leaf = route[start..];
        if (leaf.Contains('-') && leaf.All(c => c == '-' || char.IsAsciiLetterOrDigit(c)) &&
            char.IsAsciiLetter(leaf[0]) && char.IsAsciiLetterOrDigit(leaf[^1]))
            return route[..start] + "{slug}";

        var extension = leaf.LastIndexOf('.');
        if (extension <= 0) return null;
        var dot = leaf.LastIndexOf('.', extension - 1);
        if (dot < 1 || extension - dot - 1 is < 8 or > 32 ||
            !leaf[(dot + 1)..extension].All(char.IsAsciiHexDigit)) return null;
        return route[..(start + dot + 1)] + "{hash}" + leaf[extension..];
    }

    public static string Digest(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    public static string Kind(HttpResponse response)
    {
        if (response.StatusCode >= 400) return "error";
        if (response.StatusCode is < 200 or >= 300) return "other";
        var type = response.ContentType?.Split(';', 2)[0].Trim().ToLowerInvariant() ?? "";
        if (type == "text/html" || type == "application/xhtml+xml") return "page";
        if (type == "application/json" || type.EndsWith("+json", StringComparison.Ordinal)) return "json";
        if (type is "text/css" or "text/javascript" or "application/javascript" or "application/wasm" ||
            type.Split('/', 2)[0] is "image" or "video" or "audio" or "font") return "resource";
        return "other";
    }
}

internal sealed class RouteState
{
    public HashSet<string>? Members;
    public HashSet<string> KnownKinds { get; } = new();
    public readonly RequestProfile Request = new();
    public int Busy;
    public long Requests, Assessed, Above, Refused, Unlinked, OutsideSample;
    public Dictionary<string, long> Responses { get; } = new();
    public Dictionary<string, GroupState> Groups { get; } = new();
    public int? Rate;
    public bool DeferUnseen;
    public BanRule? Ban;
    public readonly Dictionary<int, long> StatusCodes = new();

    public void RecordStatus(int status) => StatusCodes[status] = StatusCodes.GetValueOrDefault(status) + 1;
    public int Pressure = 8, Capacity = 10;

    public GroupState? Group(string name, bool learn)
    {
        if (!Groups.TryGetValue(name, out var group) && learn && Groups.Count < Discovery.MaxGroups)
            Groups.Add(name, group = new GroupState());
        return group;
    }

    public Observation Begin(GroupState? group, string? key, bool burst)
    {
        Busy++;
        if (group == null)
        {
            Unlinked++;
            return default;
        }
        var active = group.Count(key!);
        group.Enter(key!, active, burst);
        return new(group, key);
    }

    public void End(Observation entry, string kind, bool success, bool learn)
    {
        Busy--;
        if (entry.Group != null) OutsideSample += entry.Group.Leave(entry.Key!, success, learn);
        Responses[kind] = Responses.GetValueOrDefault(kind) + 1;
    }
}

internal readonly record struct Observation(GroupState? Group, string? Key);

internal sealed class GroupState
{
    public int? Limit;
    public readonly Dictionary<string, int> Peaks = new();
    public BurstBaseline? Recent;
    public bool DriftReported;
    private readonly Dictionary<string, Burst> _active = new();

    private sealed class Burst(string sample)
    {
        public readonly string Sample = sample;
        public int Active, Peak, Requests;
        public bool Failed;
    }

    public int Count(string key) => _active.TryGetValue(key, out var current) ? current.Active : 0;

    public void Enter(string key, int active, bool burst)
    {
        if (!_active.TryGetValue(key, out var current))
            _active[key] = current = new Burst(burst ? Guid.NewGuid().ToString("N") : key);
        current.Active = active + 1;
        current.Peak = Math.Max(current.Peak, current.Active);
        current.Requests++;
    }

    private bool Record(string sample, int concurrency)
    {
        if (Peaks.TryGetValue(sample, out var peak)) Peaks[sample] = Math.Max(peak, concurrency);
        else if (Peaks.Count < EndpointBaseline.Window) Peaks.Add(sample, concurrency);
        else return false;
        return true;
    }

    public int Leave(string key, bool success, bool learn)
    {
        var current = _active[key];
        current.Failed |= !success;
        if (--current.Active != 0) return 0;
        _active.Remove(key);
        // A partial success cannot vouch for the final peak of the burst.
        if (current.Failed) return 0;
        (Recent ??= new BurstBaseline()).Record(current.Peak);
        return learn && !Record(current.Sample, current.Peak) ? current.Requests : 0;
    }
}
