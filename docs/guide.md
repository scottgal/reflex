# Running Reflex

[Back to Reflex](../README.md) · [Operating limits](../SECURITY.md) · [Reviewing a policy](../tests/REVIEW.md)

Run the commands below from the repository root.

## Try it

With .NET 10 and the NativeAOT build tools installed, run these commands in the repository root.

```bash
dotnet publish src/Reflex.Proxy -c Release -o src/Reflex.Proxy/bin/native
proxy=src/Reflex.Proxy/bin/native/reflex-proxy
export REFLEX_ORIGIN=http://127.0.0.1:8080
"$proxy"
```

Use your app at **http://127.0.0.1:8090**. Press Ctrl+C to see what Reflex discovered. With no app running, try `python3 tests/discovery.py "$proxy"` instead. It starts a temporary site and runs the entire workflow.

Here's what that test discovers.

| Route | Requests | Responses | Concurrency baseline |
|---|---:|---|---|
| GET /data/{id} | 21 | JSON | Ready |
| GET /docs/start | 20 | HTML | Ready |
| POST /data/{id} | 20 | JSON | Ready |
| GET / | 1 | HTML | Learning |
| GET /bundle | 1 | CSS resource | Learning |
| GET /logo | 1 | SVG resource | Learning |

The site sends CSS and SVG without file extensions. Reflex uses response content types to count pages, JSON, resources and other responses. A single route can return several kinds. Errors are counted separately. The proxy never needs to read a response body to do this.

### Learn, preview, enable

1. **Learn.** A bare launch starts discovery in an empty directory. Each nonempty learning run writes `reflex.inventory.json` on graceful shutdown. Once a group or file directory has 20 samples, it also writes `reflex.proposed.json`. Run `"$proxy" learn` to continue learning even when a proposal exists. Use `"$proxy" learn --fresh` to discard the current learning checkpoint and start a new sample. Save any edits to the previous proposal elsewhere first.
2. **Preview.** Run `"$proxy"` again from the same directory. It previews the proposal, falling back to the approved file if no proposal exists. Stop with Ctrl+C. Review the total refusals, busiest routes and how much traffic had a baseline. Preview forwards requests, so actual concurrency may change during enforcement.
3. **Approve.** Run `"$proxy" approve` to validate the proposal and save it as `reflex.json`. For a changed file, this command first prints a comparison and stops. Check the full diff too. Confirm with `"$proxy" approve <proposed-sha256>` using the digest of the proposal you reviewed. The previous approval is backed up as `reflex.json.previous`.
4. **Enable.** Run `"$proxy" enable` to enforce the approved file. Restart without arguments to preview again. Only the explicit command enables enforcement.

Use the same origin and grouping throughout. Relearn if switching either or migrating from the original single-route format. Incomplete samples leave previous policies untouched. The proxy keeps the approved limits fixed while it measures changes in live traffic.

### When many URLs serve one purpose

The discovery test opens 40 different articles in pairs. Each URL sees one request. The site handles two at once, twenty times. Reflex measures both while the requests are in flight.

| File | Example | Samples | Usual peak |
|---|---|---:|---:|
| `reflex.inventory.json` | `GET /posts/a-story-0` | 1 | Pending |
| `reflex.proposed.json` | `GET /posts/{slug}` | 20 | 2 |

Reflex proposes a shared history for five or more sibling GET paths with hyphenated slugs returning HTML. It also recognises versioned assets like `/assets/site.4a37bd92.js` when the server consistently returns resources. A mixed set of responses or an existing independent baseline keeps the paths separate.

Check the proposed `members` list before approval. The shared limit applies only to those observed route keys. A new article keeps its own default rate budget until the next learning run. To reject a grouping, remove the entire family entry from the proposal. Its paths retain default rate checks. Editing individual members would leave a histogram measured on a different set of paths.

### Request variance

For a route with a ready group and at least 20 successful requests Reflex proposes `request.blockVariance: true`. Check the proposal before approval. Older policies without a request profile retain their existing behaviour until you relearn.

