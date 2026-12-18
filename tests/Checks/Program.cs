using System.Net;
using System.Threading.Channels;
using BookingDemo;
using Reflex;

const string Calendar = "GET /calendar";
const string Appointment = "GET /api/appointments/{id}";

CheckBursts();
BaselineEvidence.Check();
CheckRates();
PayloadShape.Check();
CheckOperation();
CheckReflex();
CheckReplay();
CheckVisitBoundaries();
await CheckLiveAppAsync();
Console.WriteLine("Passed payload shape, reflex, replay, visit boundaries, and the live out-of-order booking check.");

void CheckBursts()
{
    var baseline = new BurstBaseline();
    for (var i = 0; i < 19; i++) baseline.Record(1);
    Check(baseline.UsualPeak == null, "No burst estimate before warmup.");
    baseline.Record(2);
    Check(baseline.UsualPeak == 1, "Use nearest rank for warmup.");
    for (var i = 0; i < 100; i++) baseline.Record(1);
    baseline.Record(1000);
    Check(baseline.UsualPeak == 1, "A single large peak must not displace a stable baseline.");
    for (var i = 0; i < 20; i++) baseline.Record(3);
    Check(baseline.UsualPeak == 3, "Follow sustained change after the original sample window.");
    for (var i = 0; i < 120; i++) baseline.Record(1);
    Check(baseline.UsualPeak == 1, "Return to the original level when busy bursts age out.");
    for (var i = 0; i < 5; i++) baseline.Record(int.MaxValue);
    Check(baseline.UsualPeak == BurstBaseline.Overflow, "Represent the upper tail as a lower bound.");
}

void CheckRates()
{
    var clock = new ManualClock();
    var rates = new RequestRates(new RateLimits(2, 3, 4), clock);
    var first = IPAddress.Loopback;
    var second = IPAddress.Parse("192.0.2.2");
    var third = IPAddress.Parse("192.0.2.3");
    Check(rates.Check(first, "GET /one") == RateLimitHit.None && rates.Check(first, "GET /one") == RateLimitHit.None,
        "Allow the exact IP budget.");
    Check(rates.Check(first.MapToIPv6(), null) == RateLimitHit.Ip, "Share an IP across routes and formats.");
    Check(rates.Check(second, "GET /one") == RateLimitHit.None, "A refusal must leave room for another client.");
    Check(rates.Check(third, "GET /one") == RateLimitHit.Endpoint, "Endpoint limit spans visits.");
    Check(rates.Check(third, "POST /two") == RateLimitHit.None, "Calendar remains available.");
    Check(rates.Check(second, null) == RateLimitHit.Global, "Global rate includes calendar.");
    clock.Advance(TimeSpan.FromSeconds(1));
    Check(rates.Check(first, "GET /one") == RateLimitHit.None, "New window resets all three limits.");
    Check(rates.Snapshot() == new RateSnapshot(8, 3, 4, 7, false),
        "Keep arrival peaks across windows, including refusals.");
    var bounded = new RequestRates(new RateLimits(2, 1, 2), clock);
    bounded.Check(first, "GET /one");
    bounded.Check(second, "GET /one");
    Check(bounded.Check(third, "POST /two") == RateLimitHit.None && bounded.Snapshot().IpSampleLimited,
        "A full measurement sample must not interfere with admission.");
    var parallel = new RequestRates(new RateLimits(10, 10, 10), clock);
    var admitted = 0;
    Parallel.For(0, 100, _ =>
    {
        if (parallel.Check(first, "GET /one") == RateLimitHit.None) Interlocked.Increment(ref admitted);
    });
    Check(parallel.Snapshot() == new RateSnapshot(100, 100, 100, 100, false), "Count simultaneous arrivals.");
    Check(admitted == 10, "Concurrent checks must not overspend a window.");
}

