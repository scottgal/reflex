using System.Net;
using System.Threading.Channels;
using BookingDemo;
using MinimalWaf;

const string Calendar = "GET /calendar";
const string Appointment = "GET /api/appointments/{id}";

CheckReplay();
CheckVisitBoundaries();
await CheckLiveAppAsync();
Console.WriteLine("Passed replay, visit boundaries, and the live out-of-order booking check.");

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
