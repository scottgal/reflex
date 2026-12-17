namespace Reflex;

public enum AppFact { AccessDenied, RestrictedResultPrepared, RestrictedResultSent }
public enum OperationFinding { None, Withhold, Investigate }

// One instance per application operation, resource and access decision.
// The application supplies facts in causal order and owns the lifetime.
public sealed class OperationCheck
{
    private string? _deniedOn;

    public OperationFinding Record(string requestId, AppFact fact)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(requestId);
        if (fact == AppFact.AccessDenied) _deniedOn ??= requestId;
        if (_deniedOn is null) return OperationFinding.None;
        return fact switch
        {
            AppFact.RestrictedResultPrepared => OperationFinding.Withhold,
            AppFact.RestrictedResultSent => OperationFinding.Investigate,
            _ => OperationFinding.None
        };
    }

    public string? DeniedOn => _deniedOn;
}