void CheckOperation()
{
    foreach (var next in new[] { "A", "B" })
    {
        var operation = new OperationCheck();
        Check(operation.Record("A", AppFact.AccessDenied) == OperationFinding.None, "Denial is ordinary.");
        Check(operation.Record(next, AppFact.RestrictedResultPrepared) == OperationFinding.Withhold &&
              operation.DeniedOn == "A", "Tie the result to the original denial.");
        Check(operation.Record(next, AppFact.RestrictedResultSent) == OperationFinding.Investigate,
            "Cannot retract a sent result.");
        Check(new OperationCheck().Record(next, AppFact.RestrictedResultPrepared) == OperationFinding.None,
            "Another operation in the same request has independent state.");
    }
    Check(EdgeObservation.VerifiedBot(false, "true") is null &&
          EdgeObservation.VerifiedBot(true, null) is null &&
          EdgeObservation.VerifiedBot(true, "true,false") is null &&
          EdgeObservation.VerifiedBot(true, "false") is false &&
          EdgeObservation.VerifiedBot(true, "true") is true, "Separate edge evidence from declared UA.");
}

void CheckReflex()
{
    using var data = File.OpenRead(BookingScenario.Fixture("crawler-user-agents.json"));
    var agents = new CrawlerDeclarations(data);
    const string listed = "Googlebot/2.1 (+http://www.google.com/bot.html)";
    Check(agents.Match(listed) == DeclaredFamily.ListedCrawler && agents.Match(listed + " extra") == DeclaredFamily.Other
        && agents.Match(null) == DeclaredFamily.Other, "Only exact declarations match.");
    var policy = ReflexDemo.Learn();
    const Workflow customer = Workflow.Customer;
    const DeclaredFamily desktop = DeclaredFamily.Desktop;
    Check(policy.Decide(customer, desktop, 2, true).Action == ReflexAction.WouldDefer, "Default to shadow.");
    Check(policy.SetEnabled(true), "Both groups have enough observations.");
    Check(policy.Decide(customer, desktop, 1, true) == new ReflexDecision(ReflexAction.Observe, 2, 2),
        "The second request fits the reviewed customer peak.");
    Check(policy.Decide(customer, DeclaredFamily.Mobile, 1, true) == new ReflexDecision(ReflexAction.Observe, 2, 1),
        "A narrower declared group must not cause a deferral.");
    foreach (var family in Enum.GetValues<DeclaredFamily>())
        Check(policy.Decide(customer, family, 2, true).Action == ReflexAction.Defer, "Busy burst.");
    Check(policy.Decide(customer, desktop, 2, false).Action == ReflexAction.Review, "Pressure cleared.");
    Check(policy.Decide(Workflow.Dashboard, desktop, 2, true).Action == ReflexAction.Observe, "Dashboard.");
    Check(policy.Decide(customer, desktop, null, true).Action == ReflexAction.Unassessed, "Missing visit.");
    Check(policy.Decide(null, desktop, 2, true).Action == ReflexAction.Unassessed, "Unknown workflow.");
    for (var i = 0; i < 1000; i++) policy.Decide(customer, desktop, 50, true);
    Check(policy.Snapshot(customer).Length == 40 && policy.Decide(customer, desktop, 2, true).UsualPeak == 2,
        "Traffic cannot label itself as normal.");
    var other = new EndpointReflex();
    for (var i = 0; i < 19; i++) other.LearnConfirmed(new(customer, desktop, 1));
    Check(!other.SetEnabled(true) && other.Decide(customer, desktop, 2, true).Action == ReflexAction.Unassessed,
        "Separate cold endpoint.");
    other.LearnConfirmed(new(customer, desktop, 1));
    Check(!other.SetEnabled(true), "Missing dashboard baseline.");
    for (var i = 0; i < 100; i++) policy.LearnConfirmed(new(customer, DeclaredFamily.Mobile, 3));
    Check(policy.Snapshot(customer).Length == 100 &&
          policy.Decide(customer, desktop, 2, true) == new ReflexDecision(ReflexAction.Observe, 3, null),
        "Reviewed visits update the active baseline and expire stale family evidence.");
    Check(policy.Decide(customer, desktop, 3, true).Action == ReflexAction.Defer, "Still enabled.");
    policy.SetEnabled(false);
    Check(policy.Decide(customer, desktop, 3, true).Action == ReflexAction.WouldDefer, "Back to shadow.");
}

