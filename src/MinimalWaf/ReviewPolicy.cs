namespace MinimalWaf;

public sealed record ReviewedTransition(string From, string To, long Count);

public sealed record ResponseRule(string Route, string Role, string[] AllowedClasses);

/// <summary>A reviewed baseline and response rules for one site or workflow.</summary>
public sealed record ReviewPolicy(ReviewedTransition[] Transitions, ResponseRule[] Responses);

public sealed record RouteFrequency(string From, string To, long Count, long Departures);

public sealed record AppOutcome(string Role, string ResponseClass);

public sealed record RequestObservation(string RequestId, string? Route, RouteFrequency? Baseline);

public enum ResponseDecision { Unassessed, Observe, Review }

public sealed record ResponseAssessment(
    string RequestId, string? Route, RouteFrequency? Baseline,
    ResponseDecision Decision, AppOutcome? Outcome, string? Reason);
