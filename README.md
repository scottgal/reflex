# Reflex

**Reflex is an experimental behavioural web application firewall (WAF).** It learns the HTTP operations your application serves and blocks large departures from an approved baseline, even when the site is idle.

Point the NativeAOT proxy at your app and use it. Reflex discovers pages, resources and API endpoints. It records methods, declared body formats and sizes, response types and the number of requests running together. Preview tells you which requests it would block and why. You review the policy before enabling it.

## What gets blocked?

In the [native test](tests/discovery.py) the site serves a documentation page and accepts small JSON updates. Here’s what happens after approval, one request at a time.

| Request | Firewall decision |
|---|---|
| Read the documentation page | Forward |
| POST to the same read-only path | Block with 403 |
| Send plain text to the JSON operation | Block with 415 |
| Declare 4,097 bytes where the reviewed ceiling is 4,096 | Block with 413 |

These checks use request metadata. They cannot establish that the contents of a JSON document are safe. Review less common operations before enabling blocking. [How the firewall decides](docs/guide.md#request-variance)

### What about paths Reflex has never seen?

After 20 successful PDF downloads from `/files/{id}/`, Reflex can flag an unexpected `.exe` there even if every filename is new. You can turn on extension blocking for that directory after review.

New proposals also include a [probe rule](docs/guide.md#path-rules) for `.env` and `.git`. Once enabled, a match gets a 403 and subsequent requests from that IP get a 429 across the site for five minutes. WordPress probes are optional. Review shared IPs carefully.

## What about a burst of requests?

Suppose one client usually runs at most two exports at once. A third can go through when there’s room. At eight busy workers the proxy can defer it with 429 while accepting the first request from another client. A ninth simultaneous request from the same client exceeds four times its usual peak and is blocked even without a pressure signal.

Reflex also counts the exact status codes returned by your application. You can [temporarily block a client on one operation](docs/guide.md#temporary-blocks) after repeated failures, for example five 401s in a minute on a login endpoint. This is opt-in. The proxy also has independent per-IP, per-endpoint and global rate limits.

## What it learns

Point Reflex at one HTTP application and use it through the proxy. It builds an inventory from request methods, paths and response content types. There’s no route list to supply. It can recognise that `/bundle` serves CSS and keep separate histories for reading and updating the same resource.

In the [discovery test](tests/discovery.py), a client opens 40 different articles in pairs. Each URL sees a single request. Across those URLs the site handles **two requests at once, twenty times**. Reflex measures that overlap as it happens and proposes a shared baseline for the observed pages. You can inspect which paths it grouped together before approving it.

With a visit cookie or trusted visit reference, Reflex also learns [which routes usually follow each other](docs/guide.md#learning-route-transitions). It reports unfamiliar steps for review. Order alone never blocks a request. For a busy GET you can opt into [one-second backoff for unfamiliar approaches](docs/guide.md#defer-an-unfamiliar-step-under-pressure).

**Learning survives restarts.** Ten samples today and ten tomorrow reach the same 20-sample threshold. Reflex keeps its learning and rolling estimates in [SQLite](docs/guide.md#what-survives-a-restart) (`reflex.db`). You review and approve a separate JSON policy.

Reflex keeps measuring after approval. If the recent pattern changes, it tells you. Live traffic can’t rewrite the approved limits. [Lockdown](docs/guide.md#lockdown) lets you pin a deployment to the exact policy you reviewed.

## Try it locally

With the .NET 10 SDK, NativeAOT build tools, system SQLite and Python 3, run the experiment from the repository root.

```bash
dotnet publish src/Reflex.Proxy -c Release -o src/Reflex.Proxy/bin/native
proxy=src/Reflex.Proxy/bin/native/reflex-proxy
python3 tests/discovery.py "$proxy"
```

The test starts a temporary site, sends traffic through Reflex and checks what it learned. It uses loopback port 8090.

To try your own local app, start it on port 8080 or set `REFLEX_ORIGIN`. Run `"$proxy"` and browse through **http://127.0.0.1:8090**. Press Ctrl+C to save the inventory. Once a route group or file directory has 20 samples, Reflex also writes a proposal.

Run the proxy again to **preview** what it would refuse. After reviewing the results, `"$proxy" approve` saves the initial policy. Replacing it requires the reviewed proposal’s digest. Run `"$proxy" enable` to turn on enforcement.

**This is a local experiment.** By default, clients sharing an IP share a history. Route names can contain private information. Use test data and read the [operating limits](SECURITY.md) before connecting an application.

[Running and configuring Reflex](docs/guide.md) · [How to review a baseline](tests/REVIEW.md) · [Proxy source](src/Reflex.Proxy)

## Surviving the Cyber-Apocalypse

I built Reflex to try out the ideas in this series. For the reasoning behind the baselines, start with Part 3.

| Part | Article | What it explores |
|---|---|---|
| 1 | [How Non-AI Adaptive Protection Can Begin to Handle Intelligent Threats](https://mostlylucid.net/blog/when-the-scanner-starts-making-decisions) | How an adaptive scanner changes the cost of defending a site and where the proxy can help. |
| 2 | [Dodgy Transactions and CI/CD as a Security Feature](https://mostlylucid.net/blog/dodgy-transactions-and-cicd-as-a-security-feature) | What a successful HTTP response can hide and where to fix the underlying problem. |
| 2.5 | [What Makes This Request Unusual?](https://mostlylucid.net/blog/surviving-cyber-apocalypse-part-2-5-introductory-anomaly-detection) | How timing, navigation and resource requests give an individual request context. |
| 3 | [The New Normal](https://mostlylucid.net/blog/surviving-cyber-apocalypse-part-3-the-new-normal) | What happens to a baseline when you ship a feature that changes how customers use the site. |
| 4 | [Watching the World](https://mostlylucid.net/blog/surviving-cyber-apocalypse-part-4-watching-the-world) | How to connect requests, responses and visits when several things happen at once. |
| 4.5 | [I Can See Clearly Now](https://mostlylucid.net/blog/surviving-cyber-apocalypse-part-4-5-resolution) | How small observations accumulate until you can distinguish two behaviours. |

The [booking example](samples/BookingDemo) lets you replay the scenarios from the articles. The proxy itself has no knowledge of bookings.

## Licence

[![GNU AGPLv3 only](https://img.shields.io/badge/license-AGPLv3-blue.svg)](LICENSE)

Reflex uses [GNU AGPL version 3 only](LICENSE) (`AGPL-3.0-only`). The bundled crawler user-agent examples retain their [MIT licence](fixtures/crawler-user-agents.LICENSE).