void CheckReplay()
{
    using var replay = File.OpenText(BookingScenario.Fixture("booking-replay.jsonl"));
    var review = BookingScenario.CreateReview();
    var assessments = new List<ResponseAssessment>();
    BookingReplay.Run(replay, review, assessments.Add);

    var appointments = assessments.Where(assessment => assessment.Route == Appointment).ToArray();
    CheckAppointments(appointments);
    Check(appointments[0].RequestId == "appointment-b" && appointments[1].RequestId == "appointment-a",
        "Replay must join each result by request ID while preserving completion order.");
    Check(review.ObservedCount(Calendar, Appointment) == 2, "Expected two transitions counted on arrival.");
    Check(assessments.Where(item => item.Route == Calendar).All(item => item.Decision == ResponseDecision.Unassessed),
        "Missing app outcomes must stay unassessed.");

    using var unmatched = new StringReader("""{"event":"response","requestId":"missing"}""");
    try
    {
        BookingReplay.Run(unmatched, BookingScenario.CreateReview(), _ => { });
        throw new InvalidOperationException("Replay accepted a response with no matching request.");
    }
    catch (FormatException)
    {
        // Expected for a malformed exchange stream.
    }
}

void CheckVisitBoundaries()
{
    var clock = new ManualClock();
    var policy = new ReviewPolicy([new(Calendar, Appointment, 100)], [new(Appointment, "customer", ["customer-appointment"])]);
    var review = new TrafficReview(policy, maxVisits: 1, visitTimeout: TimeSpan.FromMinutes(1), clock: clock);
    review.Arrive("first-calendar", Calendar, "first");
    review.Arrive("other-calendar", Calendar, "other");
    Check(review.Arrive("first-appointment", Appointment, "first").Baseline is null,
        "Evicted visits must start a new observed sequence.");

    review.Arrive("expired-calendar", Calendar, "expired");
    clock.Advance(TimeSpan.FromMinutes(1));
    Check(review.Arrive("expired-appointment", Appointment, "expired").Baseline is null,
        "Expired visits must start a new observed sequence.");

    review.Arrive("gap-calendar", Calendar, "gap");
    review.Arrive("gap-request", "GET /untracked", "gap");
    Check(review.Arrive("gap-appointment", Appointment, "gap").Baseline is null,
        "An untracked request must break the observed visit sequence.");

    var unlinked = review.Arrive("unlinked-appointment", Appointment, trustedVisitId: null);
    Check(unlinked.Baseline is null && review.Complete(unlinked, new("customer", "staff-appointment")).Decision == ResponseDecision.Review,
        "A trusted app outcome must be assessable without visit history.");
    Check(review.ObservedCount(Calendar, Appointment) == 0, "Missing predecessors must not add transitions.");
}

