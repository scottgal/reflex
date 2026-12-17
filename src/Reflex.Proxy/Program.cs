using System.Net;
using System.Security.Cryptography;
using System.Text;
using Reflex;
using Yarp.ReverseProxy.Forwarder;

if (args is ["--help"] or ["-h"] or ["help"])
{
    Console.WriteLine("""
        Reflex | GET /api/appointments/{id}
        Run reflex-proxy to learn, or preview an existing policy. Stop with Ctrl+C.
        No traffic is refused unless enforcement is explicitly enabled.

        learn     Collect a fresh sample and save reflex.proposed.json on shutdown.
        observe   Preview the proposal, or the approved policy if there is no proposal.
        approve   Save the reviewed proposal as reflex.json and exit.
        enable    Serve with reflex.json. Stop and restart without arguments to preview.

        http://127.0.0.1:8090 forwards to REFLEX_ORIGIN (default http://127.0.0.1:8080).
        Set REFLEX_VISIT_COOKIE to the app's visit cookie (default booking-visit).
        """);
    return 0;
}
if (args is not ([] or ["learn"] or ["observe"] or ["approve"] or ["enable"]))
{
    Console.Error.WriteLine("Unknown command. Run reflex-proxy --help.");
    return 2;
}

// A cookie links requests only. Trust workflow headers solely behind an explicit local integration.
var trusted = Environment.GetEnvironmentVariable("REFLEX_TRUST_INGRESS") == "1";
var cookieName = Environment.GetEnvironmentVariable("REFLEX_VISIT_COOKIE") ?? "booking-visit";
var origin = Environment.GetEnvironmentVariable("REFLEX_ORIGIN") ?? "http://127.0.0.1:8080";
if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")
    || uri.PathAndQuery != "/" || uri.Fragment != "" || uri.UserInfo != "")
{
    Console.Error.WriteLine("Set REFLEX_ORIGIN to an HTTP(S) origin, e.g. http://127.0.0.1:8080.");
    return 2;
}

var preview = File.Exists(Learning.Proposal) ? Learning.Proposal : Learning.Approved;
var fixture = trusted && args.Length == 0 ? Environment.GetEnvironmentVariable("REFLEX_PEAKS") : null;
var mode = args.FirstOrDefault() ?? (fixture != null ? "fixture" : File.Exists(preview) ? "observe" : "learn");
var limits = new RateLimits();
var learning = mode == "learn" ? new Learning(trusted, limits) : null;
var endpoint = new EndpointReflex();
try
{
    if (mode == "approve")
    {
        Learning.Load(Learning.Proposal, trusted, approve: true);
        Console.WriteLine("Approved reflex.json. Run reflex-proxy enable to enforce it.");
        return 0;
    }
    if (mode is "observe" or "enable")
        (endpoint, limits) = Learning.Load(mode == "observe" ? preview : Learning.Approved, trusted);
    else if (fixture != null)
    {
        foreach (var line in File.ReadLines(fixture))
        {
            var fields = line.Split('|');
            if (fields.Length != 3) throw new FormatException("Expected Workflow|Family|Peak");
            endpoint.LearnConfirmed(new(Enum.Parse<Workflow>(fields[0]),
                Enum.Parse<DeclaredFamily>(fields[1]), int.Parse(fields[2])));
        }
    }
}
catch (Exception ex) when (ex is IOException or FormatException or InvalidOperationException or
    UnauthorizedAccessException or System.Text.Json.JsonException or KeyNotFoundException or ArgumentException or OverflowException)
{
    Console.Error.WriteLine($"Cannot start {mode}. {ex.Message}");
    if (mode == "enable" && File.Exists(Learning.Proposal))
        Console.Error.WriteLine("Preview with reflex-proxy observe, then run reflex-proxy approve if satisfied.");
    else
        Console.Error.WriteLine("Check your policy or collect a new sample with reflex-proxy learn.");
    return 2;
}
var enabled = endpoint.SetEnabled(mode == "enable" || (mode == "fixture" && Environment.GetEnvironmentVariable("REFLEX_ENABLE") == "1"));
Console.WriteLine($"Reflex | http://127.0.0.1:8090 -> {origin} | GET /api/appointments/{{id}}");
Console.WriteLine(trusted ? "Grouping by trusted workflow headers." : $"Linking visits with the {cookieName} cookie.");
Console.WriteLine(mode switch
{
    "learn" => $"Learning. Send traffic through port 8090. Stop with Ctrl+C after {EndpointReflex.Minimum}+ visits per group.",
    "observe" => $"Previewing {preview}. All traffic passes. Stop with Ctrl+C for the impact summary.",
    "enable" => "Enforcing reflex.json. Stop with Ctrl+C and restart without arguments to preview.",
    _ => enabled ? "Fixture enforcement enabled." : "Observing fixture traffic."
});

var rates = new RequestRates(limits);
var hits = new long[4];
Console.WriteLine($"Requests/second: {limits.PerIp} per IP, {limits.Appointments} appointments, {limits.Global} global.");
if (!trusted) Console.WriteLine("Loopback peers share an IP budget. Forwarded IP headers are ignored.");
var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
builder.WebHost.UseKestrelCore();
builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 8090));
builder.Services.AddHttpForwarder();
var app = builder.Build();
var forwarder = app.Services.GetRequiredService<IHttpForwarder>();
using var client = new HttpMessageInvoker(new SocketsHttpHandler
{
    UseProxy = false,
    UseCookies = false,
    AllowAutoRedirect = false,
    AutomaticDecompression = DecompressionMethods.None
});

