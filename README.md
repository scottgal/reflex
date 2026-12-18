# Reflex

**Reflex is a general-purpose behavioural web application firewall (WAF) research experiment.**

Point the small NativeAOT reverse proxy at an HTTP application and use it. Reflex discovers the pages, resources and API endpoints your application serves. It learns how many requests usually overlap on each route and shows you what it would have delayed.

Once you approve a baseline and enable enforcement, Reflex can ask a client to slow down when it’s using an unusually large share of a busy endpoint. It keeps watching for changes without letting live traffic rewrite the rules.

How much protection can you get from watching ordinary HTTP traffic, without knowing the application in advance or having to decide whether the caller is a bot?

## Why learn the application?

Open a page in a browser. It may immediately fetch a stylesheet, a couple of scripts and a dozen images. Now imagine the same browser requesting a dozen PDFs that the server generates on demand.

A rate counter sees a burst of requests in both cases. I want to know **how many exports this client usually runs at once** and **how busy the export endpoint is right now**.

Suppose the usual peak is two. The client asks for a third export.

| What’s happening on that endpoint? | What the enabled proxy does |
|---|---|
| Three requests are running. There’s room. | Forwards the request and counts it as unusual. |
| Eight are running. The client already has two. | Returns `429` with a one-second retry hint. |
| Eight are running. A different client asks for its first export. | Forwards it. |
| All ten places are taken. A new client asks for its first export. | Returns `503` until capacity returns. |

Eight and ten are example pressure and capacity settings. Reflex learns the usual peak from traffic. You set how much work the endpoint can handle. Separate per-IP, per-endpoint and global rate limits also apply.

## What it learns

Point Reflex at one HTTP application and use it through the proxy. It builds an inventory from request methods, paths and response content types. There’s no route list to supply. It can recognise that `/bundle` serves CSS and keep separate histories for reading and updating the same resource.

In the [discovery test](tests/discovery.py), a client opens 40 different articles in pairs. Each URL sees a single request. Across those URLs the site handles **two requests at once, twenty times**. Reflex measures that overlap as it happens and proposes a shared baseline for the observed pages. You can inspect which paths it grouped together before approving it.

Reflex keeps measuring after approval. If the recent pattern changes, it tells you. Live traffic can’t rewrite the approved limits. [Lockdown](docs/guide.md#lockdown) lets you pin a deployment to the exact policy you reviewed.

## Try it locally

With the .NET 10 SDK, NativeAOT build tools and Python 3, run the self-contained experiment from the repository root.

```bash
dotnet publish src/Reflex.Proxy -c Release -o src/Reflex.Proxy/bin/native
proxy=src/Reflex.Proxy/bin/native/reflex-proxy
python3 tests/discovery.py "$proxy"
```

The test starts a temporary site, sends traffic through Reflex and checks what it learned. It uses loopback port 8090.

To try your own local app, start it on port 8080 or set `REFLEX_ORIGIN`. Run `"$proxy"` and browse through **http://127.0.0.1:8090**. Press Ctrl+C to save the inventory. Once a group has 20 samples, Reflex also writes a proposal.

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
