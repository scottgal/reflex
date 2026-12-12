using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.DataProtection;
using MinimalWaf;

namespace BookingDemo;

public static class BookingScenario
{
    private const string VisitCookie = "booking-visit";
    private static readonly TimeSpan VisitLifetime = TimeSpan.FromMinutes(15);
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        RespectRequiredConstructorParameters = true,
        Converters = { new JsonStringEnumConverter<ResponseDecision>(JsonNamingPolicy.CamelCase) }
    };

    public static string Fixture(string name) => Path.Combine(AppContext.BaseDirectory, "fixtures", name);

    public static TrafficReview CreateReview()
    {
        var policy = JsonSerializer.Deserialize<ReviewPolicy>(File.ReadAllText(Fixture("booking-policy.json")), Json)
            ?? throw new FormatException("The booking policy is empty.");
        return new TrafficReview(policy, visitTimeout: VisitLifetime);
    }

    public static void Print(ResponseAssessment assessment) => Console.WriteLine(JsonSerializer.Serialize(assessment, Json));

    public static WebApplication Build(TrafficReview review, Action<ResponseAssessment> report, int port = 8080,
        Func<int, CancellationToken, Task>? beforeAppointmentResponse = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, port));
        builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
        var app = builder.Build();
        var visits = new EphemeralDataProtectionProvider().CreateProtector("booking-demo-visit").ToTimeLimitedDataProtector();

        app.UseRouting();
        app.UseTrafficReview(review, context => ReadVisit(context, visits), report);

        app.MapPost("/demo/visit", (HttpContext context) =>
        {
            context.Response.Cookies.Append(VisitCookie, visits.Protect(Guid.NewGuid().ToString("N"), VisitLifetime),
                new CookieOptions { HttpOnly = true, SameSite = SameSiteMode.Strict, MaxAge = VisitLifetime, Path = "/" });
            return TypedResults.NoContent();
        });
        app.MapGet("/calendar", () => TypedResults.Ok(new { fixture = "calendar" }));
        app.MapGet("/availability", () => TypedResults.Ok(new { fixture = "availability" }));
        app.MapGet("/api/appointments/{id}", async (HttpContext context, int id) =>
        {
            if (beforeAppointmentResponse is not null)
                await beforeAppointmentResponse(id, context.RequestAborted);

            // Only the simulated telemetry changes. Both responses contain synthetic IDs alone.
            context.Features.Set(new AppOutcome("customer", id == 456 ? "staff-appointment" : "customer-appointment"));
            return TypedResults.Ok(new { id, fixture = true });
        });
        return app;
    }

    private static string? ReadVisit(HttpContext context, ITimeLimitedDataProtector visits)
    {
        if (!context.Request.Cookies.TryGetValue(VisitCookie, out var cookie) || cookie.Length > 512) return null;
        try
        {
            return visits.Unprotect(cookie);
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            return null;
        }
    }
}
