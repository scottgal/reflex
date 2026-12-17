using Microsoft.Extensions.Logging.Abstractions;
using Mostlylucid.BotDetection.Behavioral;

var runner = new BdfRunner(new LocalClient(), NullLogger<BdfRunner>.Instance);
var scenario = await runner.LoadScenarioAsync(Path.Combine(AppContext.BaseDirectory, "booking.bdf.json"));
if (args is [_, "fresh"])
{
    var headers = new Dictionary<string, string>(scenario.Client.Headers!)
    {
        ["Cookie"] = "booking-visit=G",
        ["X-Reflex-Visit"] = "G"
    };
    scenario = scenario with { Client = scenario.Client with { Headers = headers } };
}
var replay = await runner.RunScenarioAsync(scenario, "http://127.0.0.1:8090");
var statuses = replay.PhaseResults.SelectMany(phase => phase.Requests).Select(r => r.StatusCode).ToArray();
// Check every status directly. The referenced runner currently returns true for ExpectationMet.
Console.WriteLine(string.Join(",", statuses));
return statuses.Length == 3 && statuses.All(s => s == int.Parse(args[0])) ? 0 : 1;

sealed class LocalClient : IHttpClientFactory
{
    public HttpClient CreateClient(string name) => new(new HttpClientHandler
    {
        UseCookies = false, UseProxy = false, AllowAutoRedirect = false
    }) { Timeout = TimeSpan.FromSeconds(3) };
}
