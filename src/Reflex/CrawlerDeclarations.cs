using System.Text.Json;

namespace Reflex;

public enum DeclaredFamily { Other, Desktop, Mobile, ListedCrawler }

/// <summary>Offline example strings only. A match is a declaration, never a verified identity.</summary>
public sealed class CrawlerDeclarations
{
    private readonly HashSet<string> _examples = new(StringComparer.Ordinal);

    public CrawlerDeclarations(Stream data)
    {
        using var list = JsonDocument.Parse(data);
        foreach (var item in list.RootElement.EnumerateArray())
        {
            if (!item.TryGetProperty("instances", out var examples) || examples.ValueKind != JsonValueKind.Array)
                continue;
            foreach (var example in examples.EnumerateArray())
                if (example.ValueKind == JsonValueKind.String && example.GetString() is { Length: > 0 } value)
                    _examples.Add(value);
        }
    }

    public DeclaredFamily Match(string? userAgent) =>
        userAgent is not null && _examples.Contains(userAgent) ? DeclaredFamily.ListedCrawler : DeclaredFamily.Other;
}

public static class EdgeObservation
{
    // The host must authenticate the ingress and ensure the edge replaces the header.
    public static bool? VerifiedBot(bool trustedIngress, string? header) =>
        trustedIngress && bool.TryParse(header, out var value) ? value : null;
}
