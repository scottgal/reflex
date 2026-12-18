using System.Net;
using Reflex;
using Yarp.ReverseProxy.Forwarder;

if (args is ["--help"] or ["-h"] or ["help"])
{
    Console.WriteLine("""
        Reflex | Behavioural WAF. Discover your routes and preview firewall decisions.
        Run reflex-proxy to learn, or preview an existing policy. Stop with Ctrl+C.

        learn     Discover routes and collect concurrency samples.
        observe   Preview the proposal or fall back to the approved policy.
        approve   Save the proposal. Replacing a different policy requires its proposed SHA-256.
        Set REFLEX_LOCKDOWN to the approved SHA-256 to require that exact policy with enable.
        enable    Enforce reflex.json. Restart without arguments to preview.

        http://127.0.0.1:8090 forwards to REFLEX_ORIGIN (default http://127.0.0.1:8080).
        Default grouping uses client IP. REFLEX_VISIT_COOKIE selects a visit cookie.
        """);
    return 0;
}
if (args is not ([] or ["learn"] or ["observe"] or ["approve"] or ["approve", _] or ["enable"]))
{
    Console.Error.WriteLine("Unknown command. Run reflex-proxy --help.");
    return 2;
}

var trusted = Environment.GetEnvironmentVariable("REFLEX_TRUST_INGRESS") == "1";
var cookie = Environment.GetEnvironmentVariable("REFLEX_VISIT_COOKIE");
var origin = Environment.GetEnvironmentVariable("REFLEX_ORIGIN") ?? "http://127.0.0.1:8080";
if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")
    || uri.PathAndQuery != "/" || uri.Fragment != "" || uri.UserInfo != "" || uri.IsLoopback && uri.Port == 8090)
{
    Console.Error.WriteLine("Set REFLEX_ORIGIN to an HTTP(S) origin other than the proxy itself.");
    return 2;
}
origin = uri.GetLeftPart(UriPartial.Authority);
var byIp = !trusted && string.IsNullOrWhiteSpace(cookie);
var grouping = trusted ? "ingress" : byIp ? "ip" : "cookie:" + cookie;
var preview = File.Exists(Learning.Proposal) ? Learning.Proposal : Learning.Approved;
var mode = args.FirstOrDefault() ?? (File.Exists(preview) ? "observe" : "learn");
var pin = Environment.GetEnvironmentVariable("REFLEX_LOCKDOWN");
if (pin is not null && (mode != "enable" || pin.Length != 64 || !pin.All(char.IsAsciiHexDigit)))
{
    Console.Error.WriteLine("Lockdown requires reflex-proxy enable and REFLEX_LOCKDOWN set to the approved SHA-256.");
    return 2;
}
var policy = new Learning(origin, grouping);
var learning = mode == "learn";
var enabled = mode == "enable";
try
{
    if (!learning) policy.Load(enabled ? Learning.Approved : mode == "approve" ? Learning.Proposal : preview, mode == "approve", pin ?? args.ElementAtOrDefault(1));
    if (mode == "approve")
    {
        Console.WriteLine("Approved reflex.json. Run reflex-proxy enable to enforce it.");
        return 0;
    }
}
catch (Exception ex) when (ex is IOException or FormatException or InvalidOperationException or
    UnauthorizedAccessException or System.Text.Json.JsonException or KeyNotFoundException or ArgumentException or OverflowException)
{
    Console.Error.WriteLine($"Cannot start {mode}. {ex.Message}");
    if (pin is null && mode != "approve") Console.Error.WriteLine("Check the policy or run reflex-proxy learn.");
    return 2;
}

