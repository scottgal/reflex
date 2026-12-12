# Minimal WAF

Observe ASP.NET Core requests using route transitions and coarse outcomes supplied by the application. The same C# review logic runs against a JSONL replay and live requests. There are zero NuGet package dependencies.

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

Reference [`src/MinimalWaf`](src/MinimalWaf). Create a `TrafficReview` with the site or workflow’s reviewed transitions and allowed response labels. Mount the middleware in the part of the application pipeline that serves that scope. [`fixtures/booking-policy.json`](fixtures/booking-policy.json) shows a concrete policy. Call `UseTrafficReview` after `UseRouting` so the middleware can read the server-selected route template. [ASP.NET Core routing](https://learn.microsoft.com/en-us/aspnet/core/fundamentals/routing?view=aspnetcore-10.0)

Pass a function that returns an application-validated visit reference, or `null` for an unlinked request. Emit an outcome from the handler that knows which response was sent, for example `context.Features.Set(new AppOutcome("customer", "customer-appointment"))`. Use coarse labels and include legitimate denial or error classes in the rule when the handler emits them. The application owns authentication, authorization, and response construction.

The collector keeps one recent route per visit and counts pairs on arrival. Expired, evicted, and untracked predecessor routes leave a gap. Live counts are in memory and the reviewed baseline stays fixed. A rare transition is context for a reviewer. A response class outside the configured allow-list is the finding.

## Replay format

Provide one JSON object per line, ordered as the events were observed. An `arrival` carries a unique `requestId`, an optional trusted `visitId`, and a stable `route` key such as `GET /api/appointments/{id}`. A `response` refers to that request ID and may supply a `role` and `responseClass` together. Request IDs join exchanges. Visit IDs group observed routes. Prepare route keys from the app’s routing metadata or normalize the paths before replaying logs. [StyloBot route normalizer](https://github.com/scottgal/stylobot/blob/577db7f2/src/Mostlylucid.BotDetection/Markov/PathNormalizer.cs)
