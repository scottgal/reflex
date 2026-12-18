using System.Net;
using Reflex;
using Yarp.ReverseProxy.Forwarder;

internal sealed partial class Firewall(Learning policy, bool learning, bool enabled, bool trusted, bool byIp,
    string? cookie, Uri uri, string origin, IHttpForwarder forwarder, HttpMessageInvoker client)
{
    private readonly RequestRates rates = new(policy.Limits);
    private readonly long[] hits = new long[4];
    private readonly ForwarderRequestConfig config = new() { ActivityTimeout = TimeSpan.FromSeconds(60) };
    private readonly Lock gate = new();
    private readonly Dictionary<string, long> newRoutes = new();
    private int notices;
    private readonly Dictionary<(string Route, int Status), string> examples = new();
    private long probes, extensionBlocks, unseenDeferred;
    private long banned, untrackedFailures, deferred, capacity, failures, methods, sizes, formats, extreme;

    private long Refusals => probes + extensionBlocks + banned + hits[1] + hits[2] + hits[3] + deferred + capacity + methods + sizes + formats + extreme;

    private long completions;
    private (long Requests, long Completions, long Refusals) saved;

    public void Save(StateStore store)
    {
        var requests = rates.Snapshot().Requests;
        Checkpoint snapshot;
        (long Requests, long Completions, long Refusals) current;
        lock (gate)
        {
            current = (requests, completions, Refusals);
            if (current == saved) return;
            snapshot = Checkpoint.Capture(policy, learning);
        }
        store.Save(snapshot, requests, current.Refusals);
        saved = current;
    }

    public async Task HandleAsync(HttpContext context)
    {
        var request = context.Request;
        if (request.Host.Host != "127.0.0.1" && !string.Equals(request.Host.Host, "localhost", StringComparison.OrdinalIgnoreCase) || HttpMethods.IsConnect(request.Method) ||
            request.Headers.ContainsKey("Upgrade"))
        {
            context.Response.StatusCode = 400;
            return;
        }
        var normalized = Discovery.Route(request, policy.Paths.KeepExtension);
        var route = normalized;
        if (!learning && route != null) route = policy.Aliases.GetValueOrDefault(route, route);
        var address = context.Connection.RemoteIpAddress ?? IPAddress.None;
        var identified = !trusted;
        if (trusted && request.Headers["X-Reflex-Client-IP"] is { Count: 1 } ips && IPAddress.TryParse(ips[0], out var ip))
        {
            address = ip;
            identified = true;
        }
        var identity = Identify(request, address);
        Transitions.Step? step = null;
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
            if (!byIp) step = policy.Sequences.Begin(identity.Key, identity.Group, state != null, learning);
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

        var pathDenied = false;
        string? failureKey = null;
        if (!learning && hit == RateLimitHit.None)
        {
            var probe = policy.Paths.IsProbe(request.Path.Value ?? "/");
            var checkSite = identified && policy.Paths.Probes != null;
            if (identified && state?.Ban != null) failureKey = policy.Failures.Key(route!, address);
            var retry = 0;
            lock (gate)
            {
                var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                var siteKey = checkSite && (probe || policy.Failures.HasEntries) ? policy.Failures.Key("", address) : null;
                if (siteKey != null) retry = policy.Failures.RetryAfter(siteKey, now);
                if (retry == 0 && probe)
                {
                    probes++;
                    pathDenied = true;
                    if (siteKey != null && policy.Paths.Probes is { } rule &&
                        !policy.Failures.Record(siteKey, rule.After, rule.Seconds, now)) untrackedFailures++;
                }
                else if (retry == 0 && failureKey != null)
                    retry = policy.Failures.RetryAfter(failureKey, now);
                if (retry > 0)
                {
                    banned++;
                    pathDenied = true;
                }
                if (!pathDenied && normalized != null && policy.Paths.Unusual(normalized, out var block))
                {
                    if (examples.Count < 10)
                        examples[(normalized, block ? 403 : 0)] = "unfamiliar extension for this directory";
                    if (block) extensionBlocks++;
                    pathDenied = block;
                }
            }
            if (pathDenied && enabled)
            {
                context.Response.StatusCode = retry > 0 ? 429 : 403;
                if (retry > 0) context.Response.Headers.RetryAfter = retry.ToString();
                return;
            }
        }

        var format = RequestProfile.Format(request);
        var declaredBytes = request.ContentLength;
        var rejection = learning || pathDenied || hit != RateLimitHit.None ? 0 : policy.CheckRequest(route, state, request, format);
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

        // Preview forwards everything. Only outcomes reachable under enforcement
        // can contribute to a simulated ban.
        var admitted = hit == RateLimitHit.None && !pathDenied && rejection == 0;
        Observation entry = default, sibling = default;
        RouteState? family = null;
        var forwarded = false;
        var label = "";
        if (state != null)
        {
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
                if (admitted && farAbove)
                {
                    extreme++;
                    if (examples.Count < 10 && !examples.ContainsKey((route!, 429)))
                        examples[(route!, 429)] = $"concurrent {active + 1}, limit {4L * group!.Limit} for {label}";
                    admitted = false;
                    state.Refused++;
                    if (enabled)
                    {
                        Refuse(context, true);
                        return;
                    }
                }
                else if (admitted && state.DeferUnseen && !defer && group?.Limit != null &&
                         state.Busy >= state.Pressure && state.Busy < state.Capacity &&
                         step != null && policy.Sequences.ShouldDefer(step, normalized!))
                {
                    unseenDeferred++;
                    if (examples.Count < 10)
                        examples[($"{step.Previous} -> {normalized}", 429)] = $"unseen under pressure ({state.Busy} busy, group {label})";
                    defer = true;
                }
                if (admitted && !learning && state.Groups.Count > 0 && (defer || state.Busy >= state.Capacity))
                {
                    if (defer) deferred++;
                    else capacity++;
                    admitted = false;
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
                    if (step != null && success && (learning || admitted))
                        policy.Sequences.Complete(step, normalized!, kind, learning);
                    if (learning && success)
                    {
                        state.Request.Record(format, declaredBytes);
                        family?.Request.Record(format, declaredBytes);
                    }
                    if (forwarded)
                    {
                        var status = context.Response.StatusCode;
                        state.RecordStatus(status);
                        family?.RecordStatus(status);
                        if (admitted && failureKey != null && state.Ban is { } rule &&
                            status == rule.Status && !policy.Failures.Record(failureKey, rule.After, rule.Seconds, DateTimeOffset.UtcNow.ToUnixTimeSeconds()))
                            untrackedFailures++;
                    }
                    completions++;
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
    }

    private static bool IsForwardingHeader(string name) => name.Equals("Forwarded", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("X-Forwarded-", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("X-Reflex-", StringComparison.OrdinalIgnoreCase)
        || name.Equals("X-Real-IP", StringComparison.OrdinalIgnoreCase);

    private static void Refuse(HttpContext context, bool perClient)
    {
        context.Response.StatusCode = perClient ? 429 : 503;
        context.Response.Headers.RetryAfter = "1";
    }

    private (string Group, string? Key) Identify(HttpRequest request, IPAddress address)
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
}
