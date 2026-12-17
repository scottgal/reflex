# Reflex

**Learn what's normal. React when it isn't.**

Reflex is a small NativeAOT reverse proxy experiment. It learns how many appointments a visit normally opens at once. When the app is busy, Reflex can ask unusually busy visits to wait. Three simple rate limits also cover traffic from the first request.

## Start locally

Run your app on `http://127.0.0.1:8080` or set `REFLEX_ORIGIN`. With .NET 10, build and start Reflex.

```bash
dotnet publish src/Reflex.Proxy -c Release -o src/Reflex.Proxy/bin/native
proxy=src/Reflex.Proxy/bin/native/reflex-proxy
"$proxy"
```

1. **Learn.** Send traffic through `http://127.0.0.1:8090`. After at least 20 distinct visits to `GET /api/appointments/{id}`, press Ctrl+C. Reflex saves `reflex.proposed.json` in the current directory. An incomplete run leaves existing files alone.
2. **Preview.** Run `"$proxy"` again from the same directory. It previews the proposal, falling back to the approved policy if needed. All traffic passes. Press Ctrl+C to see what would have been refused. Adjust the proposal and preview again as needed.
3. **Approve.** Run `"$proxy" approve` to validate the proposal and save it as `reflex.json`. The previous approval is backed up as `reflex.json.previous`.
4. **Enable.** Run `"$proxy" enable` to enforce the approved file. Stop and restart without arguments to return to preview. Use `"$proxy" learn` for a fresh sample.

### What to review

**Starter limits** use one-second windows per proxy process. These are editable demo values. Reflex doesn't learn them. Change positive integers in `requestsPerSecond` before approval. Older policies without this section inherit the defaults.

| Setting | Requests per second | When exceeded |
|---|---:|---|
| `perIp` | 60 across all routes for one IP | 429 |
| `appointments` | 120 across all IPs for appointment lookups | 503 |
| `global` | 300 across all IPs and routes | 503 |

Reflex checks them in that order, including requests without a visit cookie. **Clients connecting through the same loopback address share one IP limit.** See trusted grouping below if your ingress knows the original IP.

**Learned concurrency** uses the app's `booking-visit` cookie. Set `REFLEX_VISIT_COOKIE` to change the name. A digest links simultaneous requests in memory. This is an untrusted grouping hint. Missing cookies skip the visit check. All linked visits share one `unclassified` baseline by default.

Each of the first 100 distinct visits per group contributes its highest simultaneous lookup count seen during learning. For example, `"peakCounts": {"1": 33, "2": 6, "5": 1}` gives a suggested `usualPeak` of two at the 95th percentile. Check that the sample represents your users before accepting or editing that value.

With eight lookups already running, an above-peak visit gets 429. At ten, other lookups get 503 until capacity returns. Preview counts each request once, giving rate limits precedence over concurrency. For example, a synthetic run reported the following.

```text
Would refuse 13 of 35 requests.
Peak arrivals / limit in one second: IP 23/60, appointments 19/120, global 23/300.
Preview rate limits: 0 IP (429), 0 appointments (503), 0 global (503).
GET /api/appointments/{id}: 30 requests, 30 assessed, 13 above peak.
Preview concurrency limits: 429: 9, 503: 4.
```

Here all three rates stayed below their limits. Raising them would have made no difference. Nine requests exceeded the visit allowance under pressure and four hit the capacity cap. Preview forwards everything, so actual concurrency can change under enforcement.

Peaks include refused arrivals. If the number of distinct IPs in one window exceeds the global budget, Reflex reports the busiest IP peak as a lower bound. No addresses are written to the proposal.

[Review the baseline and customer impact](tests/REVIEW.md) before enabling.

### Try it without an ingress

Start `dotnet run --project samples/BookingDemo -- serve` and run the proxy in `learn` mode. In a third terminal, issue twenty synthetic visits through the proxy.

```bash
jar=$(mktemp)
for i in $(seq 1 20); do
  curl -fsS -o /dev/null -c "$jar" -X POST http://127.0.0.1:8090/demo/visit
  curl -fsS -o /dev/null -b "$jar" http://127.0.0.1:8090/api/appointments/123
done
rm "$jar"
```

Stop the proxy. Expect 20 unclassified visits with a peak of one each. This exercises the pipeline only. Use representative visits for real calibration.

### Optional trusted grouping