var gate = new Lock();
var deferred = 0L;
var capacity = 0L;
var unassessed = 0L;
var checkedRequests = 0L;
var abovePeak = 0L;
var visits = new Dictionary<(Workflow?, string?), int>();
var busy = 0;
app.Run(async context =>
{
    var appointment = HttpMethods.IsGet(context.Request.Method) &&
        context.Request.Path.StartsWithSegments("/api/appointments", out var rest) && OneSegment(rest.Value);
    var address = context.Connection.RemoteIpAddress ?? IPAddress.None;
    if (trusted && context.Request.Headers["X-Reflex-Client-IP"] is { Count: 1 } ips &&
        IPAddress.TryParse(ips[0], out var clientIp))
        address = clientIp;
    context.Request.Headers.Remove("X-Reflex-Client-IP");
    var hit = rates.Check(address, appointment);
    if (hit != RateLimitHit.None)
    {
        Interlocked.Increment(ref hits[(int)hit]);
        if (enabled)
        {
            context.Response.StatusCode = hit == RateLimitHit.Ip ? 429 : 503;
            context.Response.Headers.RetryAfter = "1";
            return;
        }
    }

    if (!appointment)
    {
        await ForwardAsync(context);
        return;
    }
    var (workflow, visit) = Identify(context.Request);
    var key = (workflow, visit);
    string? progress;
    ReflexDecision decision;
    lock (gate)
    {
        var active = visit is null ? 0 : visits.GetValueOrDefault(key);
        progress = learning?.Record(workflow, visit, active + 1);
        decision = endpoint.Decide(workflow, DeclaredFamily.Other, visit is null ? null : active, busy >= 8);
        checkedRequests++;
        if (decision.Action == ReflexAction.Unassessed) unassessed++;
        if (decision.Action is ReflexAction.Review or ReflexAction.WouldDefer or ReflexAction.Defer) abovePeak++;

        // Preview and enforcement share precedence. A request can incur at most one refusal.
        var defer = decision.Action is ReflexAction.WouldDefer or ReflexAction.Defer;
        if (hit == RateLimitHit.None)
        {
            if (defer) deferred++;
            else if (busy >= 10) capacity++;
        }
        if (!enabled || (!defer && busy < 10))
        {
            busy++;
            if (visit is not null) visits[key] = active + 1;
        }
        else
        {
            context.Response.StatusCode = defer ? 429 : 503;
            context.Response.Headers.RetryAfter = "1";
            return;
        }
    }

    try
    {
        await ForwardAsync(context);
    }
    finally
    {
        lock (gate)
        {
            busy--;
            if (visit is not null && --visits[key] == 0) visits.Remove(key);
        }
        if (progress is not null) Console.WriteLine(progress);
    }
});
await app.RunAsync();
var sample = rates.Snapshot();
var rateHits = hits[1] + hits[2] + hits[3];
var refused = learning is null ? rateHits + deferred + capacity : rateHits;
var scope = learning is null ? "" : " (rates only during learning)";
Console.WriteLine($"{(enabled ? "Refused" : "Would refuse")} {refused} of {sample.Requests} requests{scope}.");
Console.WriteLine($"Peak arrivals / limit in one second: IP {(sample.IpSampleLimited ? "at least " : "")}{sample.PeakIp}/{limits.PerIp}, appointments {sample.PeakAppointments}/{limits.Appointments}, global {sample.PeakGlobal}/{limits.Global}.");
Console.WriteLine($"{(enabled ? "Actual" : "Preview")} rate limits: {hits[1]} IP (429), {hits[2]} appointments (503), {hits[3]} global (503).");
if (learning is not null)
{
    try { learning.Finish(); }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
        Console.Error.WriteLine($"Could not save {Learning.Proposal} in {Environment.CurrentDirectory}. {ex.Message}");
        return 2;
    }
}
else
{
    Console.WriteLine($"GET /api/appointments/{{id}}: {checkedRequests} requests, {checkedRequests - unassessed} assessed, {abovePeak} above peak.");
    Console.WriteLine($"{(enabled ? "Actual" : "Preview")} concurrency limits: 429: {deferred}, 503: {capacity}.");
    if (checkedRequests == unassessed)
        Console.WriteLine("No assessed lookups. Check the appointment route and visit grouping before enabling.");
    else if (mode == "observe" && preview == Learning.Proposal)
        Console.WriteLine("If the impact is acceptable, run reflex-proxy approve, then reflex-proxy enable.");
}
return 0;

// The booking route accepts one non-empty ID and an optional trailing slash.
static bool OneSegment(string? remainder)
{
    var id = remainder.AsSpan();
    if (id.Length < 2) return false;
    id = id[1..];
    if (id[^1] == '/') id = id[..^1];
    return !id.IsEmpty && !id.Contains('/');
}

async Task ForwardAsync(HttpContext context)
{
    context.Request.Headers.Remove("X-Reflex-Visit");
    context.Request.Headers.Remove("X-Reflex-Workflow");
    await forwarder.SendAsync(context, origin, client);
}

(Workflow?, string?) Identify(HttpRequest request)
{
    if (!trusted)
    {
        if (!request.Cookies.TryGetValue(cookieName, out var cookie) || cookie.Length is 0 or > 1024)
            return (null, null);
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(cookie));
        return (Workflow.Unclassified, Convert.ToHexString(digest));
    }

    var visit = request.Headers["X-Reflex-Visit"] is { Count: 1 } values && values[0] is { Length: > 0 and <= 128 } id
        ? id : null;
    Workflow? workflow = request.Headers["X-Reflex-Workflow"].ToString() switch
    {
        "customer" => Workflow.Customer,
        "dashboard" => Workflow.Dashboard,
        _ => null
    };
    return (workflow, visit);
}
