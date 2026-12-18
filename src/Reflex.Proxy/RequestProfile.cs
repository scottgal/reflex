using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;
using Reflex;

// Only metadata is observed. No body buffering and no retention of arbitrary media parameters.
internal sealed class RequestProfile
{
    public readonly HashSet<string> Formats = new();
    private readonly List<long> _lengths = new();
    public long Successes;
    public long? MaxDeclaredBytes;
    public bool Block;

    public static string Format(HttpRequest request)
    {
        if (request.HttpContext.Features.Get<IHttpRequestBodyDetectionFeature>()?.CanHaveBody != true)
            return "empty";
        var type = request.ContentType?.Split(';', 2)[0].Trim().ToLowerInvariant();
        return type switch
        {
            null or "" => "unspecified",
            "application/json" => "json",
            "application/x-www-form-urlencoded" => "form",
            "multipart/form-data" => "multipart",
            "text/plain" => "text",
            "application/xml" or "text/xml" => "xml",
            "application/octet-stream" => "binary",
            _ when type.EndsWith("+json", StringComparison.Ordinal) => "json",
            _ => "other"
        };
    }

    public void Record(string format, long? length)
    {
        Successes++;
        Formats.Add(format);
        if (length > 0 && _lengths.Count < EndpointBaseline.Window) _lengths.Add(length.Value);
    }

    public void Write(Utf8JsonWriter json, bool ready)
    {
        json.WriteStartObject("request");
        json.WriteNumber("successes", Successes);
        json.WriteBoolean("blockVariance", ready && Successes >= EndpointBaseline.Minimum);
        json.WriteStartArray("formats");
        foreach (var format in Formats.Order(StringComparer.Ordinal)) json.WriteStringValue(format);
        json.WriteEndArray();
        if (_lengths.Count >= EndpointBaseline.Minimum)
        {
            _lengths.Sort();
            var p95 = _lengths[(int)Math.Ceiling(.95 * _lengths.Count) - 1];
            json.WriteNumber("maxDeclaredBytes", Math.Max(4096L, Math.Min(long.MaxValue / 4, p95) * 4));
        }
        json.WriteEndObject();
    }

    public void Read(JsonElement input)
    {
        foreach (var property in input.EnumerateObject())
            if (property.Name is not ("successes" or "blockVariance" or "formats" or "maxDeclaredBytes"))
                throw new FormatException("Unknown request profile field.");
        Successes = input.GetProperty("successes").GetInt64();
        Block = input.GetProperty("blockVariance").GetBoolean();
        foreach (var item in input.GetProperty("formats").EnumerateArray())
        {
            var format = item.GetString();
            if (format is not ("empty" or "unspecified" or "json" or "form" or "multipart" or "text" or "xml" or "binary" or "other")
                || !Formats.Add(format)) throw new FormatException("Invalid request format.");
        }
        if (input.TryGetProperty("maxDeclaredBytes", out var value))
        {
            MaxDeclaredBytes = value.GetInt64();
            if (MaxDeclaredBytes <= 0) throw new FormatException("maxDeclaredBytes must be positive.");
        }
        if (Successes < 0 || Block && (Successes < EndpointBaseline.Minimum || Formats.Count == 0))
            throw new FormatException("Insufficient request profile evidence.");
    }
}
