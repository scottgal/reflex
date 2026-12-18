# Would I enable this reflex?

Run [discovery.py](discovery.py) first to verify discovery without any route configuration. Compare the observed methods, paths and response types with what your app serves. Check for routes incorrectly merged or split, missing traffic, and shared client IPs. Review rare routes before deciding which ones have enough evidence.

For the worked booking example, start with one endpoint and the work you want to preserve. Here a customer should still be able to open an appointment while a dashboard refreshes. Check the rate summary first. The IP budget can cause 429 and the appointment or global budget can cause 503. The separate concurrency summary counts visit deferrals (429) and a full appointment pool (503). Preview assigns each refusal to the first limit hit. Use the headline total across all routes. An above-peak lookup is an observation and may still be served.

## 1. Does the sample represent the site?

The example uses trusted workflow labels. Run `learn` over reviewed traffic. Count one peak per linked visit in each workflow. These are synthetic acceptance fixtures from [the loopback test](proxy.py), not recommended limits.

| Workflow | Visits | Peak histogram (peak × visits) | Median | p95 | Max | Above p95 |
|---|---:|---|---:|---:|---:|---:|
| Customer | 40 | 1 × 33, 2 × 6, 5 × 1 | 1 | 2 | 5 | 1 |
| Dashboard | 20 | 4 × 12, 6 × 8 | 4 | 6 | 6 | 0 |

Check the number of unlabelled and outside-sample **requests** too. The first 100 linked visits per group could all come from a quiet period. Compare a second window containing a rush, a scheduled refresh and the latest client release. Keep a label for the deployment and capture period alongside the reviewed file. The proxy checks the origin and grouping mode. It cannot identify an application release.

Twenty visits lets the software compute a proposal. A single extra busy visit can still move the 19th ordered value. A pooled cookie sample cannot distinguish a human from a machine. If a mixed distribution hides a real workflow difference, establish reliable app labels before splitting it.

## 2. What would change for customers?

Run `observe` on separate traffic. Report assessed / total requests, above-peak count, proposed 429 and proposed 503 separately. A request can exceed the peak while being admitted. A request with missing context can still hit the global cap. The two refusal counts are mutually exclusive.

Replay with the proposed policy and compare with enforcement in the local harness. Review the outcome at the origin as well as the status received by the caller. The [BDF test](Bdf/booking.bdf.json) repeats exactly the same three sequential reads. The harness controls outstanding work independently.

| Condition | Observe | Enable | Origin sees when enabled |
|---|---|---|---:|
| Quiet | 200 | 200 | 3 |
| Eight busy, same visit above peak | 200 | 429 | 0 |
| Ten busy, same visit above peak | 200 | 429 | 0 |
| Ten busy, fresh visit | 200 | 503 | 0 |
| Work released | 200 | 200 | 3 |

These counts show that the rule behaves as specified. To measure harm, review labelled legitimate visits and count how many would be interrupted, how many finish their booking and how long they wait. Compare with the same workload without enforcement. Reflex does not yet measure booking completion or latency. Agree an acceptable impact before switching on. A deferred request is not evidence of malicious intent.

### Compare two candidate limits

Run `python3 tests/proxy.py src/Reflex.Proxy/bin/native/reflex-proxy --holdout` after publishing. Add `--bdf` to run the optional Stylo.Bot checks in the same session. [The fixture](holdout.json) labels eight separate visits before the run. Its `own` count is how many requests from that visit are still running. The `others` count is work held open by unrelated visits. Only the test harness knows which final lookups are redundant.

| Customer limit | Legitimate first attempts served | Legitimate 429 | Legitimate 503 | Legitimate served after one retry or sooner | Redundant lookups deferred |
|---|---:|---:|---:|---:|---:|
| Observation | 6/6 | 0 | 0 | 6/6 | 0/2 |
| Learned p95 of 2 | 4/6 | 1 | 1 | 6/6 | 2/2 |
| Alternative of 3 | 5/6 | 0 | 1 | 6/6 | 1/2 |

In both enforced runs the capacity refusal occurs when ten other requests are running. Changing the visit limit cannot recover that place. The retry test waits one second after releasing all work and checks the response body. It establishes that the lookup can succeed after recovery. It says nothing about a customer waiting that long or completing a booking.

Compare “busy comparison” and “redundant fetch”. Both have two outstanding customer lookups and six other active requests. Their intended outcomes differ. Changing the threshold moves both together. The holdout harness also checks whether the same visit already has the exact target in flight. That distinguishes a comparison of different times from a redundant refresh. It also flags a legitimate second tab opening the same appointment. This signal stays in the harness.

This is a deliberately constructed boundary test. The proportions are not population estimates. Once we use these cases to choose a policy, reserve a fresh set for evaluating the choice.

## 3. Where did an unexpected payload appear?

The [offline shape experiment](Checks/PayloadShape.cs) uses [one explicit policy](../fixtures/appointment-shape.json) and runs under `dotnet run --project tests/Checks`. The proxy never buffers live bodies. The example checks only the top-level shape of a successful JSON appointment response. The request, a denial and a different endpoint are outside its scope.

| Observation | Finding | Review |
|---|---|---|
| Expected fields in a different order | `match` | None |
| Known numeric field becomes text | `type:$.id` | Check client and server versions |
| Required field disappears | `missing:$.fixture` | Check the response contract |
| Known staff field appears | `review:$.staffNotes` | Check the application's access decision |
| Unrecognised key appears | `extra:$` | Review the parent object without copying arbitrary keys |
| Invalid JSON, duplicate fields or over budget | `invalid` or `oversize` | Count separately from successfully inspected responses |

The example returns the first finding, prioritising the named review field. To take this live, prefer an app-supplied response class where possible. For each scoped rule, show how many messages were eligible, inspected, skipped and flagged. Retain direction, endpoint template, status, reviewed field path, reason and a short-lived correlation reference. Keep values and unrecognised key names out. A new field can be a release change. A permission violation requires application evidence regardless of frequency.

## 4. Does a change persist?

The standalone site in [discovery.py](discovery.py) first serves documentation pages one at a time. In both preview and enforcement it then serves 21 successful single requests and three pairs. One separate failed request contributes no sample. The recent burst p95 rises to two. The test checks that both policy files stay byte-for-byte unchanged. A JSON response on the same page and a new path appear separately in the shutdown report.

[The deterministic checks](Checks/Program.cs) also exercise an isolated extreme peak, a sustained change after 100 samples and recovery. One change notice can be transient. The estimator sees only forwarded work, so enforcement can hide demand. Compare a preview with the admission counts and application evidence before changing a limit.