var limits = policy.Limits;
var rates = new RequestRates(limits);
var hits = new long[4];
Console.WriteLine($"Reflex | http://127.0.0.1:8090 -> {origin} | grouping: {grouping}");
Console.WriteLine(mode switch
{
    "learn" => $"Learning. Use your app through port 8090. Stop with Ctrl+C to see the inventory. Need {EndpointBaseline.Minimum} samples per group.",
    "observe" => $"Previewing {preview}. Stop with Ctrl+C for the impact summary.",
    _ when pin != null => "Lockdown. Enforcing the pinned policy. Drift reports remain active.",
    _ => "Enforcing reflex.json. Stop and restart without arguments to preview."
});
Console.WriteLine($"Requests/second: {limits.PerIp} per IP, {limits.PerEndpoint} per endpoint by default, {limits.Global} global.");
if (!trusted) Console.WriteLine("Loopback peers share an IP budget. Forwarded IP headers are ignored.");
if (learning) Console.WriteLine("Route names are saved locally. Use synthetic traffic if paths contain private data.");
var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
builder.WebHost.UseKestrelCore();
builder.WebHost.ConfigureKestrel(options =>
{
    options.Listen(IPAddress.Loopback, 8090);
    options.AddServerHeader = false;
    options.Limits.MaxConcurrentConnections = 256;
    options.Limits.MaxConcurrentUpgradedConnections = 0;
});
builder.Services.AddHttpForwarder();
var app = builder.Build();
var forwarder = app.Services.GetRequiredService<IHttpForwarder>();
using var client = new HttpMessageInvoker(new SocketsHttpHandler
{
    UseProxy = false, UseCookies = false, AllowAutoRedirect = false,
    AutomaticDecompression = DecompressionMethods.None,
    ConnectTimeout = TimeSpan.FromSeconds(5),
    PooledConnectionLifetime = TimeSpan.FromMinutes(5)
});
var config = new ForwarderRequestConfig { ActivityTimeout = TimeSpan.FromSeconds(60) };
var gate = new Lock();
var newRoutes = new Dictionary<string, long>();
var notices = 0;
var examples = new Dictionary<(string Route, int Status), string>();
long deferred = 0, capacity = 0, failures = 0, methods = 0, sizes = 0, formats = 0, extreme = 0;
app.Run(async context =>
{
    var request = context.Request;
    if (request.Host.Host != "127.0.0.1" && !string.Equals(request.Host.Host, "localhost", StringComparison.OrdinalIgnoreCase) || HttpMethods.IsConnect(request.Method) ||
        request.Headers.ContainsKey("Upgrade"))
    {
        context.Response.StatusCode = 400;
        return;
    }
    var route = Discovery.Route(request);
    if (!learning && route != null) route = policy.Aliases.GetValueOrDefault(route, route);
    var address = context.Connection.RemoteIpAddress ?? IPAddress.None;
    if (trusted && request.Headers["X-Reflex-Client-IP"] is { Count: 1 } ips && IPAddress.TryParse(ips[0], out var ip))
        address = ip;
    RouteState? state = null;
    lock (gate)
    {
        if (route != null && !policy.Routes.TryGetValue(route, out state) && learning && policy.Routes.Count < Discovery.MaxRoutes)
            policy.Routes.Add(route, state = new RouteState());
        if (state is null)
        {
            policy.Skipped++;
            if (!learning && route != null && (newRoutes.TryGetValue(route, out var n) || newRoutes.Count < 64))
                newRoutes[route] = n + 1;
        }
        else state.Requests++;
    }
    var hit = rates.Check(address, route, state?.Rate);
    if (hit != RateLimitHit.None)
    {
        Interlocked.Increment(ref hits[(int)hit]);
        if (enabled)
        {
            Refuse(context, hit == RateLimitHit.Ip);
            return;
        }
    }

    var format = RequestProfile.Format(request);
    var declaredBytes = request.ContentLength;
    var rejection = learning || hit != RateLimitHit.None ? 0 : policy.CheckRequest(route, state, request, format);
    if (rejection != 0)
    {
        lock (gate)
        {
            if (examples.Count < 10 && !examples.ContainsKey((route!, rejection)))
                examples[(route!, rejection)] = rejection switch
                {
                    403 => "method outside the reviewed operations",
                    413 => $"declared {declaredBytes} bytes, limit {state!.Request.MaxDeclaredBytes}",
                    _ => $"format {format}, expected {string.Join(", ", state!.Request.Formats)}"
                };
        }
        if (rejection == 403) Interlocked.Increment(ref methods);
        else if (rejection == 413) Interlocked.Increment(ref sizes);
        else Interlocked.Increment(ref formats);
        if (enabled)
        {
            context.Response.StatusCode = rejection;
            return;
        }
    }

    Observation entry = default, sibling = default;
    RouteState? family = null;
    var forwarded = false;
    var label = "";
    if (state != null)
    {
        var identity = Identify(request, address);
        var key = identity.Key;
        label = identity.Group;
        lock (gate)
        {
            var group = key == null ? null : state.Group(identity.Group, learning);
            var active = group?.Count(key!) ?? 0;
            var above = group?.Limit is int peak && active >= peak;
            if (group?.Limit != null) state.Assessed++;
            if (above) state.Above++;
            var defer = above && state.Busy >= state.Pressure;
            var farAbove = state.Request.Block && group?.Limit is int limit && active + 1L > 4L * limit;
            if (hit == RateLimitHit.None && rejection == 0 && farAbove)
            {
                extreme++;
                if (examples.Count < 10 && !examples.ContainsKey((route!, 429)))
                    examples[(route!, 429)] = $"concurrent {active + 1}, limit {4L * group!.Limit} for {label}";
                state.Refused++;
                if (enabled)
                {
                    Refuse(context, true);
                    return;
                }
            }
            else if (hit == RateLimitHit.None && rejection == 0 && !learning && state.Groups.Count > 0 && (defer || state.Busy >= state.Capacity))
            {
                if (defer) deferred++;
                else capacity++;
                state.Refused++;
                if (enabled)
                {
                    Refuse(context, defer);
                    return;
                }
            }
            entry = state.Begin(group, key, learning && byIp);
            if (learning && policy.Candidate(route!) is { } candidate)
            {
                family = candidate;
                sibling = family.Begin(key == null ? null : family.Group(identity.Group, true), key, byIp);
            }
        }
    }
    try
    {
        var headers = request.Headers;
        foreach (var name in headers.Keys.Where(IsForwardingHeader).ToArray()) headers.Remove(name);
        request.Host = new HostString(uri.Authority);
        var error = await forwarder.SendAsync(context, origin, client, config, HttpTransformer.Empty);
        forwarded = error == ForwarderError.None;
        if (!forwarded) Interlocked.Increment(ref failures);
    }
    finally
    {
        if (state != null)
        {
            string? notice = null;
            var kind = forwarded ? Discovery.Kind(context.Response) : "forwardingError";
            lock (gate)
            {
                var success = forwarded && context.Response.StatusCode is >= 200 and < 300;
                if (learning && success)
                {
                    state.Request.Record(format, declaredBytes);
                    family?.Request.Record(format, declaredBytes);
                }
                state.End(entry, kind, success, learning);
                family?.End(sibling, kind, success, learning);
                if (notices < 10 && entry.Group is { DriftReported: false, Limit: int limit, Recent: { } live } observed &&
                    live.UsualPeak is int recent && (recent != limit || recent == BurstBaseline.Overflow))
                {
                    notices++;
                    observed.DriftReported = true;
                    notice = $"Review {route} [{label}]: policy peak {limit}, recent burst p95 {recent}{(recent == BurstBaseline.Overflow ? "+" : "")}. Policy unchanged.";
                }
            }
            if (notice != null) Console.WriteLine(notice);
        }
    }
});
await app.RunAsync();
var sample = rates.Snapshot();
var refused = hits[1] + hits[2] + hits[3] + deferred + capacity + methods + sizes + formats + extreme;
Console.WriteLine($"{(enabled ? "Refused" : "Would refuse")} {refused} of {sample.Requests} requests{(learning ? " (rates only during learning)" : "")}.");
Console.WriteLine($"Peak arrivals in one second: IP {(sample.IpSampleLimited ? "at least " : "")}{sample.PeakIp}/{limits.PerIp}, busiest endpoint {sample.PeakEndpoint}, global {sample.PeakGlobal}/{limits.Global}.");
Console.WriteLine($"{(enabled ? "Actual" : "Preview")} rate limits: {hits[1]} IP (429), {hits[2]} endpoint (503), {hits[3]} global (503). Forwarding errors: {failures}.");
if (!learning)
    Console.WriteLine($"{(enabled ? "Blocked" : "Would block")} for variance: {methods} method (403), {sizes} size (413), {formats} format (415), {extreme} over 4x peak (429).");