async Task CheckLiveAppAsync()
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
    var ct = timeout.Token;
    var firstArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var reports = Channel.CreateUnbounded<ResponseAssessment>();
    var review = BookingScenario.CreateReview();
    await using var app = BookingScenario.Build(review, assessment => reports.Writer.TryWrite(assessment), port: 0,
        beforeAppointmentResponse: async (id, requestAborted) =>
        {
            if (id == 123)
            {
                firstArrived.TrySetResult();
                await releaseFirst.Task.WaitAsync(requestAborted);
            }
        });
    await app.StartAsync(ct);
    var address = new Uri(app.Urls.Single());
    using var first = new HttpClient(new HttpClientHandler { CookieContainer = new CookieContainer() }) { BaseAddress = address };
    using var second = new HttpClient(new HttpClientHandler { CookieContainer = new CookieContainer() }) { BaseAddress = address };
    await StartVisitAsync(first, ct);
    await StartVisitAsync(second, ct);

    var firstReply = first.GetAsync("/api/appointments/123", ct);
    try
    {
        await firstArrived.Task.WaitAsync(ct);
        Check(review.ObservedCount(Calendar, Appointment) == 1, "The first transition must exist while its response is still pending.");

        using var secondRequest = new HttpRequestMessage(HttpMethod.Get, "/api/appointments/456?role=staff");
        secondRequest.Headers.Add("X-Response-Class", "customer-appointment");
        using var secondReply = await second.SendAsync(secondRequest, ct);
        secondReply.EnsureSuccessStatusCode();
        Check(!firstReply.IsCompleted, "The second response must finish before the first response.");
        var secondAssessment = await NextAppointmentAsync(reports.Reader, ct);
        Check(secondAssessment.Decision == ResponseDecision.Review, "Only app-supplied outcome evidence should determine the finding.");

        releaseFirst.TrySetResult();
        using var normalReply = await firstReply;
        normalReply.EnsureSuccessStatusCode();
        var firstAssessment = await NextAppointmentAsync(reports.Reader, ct);
        CheckAppointments([secondAssessment, firstAssessment]);
        Check(secondAssessment.RequestId != firstAssessment.RequestId, "Overlapping requests must retain separate observations.");
        Check(review.ObservedCount(Calendar, Appointment) == 2, "Completion order must not change the live counts.");

        // An invalid cookie cannot establish continuity, even when the server observes two requests.
        var cookies = new CookieContainer();
        cookies.Add(address, new Cookie("booking-visit", "not-issued-by-this-host"));
        using var unlinked = new HttpClient(new HttpClientHandler { CookieContainer = cookies }) { BaseAddress = address };
        using var calendar = await unlinked.GetAsync("/calendar", ct);
        calendar.EnsureSuccessStatusCode();
        using var appointment = await unlinked.GetAsync("/api/appointments/456", ct);
        appointment.EnsureSuccessStatusCode();
        var unlinkedAssessment = await NextAppointmentAsync(reports.Reader, ct);
        Check(unlinkedAssessment.Baseline is null && unlinkedAssessment.Decision == ResponseDecision.Review,
            "An invalid visit token must leave the exchange unlinked while its trusted outcome remains assessable.");
        Check(review.ObservedCount(Calendar, Appointment) == 2, "An unlinked visit must not contribute transitions.");
    }
    finally
    {
        releaseFirst.TrySetResult();
        await app.StopAsync(CancellationToken.None);
    }
}

static async Task StartVisitAsync(HttpClient client, CancellationToken ct)
{
    using var visit = await client.PostAsync("/demo/visit", content: null, ct);
    visit.EnsureSuccessStatusCode();
    using var calendar = await client.GetAsync("/calendar", ct);
    calendar.EnsureSuccessStatusCode();
}

async Task<ResponseAssessment> NextAppointmentAsync(ChannelReader<ResponseAssessment> reports, CancellationToken ct)
{
    while (true)
    {
        var assessment = await reports.ReadAsync(ct);
        if (assessment.Route == Appointment) return assessment;
    }
}

void CheckAppointments(ResponseAssessment[] assessments)
{
    Check(assessments.Length == 2, "Expected exactly two appointment assessments.");
    Check(assessments.All(item => item.Baseline == new RouteFrequency(Calendar, Appointment, 100, 1000)),
        "Both appointments must carry the same reviewed transition context.");
    Check(assessments[0].Decision == ResponseDecision.Review && assessments[0].Outcome?.ResponseClass == "staff-appointment"
        && assessments[0].Reason == "unexpected-response-class",
        "The staff-shaped outcome should be reviewed.");
    Check(assessments[1].Decision == ResponseDecision.Observe && assessments[1].Outcome?.ResponseClass == "customer-appointment",
        "The customer-shaped outcome should be observed.");
}

static void Check(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

sealed class ManualClock : TimeProvider
{
    private long _timestamp;
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() => _timestamp;
    public void Advance(TimeSpan duration) => _timestamp += duration.Ticks;
}