- **403** for a method with no successful observations at a protected path. HEAD and OPTIONS are exempt from the new-method check. The path is protected when any operation on it has blocking enabled.
- **415** for a body format outside that operation’s `formats` list. Labels include `empty`, `json`, `form`, `multipart`, `text`, `xml`, `binary`, `unspecified` and `other`. These describe HTTP declarations. Reflex does not parse or validate body contents.
- **413** above `maxDeclaredBytes`. After 20 positive Content-Length observations the proposal uses four times p95 of the first 100 such lengths with a 4 KiB floor. Requests without a declared length have no size comparison here. Enforce actual body limits in the app.
- **429** above four times the approved peak for the client group, even with spare capacity. Smaller deviations can still trigger pressure-based deferral.

These are experimental starting rules. Use `blockVariance: false` to omit a route’s variance checks, including its contribution to path protection. Preview shows counts and up to ten sample explanations. Unknown paths still get rate checks.

### What the numbers mean

By default each burst of overlapping requests from one IP to one route contributes one peak. Once the last request finishes, the next starts a new sample. A lone request contributes one. A burst contributes only after all its forwarded requests finish with 2xx responses. The first 100 eligible samples per group supply the 95th percentile, `usualPeak`. Twenty samples can come from one client. Success alone can't tell you whether its behaviour was desirable. Use representative traffic and [review the impact](../tests/REVIEW.md).

The following are **starter settings**. Adjust them in the proposal, then preview on fresh traffic.

| Setting | Default | Action when enabled |
|---|---:|---|
| `requestsPerSecond.perIp` | 60 | 429 across routes for that IP |
| `requestsPerSecond.perEndpoint` | 120 | 503 for that method and normalised path |
| `requestsPerSecond.global` | 300 | 503 across this proxy process |
| Route `pressure` | 8 in flight | 429 if this group has a baseline and the client would exceed its usual peak |
| Route `capacity` | 10 in flight | 503 for remaining requests on a route with a ready group |

Rate checks run first in fixed one-second windows. A refusal counts once. New routes still get rate checks. Per-route concurrency checks require a reviewed baseline. An unlinked client can hit the route capacity cap. To override one endpoint, add e.g. `"rate": 40, "pressure": 4, "capacity": 6` inside its existing route object alongside `groups`. To withhold a group's concurrency baseline, leave `usualPeak` null. Approval requires at least one ready group or directory profile.

### What if normal changes?

Reflex keeps a second estimate in memory while it runs. For example, the test site starts fetching its documentation pages in pairs. In preview and enforcement the proxy prints a notice during the run.

```text
Review GET /docs/start [all]: policy peak 1, recent burst p95 2. Policy unchanged.
```

Check whether the change matches a release or a new workflow. If it does, collect a fresh sample and preview it before approval. Each group gets at most one live notice, up to ten per run. Shutdown shows current differences, new response kinds on known routes and up to five routes from the first 64 seen outside the policy.

The [live estimate](../src/Reflex/BurstBaseline.cs) counts one peak when overlapping requests from a client to a route finish. All forwarded requests in that burst must complete with 2xx responses. After 20 equally weighted bursts, each new burst gets 2% of the weight and the previous distribution keeps 98%. Reflex reads the 95th percentile from that distribution. This is an exponentially weighted moving average (EWMA) of the fraction in each peak bucket. Peaks of 33 and above share one bucket.

Old evidence loses half its weight after about 34 successful bursts. Idle time has no effect. The estimate resumes on restart for the same mode and policy. With cookie or ingress grouping a visit can contribute several bursts here, even though it contributes only one peak to the proposed policy.

### Lockdown

The proxy prints the SHA-256 of the approved bytes at approval. Keep it separately, for example in deployment configuration. Set `APPROVED_POLICY_SHA256` there. On the serving host use the following command.

```bash
REFLEX_LOCKDOWN="$APPROVED_POLICY_SHA256" "$proxy" enable
```

With this setting Reflex accepts only `enable` and checks the exact bytes it loads before listening. It refuses a missing or different file, even if only whitespace changed. There is no automatic reload. The lock applies to processes given the setting. Use a read-only policy directory, set `REFLEX_STATE_DIR` to a separate writable directory and manage the environment separately. Keep learning and preview in a separate directory without the lock. Drift reports continue in lockdown. Only the approved limits govern admission.

