namespace MinimalWaf;

/// <summary>Counts route pairs on arrival and evaluates trusted outcomes on completion.</summary>
public sealed class TrafficReview
{
    private readonly TimeProvider _clock;
    private readonly TimeSpan _visitTimeout;
    private readonly int _maxVisits;
    private readonly HashSet<string> _routes;
    private readonly Dictionary<(string From, string To), long> _baseline;
    private readonly Dictionary<string, long> _departures;
    private readonly Dictionary<(string Route, string Role), HashSet<string>> _responseRules;

    private readonly Lock _gate = new();
    private readonly LinkedList<Visit> _recentVisits = new();
    private readonly Dictionary<string, LinkedListNode<Visit>> _visits = new(StringComparer.Ordinal);
    private readonly Dictionary<(string From, string To), long> _observed = new();

    public TrafficReview(ReviewPolicy policy, int maxVisits = 1024, TimeSpan? visitTimeout = null, TimeProvider? clock = null)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxVisits);
        _visitTimeout = visitTimeout ?? TimeSpan.FromMinutes(15);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(_visitTimeout, TimeSpan.Zero);
        _maxVisits = maxVisits;
        _clock = clock ?? TimeProvider.System;

        if (policy.Transitions.Any(pair => pair.Count <= 0 || string.IsNullOrWhiteSpace(pair.From) || string.IsNullOrWhiteSpace(pair.To))
            || policy.Responses.Any(rule => string.IsNullOrWhiteSpace(rule.Route) || string.IsNullOrWhiteSpace(rule.Role)
                || rule.AllowedClasses.Length == 0 || rule.AllowedClasses.Any(string.IsNullOrWhiteSpace)))
            throw new ArgumentException("Policy routes, roles, response classes and transition counts must be populated.", nameof(policy));

        _baseline = policy.Transitions.ToDictionary(pair => (pair.From, pair.To), pair => pair.Count);
        _departures = policy.Transitions.GroupBy(pair => pair.From).ToDictionary(group => group.Key, group => group.Sum(pair => pair.Count));
        _responseRules = policy.Responses.ToDictionary(rule => (rule.Route, rule.Role),
            rule => rule.AllowedClasses.ToHashSet(StringComparer.Ordinal));
        _routes = policy.Transitions.SelectMany(pair => new[] { pair.From, pair.To })
            .Concat(policy.Responses.Select(rule => rule.Route)).ToHashSet(StringComparer.Ordinal);
    }

    public RequestObservation Arrive(string requestId, string? route, string? trustedVisitId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(requestId);
        if (route is not null && !_routes.Contains(route)) route = null;
        if (string.IsNullOrWhiteSpace(trustedVisitId) || trustedVisitId.Length > 128)
            return new(requestId, route, null);

        lock (_gate)
        {
            var now = _clock.GetTimestamp();
            string? from = null;
            if (_visits.Remove(trustedVisitId, out var previous))
            {
                _recentVisits.Remove(previous);
                if (_clock.GetElapsedTime(previous.Value.Arrival, now) < _visitTimeout)
                    from = previous.Value.Route;
            }

            // A linked request on an untracked route breaks the observed sequence.
            if (route is null) return new(requestId, null, null);

            if (_visits.Count == _maxVisits)
            {
                _visits.Remove(_recentVisits.First!.Value.Id);
                _recentVisits.RemoveFirst();
            }
            _visits.Add(trustedVisitId, _recentVisits.AddLast(new Visit(trustedVisitId, route, now)));

            if (from is null) return new(requestId, route, null);

            var pair = (from, route);
            _observed[pair] = _observed.GetValueOrDefault(pair) + 1;
            var frequency = _departures.TryGetValue(from, out var departures)
                ? new RouteFrequency(from, route, _baseline.GetValueOrDefault(pair), departures)
                : null;
            return new(requestId, route, frequency);
        }
    }

    public ResponseAssessment Complete(RequestObservation request, AppOutcome? outcome)
    {
        var decision = ResponseDecision.Unassessed;
        if (request.Route is { } route && outcome is not null && !string.IsNullOrWhiteSpace(outcome.ResponseClass)
            && _responseRules.TryGetValue((route, outcome.Role), out var allowed))
            decision = allowed.Contains(outcome.ResponseClass) ? ResponseDecision.Observe : ResponseDecision.Review;

        // Emit application labels only when they address a configured rule.
        return new(request.RequestId, request.Route, request.Baseline, decision,
            decision == ResponseDecision.Unassessed ? null : outcome,
            decision == ResponseDecision.Review ? "unexpected-response-class" : null);
    }

    public long ObservedCount(string from, string to)
    {
        lock (_gate)
            return _observed.GetValueOrDefault((from, to));
    }

    private sealed record Visit(string Id, string Route, long Arrival);
}
