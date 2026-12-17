using System.Net;
using Reflex;
using Yarp.ReverseProxy.Forwarder;

// One trusted local ingress, one fixed origin, one protected booking route.
var origin = Environment.GetEnvironmentVariable("REFLEX_ORIGIN") ?? "http://127.0.0.1:8080";
if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")
    || uri.PathAndQuery != "/" || uri.Fragment != "" || uri.UserInfo != "")
    throw new ArgumentException("REFLEX_ORIGIN must be an HTTP(S) origin without a path or credentials.");

if (args is not ([] or ["learn"] or ["observe"] or ["enable"]))
{
    Console.Error.WriteLine("Usage: reflex-proxy learn | observe | enable");
    return 2;
}
var mode = args.FirstOrDefault();
var learning = mode == "learn" ? new Learning() : null;
var endpoint = new EndpointReflex();
try
{
    if (mode is "observe" or "enable")
        endpoint = Learning.Load(mode == "observe" ? Learning.Proposal : Learning.Approved);
    else if (mode is null && Environment.GetEnvironmentVariable("REFLEX_PEAKS") is { } path)
    {
        foreach (var line in File.ReadLines(path))
        {
            var fields = line.Split('|');
            if (fields.Length != 3) throw new FormatException("Expected Workflow|Family|Peak");
            endpoint.LearnConfirmed(new(Enum.Parse<Workflow>(fields[0]),
                Enum.Parse<DeclaredFamily>(fields[1]), int.Parse(fields[2])));
        }
    }
}
catch (Exception ex) when (ex is IOException or FormatException or InvalidOperationException or
    UnauthorizedAccessException or System.Text.Json.JsonException or KeyNotFoundException)
{
    Console.Error.WriteLine($"Cannot load policy: {ex.Message} Run learn first. Enable requires a reviewed reflex.json.");
    return 2;
}
var enabled = endpoint.SetEnabled(mode == "enable" || (mode is null && Environment.GetEnvironmentVariable("REFLEX_ENABLE") == "1"));
Console.WriteLine(learning is not null ? "Learning. Stop with Ctrl+C to save the proposal." :
    enabled ? "Reflex enabled" : "Reflex observing");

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
var previews = 0;
var unassessed = 0;
var checkedRequests = 0;
var visits = new Dictionary<(Workflow?, string?), int>();
var busy = 0;
app.Run(async context =>
{
    if (!HttpMethods.IsGet(context.Request.Method) ||
        !context.Request.Path.StartsWithSegments("/api/appointments", out var rest) ||
        !OneSegment(rest.Value))
    {
        await ForwardAsync(context);
        return;
    }
    var headers = context.Request.Headers;
    var visit = headers["X-Reflex-Visit"] is { Count: 1 } values && values[0] is { Length: > 0 and <= 128 } id
        ? id : null;
    Workflow? workflow = headers["X-Reflex-Workflow"].ToString() switch
    {
        "customer" => Workflow.Customer,
        "dashboard" => Workflow.Dashboard,
        _ => null
    };

    var key = (workflow, visit);
    string? progress;
    ReflexDecision decision;
    lock (gate)
    {
        var active = visit is null ? 0 : visits.GetValueOrDefault(key);
        progress = learning?.Record(workflow, visit, active + 1);
        decision = endpoint.Decide(workflow, DeclaredFamily.Other, visit is null ? null : active, busy >= 8);
        checkedRequests++;
        if (decision.Action == ReflexAction.WouldDefer) previews++;
        if (decision.Action == ReflexAction.Unassessed) unassessed++;
        if (!enabled || (decision.Action != ReflexAction.Defer && busy < 10))
        {
            busy++;
            if (visit is not null) visits[key] = active + 1;
        }
        else
        {
            context.Response.StatusCode = decision.Action == ReflexAction.Defer ? 429 : 503;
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
if (learning is not null) learning.Finish();
else if (!enabled)
    Console.WriteLine($"Observed {checkedRequests} lookups. Would defer {previews}. Unassessed {unassessed}.");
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