[The rollout check](../tests/Checks/BaselineEvidence.cs) gives identical traffic two sets of synthetic deployment records. Run `dotnet run --project tests/Checks` to compare the cohorts. A version change can be a plausible explanation for higher concurrency. Confirm it with the app and an independent replay before approving a higher limit.

### Optional grouping

- Set `REFLEX_VISIT_COOKIE` to your app's short-lived visit cookie to count one peak per visit per route. Missing cookies skip the visit comparison. Cookie values are untrusted grouping hints.
- Set `REFLEX_TRUST_INGRESS=1` only in an isolated integration where the upstream caller overwrites `X-Reflex-Visit` and `X-Reflex-Workflow` and overwrites or removes `X-Reflex-Client-IP`. The workflow is a short app-defined label. It takes precedence over cookie grouping. The proxy cannot authenticate these headers.
- Clients sharing a socket IP share an IP budget. An absent or invalid trusted IP falls back to the socket address. Reflex strips these internal headers before forwarding.

### Learning route transitions

With either visit option above, run learning against representative journeys. Look for `transitions` in the proposal. Each row counts a normalised source and target in one workflow group, before any page family aliases. The default IP mode skips this entirely. Existing policies without this field still work.

For example, if all 20 observed departures from the shelf went to a detail page, a new direct link to a download page produces this shutdown report in preview or enforcement.

    Review transition [all]: GET /shelf -> GET /download/{id} (0 of 20 reviewed departures, 1 this run).

Only previously unseen pairs with at least 20 sampled departures from that source in that group qualify. A visit may contribute more than once. Check for new shortcuts, caching and changes to the UI. The reviewed counts stay fixed. By default this is report-only. Only the first ten distinct examples have separate counters per run.

Reflex pairs completed 2xx HTML and JSON steps. A successful intervening resource such as CSS carries the previous route forward. A failed, refused or untracked step with the same visit key breaks the chain. A request arriving before the preceding one finishes has no completed predecessor to use. Requests without a key are invisible to the sequence tracker.

At most 1,024 visit entries are held in memory. They expire after 15 minutes between arrivals and disappear on restart. Learning freezes transition counts at 1,024 distinct pairs and reports the limit. Check coverage before approving. SQLite retains the learning counts across runs. A new learning sample starts with `learn --fresh`.

### Defer an unfamiliar step under pressure

Only consider this for a GET your client can retry. Inside that operation in `reflex.proposed.json`, add `"deferUnseen": true`. Preview before approving. The default is off. It needs visit grouping, a reviewed group for the destination and transition counts. It uses the existing pressure and capacity settings.

Suppose customers normally go from shelf to details to download. While the download route is at or above pressure but below capacity, a direct shelf-to-download request can get 429 with `Retry-After: 1`. This decision uses the previous completed step and the **requested** destination. Reflex cannot know the response yet.

- Within the same group require at least 20 observed departures from the source, 20 arrivals at the destination and zero examples of that pair. A sample frozen at 1,024 pairs disables this rule.
- A missing predecessor, overlapping request or unlinked visit gives no basis for this deferral. Ordinary concurrency, capacity and other rules still apply.
- Preview forwards the request and reports what would have happened. In enforcement the refusal breaks the sequence. A retry is assessed afresh. Reflex does not queue a request, reserve a slot or add a temporary ban.

A legitimate new shortcut can trigger the rule. Compare preview counts against feedback from the application before committing to it. If your site relies on direct downloads from browsers that won't retry, leave the option off.

### Check it locally

```bash
dotnet run --project tests/Checks
python3 tests/discovery.py "$proxy"
python3 tests/proxy.py "$proxy" --holdout
```

The [standalone discovery test](../tests/discovery.py) and [booking simulation](../tests/proxy.py) run sequentially on loopback port 8090. Only the optional BDF replay below requires another checkout.

### Native size experiment

