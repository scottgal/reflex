using System.Net;
using Reflex;
using Yarp.ReverseProxy.Forwarder;

if (args is ["--help"] or ["-h"] or ["help"])
{
    Console.WriteLine("""
        Reflex | Behavioural WAF. Discover your routes and preview firewall decisions.
        Run reflex-proxy to learn, or preview an existing policy. Stop with Ctrl+C.

        learn     Resume discovery from reflex.db. Use learn --fresh to reset learning.
        Set REFLEX_STATE_DIR for a separate writable state directory.
        observe   Preview the proposal or fall back to the approved policy.
        approve   Save the proposal. Replacing a different policy requires its proposed SHA-256.
        Set REFLEX_LOCKDOWN to the approved SHA-256 to require that exact policy with enable.
        enable    Enforce reflex.json. Restart without arguments to preview.

        http://127.0.0.1:8090 forwards to REFLEX_ORIGIN (default http://127.0.0.1:8080).
        Default grouping uses client IP. REFLEX_VISIT_COOKIE selects a visit cookie.
        """);
    return 0;
}
if (args is not ([] or ["learn"] or ["learn", "--fresh"] or ["observe"] or ["approve"] or ["approve", _] or ["enable"]))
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
using var store = new StateStore(origin, grouping, mode, policy.PolicyDigest);
try { store.Open(policy, args is ["learn", "--fresh"]); }
catch (Exception ex)
{
    Console.Error.WriteLine($"Cannot open Reflex state. Check REFLEX_STATE_DIR and SQLite. {ex.Message}");
    return 2;
}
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
var firewall = new Firewall(policy, learning, enabled, trusted, byIp, cookie, uri, origin, forwarder, client);
app.Run(firewall.HandleAsync);
await app.StartAsync();
var shutdown = app.WaitForShutdownAsync();
using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
while (!shutdown.IsCompleted)
{
    var tick = timer.WaitForNextTickAsync().AsTask();
    if (await Task.WhenAny(shutdown, tick) == shutdown) break;
    try { firewall.Save(store); }
    catch (Exception ex) when (ex is IOException or Microsoft.Data.Sqlite.SqliteException)
    {
        Console.Error.WriteLine($"Checkpoint failed. Will retry. {ex.Message}");
    }
}
await shutdown;
try
{
    firewall.Save(store);
    firewall.Report(preview);
    if (learning) policy.Finish();
}
catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
{
    Console.Error.WriteLine($"Could not save Reflex state. {ex.Message}");
    return 2;
}
return 0;
