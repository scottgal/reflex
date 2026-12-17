namespace Reflex;

public enum Workflow { Customer, Dashboard, Unclassified }
public enum DeclaredFamily { Other, Desktop, Mobile, ListedCrawler }
public enum ReflexAction { Unassessed, Observe, Review, WouldDefer, Defer }
public readonly record struct ReflexDecision(ReflexAction Action, int? UsualPeak = null, int? DeclaredPeak = null);
public readonly record struct VisitPeak(Workflow Workflow, DeclaredFamily Family, int Peak);

// One instance per endpoint. The example's two workflows come from the app, never a header.
public sealed class EndpointReflex
{
    public const int Minimum = 20;
    public const int Window = 100;

    public static int? UsualPeak(ReadOnlySpan<int> sortedPeaks) =>
        sortedPeaks.Length < Minimum ? null : sortedPeaks[(int)Math.Ceiling(0.95 * sortedPeaks.Length) - 1];

    public static EndpointReflex FromUnclassifiedLimit(int peak)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(peak);
        var endpoint = new EndpointReflex();
        endpoint._limits[(Workflow.Unclassified, null)] = peak;
        return endpoint;
    }

    public static EndpointReflex FromReviewedLimits(int customer, int dashboard)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(customer);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(dashboard);
        var endpoint = new EndpointReflex();
        endpoint._limits[(Workflow.Customer, null)] = customer;
        endpoint._limits[(Workflow.Dashboard, null)] = dashboard;
        return endpoint;
    }

    private readonly Lock _gate = new();
    private readonly Dictionary<Workflow, Queue<VisitPeak>> _history = new();
    private volatile Dictionary<(Workflow, DeclaredFamily?), int> _limits = new();
    private volatile bool _enabled;

    public void LearnConfirmed(VisitPeak reviewed)
    {
        if (reviewed.Peak < 1 || !Enum.IsDefined(reviewed.Workflow) || !Enum.IsDefined(reviewed.Family))
            throw new ArgumentOutOfRangeException(nameof(reviewed));

        lock (_gate)
        {
            if (!_history.TryGetValue(reviewed.Workflow, out var visits))
                _history[reviewed.Workflow] = visits = new();
            if (visits.Count == Window) visits.Dequeue();
            visits.Enqueue(reviewed);

            // Publish only complete snapshots. Readers never wait for sorting.
            var next = new Dictionary<(Workflow, DeclaredFamily?), int>(_limits);
            Update(null, visits);
            foreach (var family in Enum.GetValues<DeclaredFamily>())
                Update(family, visits.Where(v => v.Family == family));

            _limits = next;

            void Update(DeclaredFamily? family, IEnumerable<VisitPeak> samples)
            {
                var peaks = samples.Select(v => v.Peak).Order().ToArray();
                var key = (reviewed.Workflow, family);
                if (UsualPeak(peaks) is int peak) next[key] = peak;
                else next.Remove(key);
            }
        }
    }

    public VisitPeak[] Snapshot(Workflow workflow)
    {
        lock (_gate) return _history.TryGetValue(workflow, out var visits) ? visits.ToArray() : [];
    }

    public bool SetEnabled(bool enabled)
    {
        lock (_gate)
        {
            _enabled = enabled && (_limits.ContainsKey((Workflow.Unclassified, null)) ||
                (_limits.ContainsKey((Workflow.Customer, null)) && _limits.ContainsKey((Workflow.Dashboard, null))));
            return _enabled;
        }
    }

    public ReflexDecision Decide(Workflow? workflow, DeclaredFamily family, int? visitInFlight, bool underPressure)
    {
        if (visitInFlight < 0) throw new ArgumentOutOfRangeException(nameof(visitInFlight));
        var enabled = _enabled;
        var limits = _limits;
        if (workflow is not { } known || visitInFlight is null || !limits.TryGetValue((known, null), out var peak))
            return new(ReflexAction.Unassessed);

        int? declared = limits.TryGetValue((known, family), out var limit) ? limit : null;
        var action = ReflexAction.Observe;
        if (visitInFlight >= peak)
            action = !underPressure ? ReflexAction.Review :
                enabled ? ReflexAction.Defer : ReflexAction.WouldDefer;
        return new(action, peak, declared);
    }
}
