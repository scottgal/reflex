using System.Text.Json;
using MinimalWaf;

namespace BookingDemo;

public static class BookingReplay
{
    public static void Run(TextReader input, TrafficReview review, Action<ResponseAssessment> report)
    {
        var pending = new Dictionary<string, RequestObservation>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var lineNumber = 0;
        while (input.ReadLine() is { } line)
        {
            lineNumber++;
            if (string.IsNullOrWhiteSpace(line)) continue;

            ReplayEvent? item;
            try
            {
                item = JsonSerializer.Deserialize<ReplayEvent>(line, BookingScenario.Json);
            }
            catch (JsonException ex)
            {
                throw new FormatException($"Invalid replay JSON on line {lineNumber}.", ex);
            }
            if (item is null || string.IsNullOrWhiteSpace(item.RequestId))
                throw new FormatException($"Missing request ID on line {lineNumber}.");

            switch (item.Event)
            {
                case "arrival":
                    if (!seen.Add(item.RequestId))
                        throw new FormatException($"Repeated arrival on line {lineNumber}.");
                    if (pending.Count >= 4096)
                        throw new FormatException($"Too many unfinished requests on line {lineNumber}.");
                    pending.Add(item.RequestId, review.Arrive(item.RequestId, item.Route, item.VisitId));
                    break;
                case "response":
                    if (!pending.Remove(item.RequestId, out var observation))
                        throw new FormatException($"Response without a pending request on line {lineNumber}.");
                    if (string.IsNullOrWhiteSpace(item.Role) != string.IsNullOrWhiteSpace(item.ResponseClass))
                        throw new FormatException($"Incomplete application outcome on line {lineNumber}.");
                    var outcome = string.IsNullOrWhiteSpace(item.Role) ? null : new AppOutcome(item.Role, item.ResponseClass!);
                    var assessment = review.Complete(observation, outcome);
                    if (assessment.Route is not null) report(assessment);
                    break;
                default:
                    throw new FormatException($"Expected arrival or response on line {lineNumber}.");
            }
        }
        if (pending.Count != 0) throw new FormatException("The replay ended with unfinished requests.");
    }

    private sealed record ReplayEvent(string Event, string RequestId, string? VisitId = null, string? Route = null,
        string? Role = null, string? ResponseClass = null);
}