foreach (var ((route, status), reason) in examples)
    Console.WriteLine($"{status} {route}: {reason}.");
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
if (learning)
{
    try { policy.Finish(); }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
        Console.Error.WriteLine($"Could not save discovery. {ex.Message}");
        return 2;
    }
}
else
{
    Console.WriteLine($"{(enabled ? "Actual" : "Preview")} concurrency limits: 429: {deferred}, 503: {capacity}. Outside inventory: {policy.Skipped}.");
    foreach (var (name, state) in policy.Routes.Where(r => r.Value.Requests > 0).OrderByDescending(r => r.Value.Refused).Take(10))
        Console.WriteLine($"{name}: {state.Requests} requests, {state.Assessed} assessed, {state.Above} above peak, {state.Refused} concurrency refusals.");
    if (!enabled && policy.Routes.Values.All(x => x.Assessed == 0))
        Console.WriteLine("No assessed traffic. Check grouping and route coverage before enabling.");
    else if (!enabled && preview == Learning.Proposal)
        Console.WriteLine("If the impact is acceptable, run reflex-proxy approve, then reflex-proxy enable.");
}
return 0;

static bool IsForwardingHeader(string name) => name.Equals("Forwarded", StringComparison.OrdinalIgnoreCase)
    || name.StartsWith("X-Forwarded-", StringComparison.OrdinalIgnoreCase)
    || name.StartsWith("X-Reflex-", StringComparison.OrdinalIgnoreCase)
    || name.Equals("X-Real-IP", StringComparison.OrdinalIgnoreCase);

static void Refuse(HttpContext context, bool perClient)
{
    context.Response.StatusCode = perClient ? 429 : 503;
    context.Response.Headers.RetryAfter = "1";
}

(string Group, string? Key) Identify(HttpRequest request, IPAddress address)
{
    if (byIp) return ("all", address.ToString());
    if (!trusted)
        return ("all", request.Cookies.TryGetValue(cookie!, out var value) && value.Length is > 0 and <= 1024
            ? Discovery.Digest(value) : null);
    var label = request.Headers["X-Reflex-Workflow"].ToString();
    if (label.Length is 0 or > 48 || !label.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
        return ("", null);
    return (label, request.Headers["X-Reflex-Visit"] is { Count: 1 } values && values[0] is { Length: > 0 and <= 128 } id
        ? Discovery.Digest(id) : null);
}
