using BookingDemo;
using Reflex;

try
{
    if (args is ["reflex"] or ["reflex", "--enable"] or ["reflex", "--enable", _])
    {
        ReflexDemo.Run(args.Length >= 2, args.Length == 3 ? args[2] : null);
        return 0;
    }

    if (args.Length == 1 && args[0] == "serve")
    {
        var review = BookingScenario.CreateReview();
        await using var app = BookingScenario.Build(review, BookingScenario.Print);
        await app.RunAsync();
        return 0;
    }

    if (args.Length is 1 or 2 && args[0] == "replay")
    {
        using var input = File.OpenText(args.Length == 2 ? args[1] : BookingScenario.Fixture("booking-replay.jsonl"));
        BookingReplay.Run(input, BookingScenario.CreateReview(), BookingScenario.Print);
        return 0;
    }

    Console.Error.WriteLine("Usage: BookingDemo serve | reflex [--enable [crawler-list.json]] | replay [file.jsonl]");
    return 2;
}
catch (Exception ex) when (ex is IOException or FormatException or System.Text.Json.JsonException or ArgumentException)
{
    Console.Error.WriteLine(ex.Message);
    return 1;
}
