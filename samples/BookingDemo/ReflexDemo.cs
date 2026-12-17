using Reflex;
using static Reflex.DeclaredFamily;
using static BookingDemo.Workflow;

namespace BookingDemo;

public static class ReflexDemo
{
    public static EndpointReflex Learn()
    {
        var endpoint = new EndpointReflex();
        // Synthetic, reviewed visits. One peak per visit to this endpoint.
        foreach (var peak in Enumerable.Repeat(1, 14).Concat(Enumerable.Repeat(2, 5)).Append(5))
            endpoint.LearnConfirmed(new(Customer, Desktop, peak));
        foreach (var peak in Enumerable.Repeat(1, 19).Append(2))
            endpoint.LearnConfirmed(new(Customer, Mobile, peak));
        foreach (var peak in Enumerable.Repeat(4, 12).Concat(Enumerable.Repeat(6, 8)))
            endpoint.LearnConfirmed(new(Dashboard, Desktop, peak));
        return endpoint;
    }

    public static void Run(bool enable, string? listPath = null)
    {
        var endpoint = Learn();
        Console.WriteLine("GET /api/appointments/{id} | reviewed peak concurrency");
        Show(Customer, "human booking");
        Show(Dashboard, "machine refresh");
        Console.WriteLine(endpoint.SetEnabled(enable) ? "Enabled" : "Observation only");

        using var data = File.OpenRead(listPath ?? BookingScenario.Fixture("crawler-user-agents.json"));
        var agents = new CrawlerDeclarations(data);
        var declared = agents.Match("Googlebot/2.1 (+http://www.google.com/bot.html)");

        // Independent snapshots of a ten-place pool. A deferral skips simulated work.
        foreach (var (workflow, family, active, busy) in new[]
        {
            (Customer, Desktop, 1, 8), (Customer, Desktop, 2, 3),
            (Customer, Desktop, 2, 8), (Customer, Mobile, 2, 8),
            (Customer, declared, 2, 8), (Dashboard, Desktop, 2, 8), (Customer, Desktop, 2, 7)
        })
        {
            var d = endpoint.Decide(workflow, family, active, busy >= 8);
            Console.Write($"{workflow} {family} next={active + 1} busy={busy}/10 {d.Action} ");
            if (d.Action == ReflexAction.Defer)
            {
                Console.WriteLine("skipped");
                continue;
            }
            Console.WriteLine("admitted");
        }

        void Show(Workflow workflow, string label)
        {
            var visits = endpoint.Snapshot(workflow);
            var counts = visits.GroupBy(v => v.Peak).OrderBy(g => g.Key).Select(g => $"{g.Key}x{g.Count()}");
            var d = endpoint.Decide(workflow, Other, 0, false);
            Console.WriteLine($"{label}: {visits.Length} visits [{string.Join(", ", counts)}] p95={d.UsualPeak}");
        }
    }
}