[The core](../src/Reflex) has no package dependencies. [The host](../src/Reflex.Proxy/Program.cs) uses Kestrel and [YARP direct forwarding](https://learn.microsoft.com/en-us/aspnet/core/fundamentals/servers/yarp/direct-forwarding?view=aspnetcore-10.0).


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
| General route discovery and policy checks | 10,095,248 |
| Concurrent measurement across related paths | 10,111,840 |
| Live burst estimates and change reporting | 10,145,008 |
| Completed bursts and policy pinning | 10,194,784 |
| Request variance checks and durable SQLite state | 11,273,808 |
| Exact status counts and per-operation temporary blocks | 11,356,896 |
| Directory profiles and probe rules | 11,373,472 |
| Visit transition learning and review | 11,456,352 |
| Optional transition backoff under pressure | 11,472,864 |

For a diagnostics build, add `-p:EventSourceSupport=true -p:MetricsSupport=true` to the publish command. For a size breakdown add `-p:IlcGenerateMapFile=true` and inspect `reflex-proxy.map.xml` under `obj/Release`. Symbols that name YARP account for about 146 KB in the final map. Shared framework code and inlined code cannot be attributed by that count.

## Path rules

Suppose customers download `/files/12/report.pdf` and `/files/34/bill.pdf`. Both contribute to `GET /files/{id}/`. Each method and normalised parent has its own counts. After 20 successful responses with at least one recognised file extension, a new proposal includes a directory profile. Here is an example of the two top-level settings.

```json
{
  "directories": {
    "GET /files/{id}/": {
      "block": false,
      "extensions": { ".pdf": 20 }
    }
  },
  "probes": { "after": 1, "seconds": 300, "wordpress": false }
}
```

**Directory profiles** use 2xx counts from the raw inventory before grouping. Suffixes are lowercased. The last dot must follow a filename and precede 1–12 alphanumeric characters including a letter. Other names count as `(none)`. A new filename with a familiar suffix needs no special approval. An unfamiliar suffix produces a review example. Set `block` to true for that directory to return 403 in enforcement. This includes extensionless names if `(none)` was absent. Check folders that mix files and pages. A mismatch alone never bans an IP. Directories without a profile and paths skipped by normalisation have no extension restriction.

**Probe rules** work independently of the inventory. They examine path segments, ignoring case and query strings. The defaults match `.git`, `.env` and `.env.*`, leaving names like `.github` alone. Enable `wordpress` only if your application has no legitimate `wp-` segments. Remove `probes` to disable these rules. Older policies retain their existing behaviour until reviewed and replaced.

Rate checks run first. In enforcement, every matching probe reaching the rule receives 403. Once `after` probes occur within a fixed minute, the IP gets 429 on subsequent requests across the whole site for `seconds` (1–3600). The default triggers on the first match. A missing trusted address still permits path rejection but skips IP tracking. Site blocks and operation failures share the bounded tracker and SQLite checkpoint. At capacity, the probe itself is still blocked. Check the shutdown tally for missed tracking. Learning and preview forward requests, so use a controlled origin.

## Temporary blocks

Look at `statusCodes` on a learned operation. These counts come from completed upstream responses. In preview and enforcement the shutdown report shows cumulative origin counts for the displayed routes alongside this run’s request counts. The proxy keeps these totals in SQLite separately for each mode and policy.

Suppose you know that your login endpoint returns 401 on a failed sign-in. Add this field to that operation in `reflex.proposed.json` before preview and approval.

```json
"ban": { "status": 401, "after": 5, "seconds": 300 }
```

The first 401 starts a 60-second window for that IP and operation. The fifth 401 in the window still reaches the client. For the next five minutes, enforcement returns 429 with the remaining seconds in `Retry-After` before forwarding any further requests on that operation. Other routes remain available. For a grouped operation the block covers all its reviewed members. Preview forwards requests and counts what it would block. A request that would have been refused still contributes to the observed status counts. Its response cannot trigger a simulated ban.

Choose one 4xx code, at least two occurrences and 1–3600 seconds. Successful responses do not erase earlier failures within the minute. Forwarding failures, 5xx responses and Reflex’s own refusals never trigger the rule. The proxy can track up to 4,096 IP and operation pairs. At capacity, new pairs go untracked until slots expire and are reclaimed at checkpoint. The shutdown report counts missed failures.

Check the meaning of the status in your application. A [401 can be a normal authentication challenge](https://www.rfc-editor.org/rfc/rfc9110.html#name-401-unauthorized). Shared addresses include everyone behind the same proxy or NAT. With trusted ingress enabled a missing or invalid client IP skips this rule. Keep [account-level protections](https://cheatsheetseries.owasp.org/cheatsheets/Authentication_Cheat_Sheet.html#login-throttling) in the application.

## What survives a restart

Keep the working directory across deployments. If you mount the JSON files read-only, point `REFLEX_STATE_DIR` at a persistent, writable directory. One proxy owns each database. Reflex uses system SQLite (on Debian or Ubuntu install `libsqlite3-0`, on RPM systems `sqlite-libs`, on macOS and Windows use the OS library).

| File | Restored on startup |
|---|---|
| `reflex.db` in the state directory (default current directory) | Learning samples, aggregate route transitions, partially discovered route families, response counts, request formats, size samples and the rolling distribution of successful bursts |
| `reflex.proposed.json` | Proposed rules for preview |
| `reflex.json` | Approved rules for enforcement |

A checkpoint belongs to one origin, grouping and mode. Preview and enforcement each keep their own estimates for each exact policy digest. Changing the file starts a separate estimate. Returning to the original bytes resumes its history. Learning retains the first 100 peaks per group and keeps updating the recent estimate. Use `learn --fresh` for an independent calibration. This leaves existing JSON files in place until there's enough evidence to propose a replacement. Approval always remains explicit.

Reflex saves changes every 30 seconds and after draining on shutdown. A forced stop loses observations since the last successful checkpoint. Write failures produce a warning and retry. Startup fails if the store cannot be opened. Pending failure counts and blocks resume with their original expiry times. Open requests and per-second budgets start afresh. On a first upgrade from a JSON-only version, existing policies still work. Prior in-memory samples cannot be recovered.

The `history` table keeps seven days of hourly summaries, pruned on writes. Each row includes request and refusal counts for the interval and the last available per-group estimates in `trends`. Preview counts hypothetical refusals. Hours use the checkpoint time. To check a change over several runs, open the database with SQLite and run

```sql
SELECT datetime(hour_utc, 'unixepoch') AS hour, mode, substr(policy,1,12) AS revision,
       requests, refusals, trends
FROM history WHERE mode = 'enable' ORDER BY hour_utc DESC LIMIT 24;
```


## Booking simulation

With .NET 10, run the same seven snapshots twice.

```bash
dotnet run --project samples/BookingDemo -- reflex
dotnet run --project samples/BookingDemo -- reflex --enable
```

[The demo](../samples/BookingDemo/ReflexDemo.cs) starts with synthetic, labelled human bookings and automated dashboard refreshes. Compare the two distributions. A third simultaneous customer lookup is unusual. When eight of ten workers are busy, observation mode reports `WouldDefer`. Enabling the reflex skips that simulated lookup. The dashboard usually needs more concurrency. The live booking server below still only observes.

Use one [EndpointReflex](../samples/BookingDemo/EndpointReflex.cs) per normalised endpoint. The example has two workflows. A coarse declared browser family provides context only.

- Feed `LearnConfirmed` one peak per independently confirmed legitimate visit. The last 100 per workflow supply the 95th percentiles. The caller owns the labels. Never feed raw decisions back as confirmation.
- Inspect `Snapshot` and trial decisions before calling `SetEnabled(true)`. This example requires 20 visits in each workflow. That is a demonstration threshold. Use `SetEnabled(false)` to go back to observation.
- `Decide` reads a published table. It never updates it. Further confirmed visits can change the table while the reflex is active.

### Public User-Agent data

The demo ships a [small set of examples](../fixtures/crawler-user-agents.json) extracted from the `instances` arrays in [crawler-user-agents](https://github.com/monperrus/crawler-user-agents/tree/c108755765865c723a00c167d3e1bc8ea748573c) ([MIT notice](../fixtures/crawler-user-agents.LICENSE)). To run with the entire pinned file, download it separately.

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

Reference [`src/Reflex`](../src/Reflex) and include the [sample ASP.NET adapter](../samples/BookingDemo/AspNetTrafficReview.cs). Create a `TrafficReview` with the site or workflow’s reviewed transitions and allowed response labels. Mount the middleware in the part of the application pipeline that serves that scope. [`fixtures/booking-policy.json`](../fixtures/booking-policy.json) shows a concrete policy. Call `UseTrafficReview` after `UseRouting` so the middleware can read the server-selected route template. [ASP.NET Core routing](https://learn.microsoft.com/en-us/aspnet/core/fundamentals/routing?view=aspnetcore-10.0)

Pass a function that returns an application-validated visit reference, or `null` for an unlinked request. Emit an outcome from the handler that knows which response was sent, for example `context.Features.Set(new AppOutcome("customer", "customer-appointment"))`. Use coarse labels and include legitimate denial or error classes in the rule when the handler emits them. The application owns authentication, authorization, and response construction.

The collector keeps one recent route per visit and counts pairs on arrival. Expired, evicted, and untracked predecessor routes leave a gap. Live counts are in memory and the reviewed baseline stays fixed. A rare transition is context for a reviewer. A response class outside the configured allow-list is the finding.

## Replay format

Provide one JSON object per line, ordered as the events were observed. An `arrival` carries a unique `requestId`, an optional trusted `visitId`, and a stable `route` key such as `GET /api/appointments/{id}`. A `response` refers to that request ID and may supply a `role` and `responseClass` together. Request IDs join exchanges. Visit IDs group observed routes. Prepare route keys from the app’s routing metadata or normalize the paths before replaying logs. [StyloBot route normalizer](https://github.com/scottgal/stylobot/blob/577db7f2/src/Mostlylucid.BotDetection/Markov/PathNormalizer.cs)

## Two small optional observations

Cloudflare can [set a request header](https://developers.cloudflare.com/rules/transform/request-header-modification/reference/fields-functions/) on every request. Overwrite `X-Reflex-Verified-Bot` with the dynamic expression `to_string(cf.client.bot)`. Only use this on a trusted ingress that enforces the overwrite. Pass the result to `EdgeObservation.VerifiedBot`. Missing or untrusted evidence stays unknown. A false value does not establish a human visitor. This optional signal never changes admission.

[OperationCheck](../src/Reflex/OperationCheck.cs) illustrates one application invariant. Call it in order for one operation, resource and access decision, even if several requests contribute. Give each independent item its own instance. Close it on completion, expiry or a fresh access decision. A restricted result prepared after denial should be withheld by the handler before it writes. A result already sent requires investigation. The helper returns findings only. The app owns authorisation, correlation, sequencing and enforcement.

## Optional Stylo.Bot replay

With a sibling `../stylobot` checkout, run these after publishing the native proxy.

```bash
dotnet build tests/Bdf
python3 tests/proxy.py src/Reflex.Proxy/bin/native/reflex-proxy --bdf
```

The optional test links [Stylo.Bot’s BdfRunner](https://github.com/scottgal/stylobot/blob/041a5df26b3f2eab189828a58d6d1101f1d3c78f/src/Mostlylucid.BotDetection/Behavioral/BdfRunner.cs) and its models from that checkout. No Stylo.Bot dependency ships with the proxy. [The local scenario](../tests/Bdf/booking.bdf.json) uses the runner’s phase format. The separate Stylo.Bot dashboard replay format with a top-level `requests` array is incompatible.

Three sequential GETs run against the loopback proxy at each stage. The harness holds requests open at a synthetic origin to create overlap. It checks both HTTP status and how many requests actually arrived. Observation should forward every request. With enforcement on, expect 200 when quiet, 429 for a visit above its peak under pressure, 503 for a fresh visit at capacity and 200 again after release. This tests admission and recovery. It does not establish human or machine classification accuracy.
