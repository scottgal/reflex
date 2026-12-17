# Reflex

**Learn what's normal. React when it isn't.**

Reflex is a small NativeAOT reverse proxy experiment. It compares concurrent appointment lookups with a reviewed baseline and can defer excess work when the endpoint is busy.

## Run the proxy

One fixed upstream, one protected route, one in-memory decision. [The core](src/Reflex) has no package dependencies. [The host](src/Reflex.Proxy/Program.cs) uses Kestrel and [YARP direct forwarding](https://learn.microsoft.com/en-us/aspnet/core/fundamentals/servers/yarp/direct-forwarding?view=aspnetcore-10.0).

```bash
dotnet publish src/Reflex.Proxy -c Release -o src/Reflex.Proxy/bin/native
python3 tests/proxy.py src/Reflex.Proxy/bin/native/reflex-proxy
```

[What to review before enabling a policy](tests/REVIEW.md) covers baselines, BDF replay and the offline payload experiment.

Add `--holdout` to the Python command to measure the customer impact of two limits on eight labelled synthetic visits. The smoke test brings its own origin and traffic. It exercises learning, preview, approval, forwarding, deferral and recovery.

## Learn, review, enable

Reflex listens on loopback port 8090 and forwards to `http://127.0.0.1:8080` by default. Set `REFLEX_ORIGIN` to change the upstream. Only `GET /api/appointments/{id}` has a reflex.

**Local experiment only.** By default Reflex uses the booking app's existing `booking-visit` cookie. Set `REFLEX_VISIT_COOKIE` to use another short-lived visit cookie. A digest links simultaneous requests in memory. The value is an untrusted grouping hint, never an authenticated identity. Requests without a usable cookie stay unassessed. All linked visits share one `unclassified` baseline. Reflex ignores and strips workflow headers by default.

From the same working directory, run each stage separately. Stop with Ctrl+C between stages.

```bash
proxy=src/Reflex.Proxy/bin/native/reflex-proxy
"$proxy" learn
"$proxy" observe
cp reflex.proposed.json reflex.json
"$proxy" enable
```

1. **Learn** on representative traffic. Each run starts fresh. When you stop, Reflex replaces `reflex.proposed.json`. Only peak counts for the first 100 distinct visits per workflow and coverage totals go to disk. Visit references stay in memory. A visit still in progress at the end contributes only the peak seen so far.
2. **Inspect** the proposal. For example, `"peakCounts": {"1": 33, "2": 6, "5": 1}` means 40 visits, of which one had five concurrent lookups. The suggested `usualPeak` is two, the 95th percentile. Each group needs at least 20 visits. If the sample looks wrong, repeat learning. You can adjust each positive `usualPeak` before preview.
3. **Observe** new traffic against the proposal. All requests pass through. On shutdown, check coverage, above-peak lookups, proposed per-visit deferrals (429) and capacity refusals (503). These are evaluated against observed concurrency. Enforcement can change later concurrency. Copy the file only when satisfied. Back up any existing approved file before replacing it.
4. **Enable** loads only `reflex.json`. Under pressure (eight concurrent lookups), an above-baseline visit gets 429. At ten, remaining appointment requests receive 503 until capacity returns. Missing labels skip the visit check. The capacity cap still applies. Restart with `observe` to stop enforcement.

The proxy reads its policy once at startup. Nothing in live traffic can overwrite the approved file. To try a later baseline repeat the process. Keep the origin and grouping configuration consistent between learning and enforcement.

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

Set `REFLEX_TRUST_INGRESS=1` only behind an integration which overwrites `X-Reflex-Visit` and `X-Reflex-Workflow` (`customer` or `dashboard`). This replaces cookie grouping with two reviewed baselines. Both require 20 visits. The proxy cannot verify these labels itself. Relearn when switching modes. In trusted mode the original no-argument fixture launch still accepts `REFLEX_PEAKS=fixtures/appointments.peaks` and optional `REFLEX_ENABLE=1`. Explicit commands ignore those flags.

### Native size experiment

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
