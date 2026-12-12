using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MinimalWaf;

public static class AspNetTrafficReview
{
    /// <summary>Install after routing. Supply visit references and outcome labels from trusted application code.</summary>
    public static IApplicationBuilder UseTrafficReview(this IApplicationBuilder app, TrafficReview review,
        Func<HttpContext, string?> resolveVisit, Action<ResponseAssessment> report)
    {
        var logger = app.ApplicationServices.GetRequiredService<ILoggerFactory>().CreateLogger(nameof(AspNetTrafficReview));
        return app.Use(next => async context =>
        {
            var template = (context.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText;
            var route = template is null ? null : $"{context.Request.Method} /{template.TrimStart('/')}";
            string? visit = null;
            try
            {
                visit = resolveVisit(context);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Failed to resolve the visit for {RequestId}", context.TraceIdentifier);
            }
            var observation = review.Arrive(context.TraceIdentifier, route, visit);

            // Capture the request's arrival context before the endpoint runs. Completion order
            // has no effect on counts or the baseline associated with this particular request.
            await next(context);
            var assessment = review.Complete(observation, context.Features.Get<AppOutcome>());
            if (assessment.Route is null) return;

            try
            {
                report(assessment);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to report WAF assessment for {RequestId}", observation.RequestId);
            }
        });
    }
}