Set `REFLEX_TRUST_INGRESS=1` only behind an integration which overwrites `X-Reflex-Visit` and `X-Reflex-Workflow` (`customer` or `dashboard`). It must also overwrite or strip `X-Reflex-Client-IP`. A missing or invalid IP falls back to the socket address. Reflex strips all three headers before forwarding and ignores them by default. Trusted mode replaces cookie grouping with two reviewed baselines. Both require 20 visits. The proxy cannot verify these labels itself. Relearn when switching modes. In trusted mode the original no-argument fixture launch still accepts `REFLEX_PEAKS=fixtures/appointments.peaks` and optional `REFLEX_ENABLE=1`. Explicit commands ignore those flags.

### Test without your own app

```bash
python3 tests/proxy.py src/Reflex.Proxy/bin/native/reflex-proxy --holdout
```

The harness supplies its own origin and traffic. It exercises learning, preview, approval, forwarding, rate limits and recovery. The optional `--holdout` compares two concurrency limits on eight labelled synthetic visits.

### Native size experiment

[The core](src/Reflex) has no package dependencies. [The host](src/Reflex.Proxy/Program.cs) uses Kestrel and [YARP direct forwarding](https://learn.microsoft.com/en-us/aspnet/core/fundamentals/servers/yarp/direct-forwarding?view=aspnetcore-10.0).


Apple Silicon, .NET 10.0.16, Release NativeAOT. Sizes are for the executable alone. Each row keeps YARP's direct forwarder.

| Cumulative change | Bytes |
|---|---:|
| Original slim host | 12,567,392 |
| Empty host with Kestrel Core and routing | 12,136,160 |
| Disable EventSource, Meter metrics and outbound HTTP/3 | 10,857,872 |
| Match the single booking route directly | 9,979,248 |
| Add live learning and JSON policy review | 10,045,728 |
| Add cookie-based visit grouping | 10,062,256 |
| Report both refusal reasons | 10,062,272 |
| Guided setup and starter rate limits | 10,078,800 |
| Peak arrivals and single refusal total | 10,095,360 |

For a diagnostics build, add `-p:EventSourceSupport=true -p:MetricsSupport=true` to the publish command. For a size breakdown add `-p:IlcGenerateMapFile=true` and inspect `reflex-proxy.map.xml` under `obj/Release`. Symbols that name YARP account for about 146 KB in the final map. Shared framework code and inlined code cannot be attributed by that count.

## Try the reflex

With .NET 10, run the same seven snapshots twice.

```bash
dotnet run --project samples/BookingDemo -- reflex
dotnet run --project samples/BookingDemo -- reflex --enable
```

[The demo](samples/BookingDemo/ReflexDemo.cs) starts with synthetic, labelled human bookings and automated dashboard refreshes. Compare the two distributions. A third simultaneous customer lookup is unusual. When eight of ten workers are busy, observation mode reports `WouldDefer`. Enabling the reflex skips that simulated lookup. The dashboard usually needs more concurrency. The live booking server below still only observes.

Use one [EndpointReflex](src/Reflex/EndpointReflex.cs) per normalised endpoint. The example has two workflows. A coarse declared browser family provides context only.

- Feed `LearnConfirmed` one peak per independently confirmed legitimate visit. The last 100 per workflow supply the 95th percentiles. The caller owns the labels. Never feed raw decisions back as confirmation.
- Inspect `Snapshot` and trial decisions before calling `SetEnabled(true)`. This example requires 20 visits in each workflow. That is a demonstration threshold. Use `SetEnabled(false)` to go back to observation.
- `Decide` reads a published table. It never updates it. Further confirmed visits can change the table while the reflex is active.

### Public User-Agent data

The demo ships a [small set of examples](fixtures/crawler-user-agents.json) extracted from the `instances` arrays in [crawler-user-agents](https://github.com/monperrus/crawler-user-agents/tree/c108755765865c723a00c167d3e1bc8ea748573c) ([MIT notice](fixtures/crawler-user-agents.LICENSE)). To run with the entire pinned file, download it separately.

```bash
curl -fsSL https://raw.githubusercontent.com/monperrus/crawler-user-agents/c108755765865c723a00c167d3e1bc8ea748573c/crawler-user-agents.json -o /tmp/reflex-agents.json
dotnet run --project samples/BookingDemo -- reflex --enable /tmp/reflex-agents.json
```

`CrawlerDeclarations` loads exact examples once. It ignores regex patterns. A different version string can miss. Unmatched declarations remain unknown. Desktop and mobile are supplied fixture labels. No network calls run during classification.

## Run the booking example

Requires the .NET 10 SDK. From the repository root, run the included replay and the checks.

```bash
dotnet run --project samples/BookingDemo -- replay
dotnet run --project tests/Checks
```

The two appointment requests both carry a reviewed `calendar → appointment` frequency of 100 in 1,000. The second request finishes first. Its simulated staff-shaped outcome produces `review` with reason `unexpected-response-class`. The ordinary customer outcome produces `observe`.

Start the demo on loopback with `dotnet run --project samples/BookingDemo -- serve`. In another terminal, start a visit and open two synthetic bookings.

```bash
visit_jar=$(mktemp)
curl -sS -o /dev/null -c "$visit_jar" -X POST http://127.0.0.1:8080/demo/visit
curl -sS -b "$visit_jar" http://127.0.0.1:8080/calendar
curl -sS -b "$visit_jar" http://127.0.0.1:8080/api/appointments/123
curl -sS -b "$visit_jar" http://127.0.0.1:8080/api/appointments/456
rm "$visit_jar"
```

The demo prints JSON assessments to its terminal. Both HTTP responses contain synthetic IDs. The endpoint supplies fixture labels to exercise the review rule.

## Add it to an app

Reference [`src/Reflex`](src/Reflex) and include the [sample ASP.NET adapter](samples/BookingDemo/AspNetTrafficReview.cs). Create a `TrafficReview` with the site or workflow’s reviewed transitions and allowed response labels. Mount the middleware in the part of the application pipeline that serves that scope. [`fixtures/booking-policy.json`](fixtures/booking-policy.json) shows a concrete policy. Call `UseTrafficReview` after `UseRouting` so the middleware can read the server-selected route template. [ASP.NET Core routing](https://learn.microsoft.com/en-us/aspnet/core/fundamentals/routing?view=aspnetcore-10.0)

Pass a function that returns an application-validated visit reference, or `null` for an unlinked request. Emit an outcome from the handler that knows which response was sent, for example `context.Features.Set(new AppOutcome("customer", "customer-appointment"))`. Use coarse labels and include legitimate denial or error classes in the rule when the handler emits them. The application owns authentication, authorization, and response construction.

The collector keeps one recent route per visit and counts pairs on arrival. Expired, evicted, and untracked predecessor routes leave a gap. Live counts are in memory and the reviewed baseline stays fixed. A rare transition is context for a reviewer. A response class outside the configured allow-list is the finding.

## Replay format

Provide one JSON object per line, ordered as the events were observed. An `arrival` carries a unique `requestId`, an optional trusted `visitId`, and a stable `route` key such as `GET /api/appointments/{id}`. A `response` refers to that request ID and may supply a `role` and `responseClass` together. Request IDs join exchanges. Visit IDs group observed routes. Prepare route keys from the app’s routing metadata or normalize the paths before replaying logs. [StyloBot route normalizer](https://github.com/scottgal/stylobot/blob/577db7f2/src/Mostlylucid.BotDetection/Markov/PathNormalizer.cs)

## Two small optional observations

Cloudflare can [set a request header](https://developers.cloudflare.com/rules/transform/request-header-modification/reference/fields-functions/) on every request. Overwrite `X-Reflex-Verified-Bot` with the dynamic expression `to_string(cf.client.bot)`. Only use this on a trusted ingress that enforces the overwrite. Pass the result to `EdgeObservation.VerifiedBot`. Missing or untrusted evidence stays unknown. A false value does not establish a human visitor. This optional signal never changes admission.

[OperationCheck](src/Reflex/OperationCheck.cs) illustrates one application invariant. Call it in order for one operation, resource and access decision, even if several requests contribute. Give each independent item its own instance. Close it on completion, expiry or a fresh access decision. A restricted result prepared after denial should be withheld by the handler before it writes. A result already sent requires investigation. The helper returns findings only. The app owns authorisation, correlation, sequencing and enforcement.

## Optional Stylo.Bot replay

With a sibling `../stylobot` checkout, run these after publishing the native proxy.

```bash
dotnet build tests/Bdf
python3 tests/proxy.py src/Reflex.Proxy/bin/native/reflex-proxy --bdf
```

The optional test links [Stylo.Bot’s BdfRunner](https://github.com/scottgal/stylobot/blob/041a5df26b3f2eab189828a58d6d1101f1d3c78f/src/Mostlylucid.BotDetection/Behavioral/BdfRunner.cs) and its models from that checkout. No Stylo.Bot dependency ships with the proxy. [The local scenario](tests/Bdf/booking.bdf.json) uses the runner’s phase format. The separate Stylo.Bot dashboard replay format with a top-level `requests` array is incompatible.

Three sequential GETs run against the loopback proxy at each stage. The harness holds requests open at a synthetic origin to create overlap. It checks both HTTP status and how many requests actually arrived. Observation should forward every request. With enforcement on, expect 200 when quiet, 429 for a visit above its peak under pressure, 503 for a fresh visit at capacity and 200 again after release. This tests admission and recovery. It does not establish human or machine classification accuracy.
