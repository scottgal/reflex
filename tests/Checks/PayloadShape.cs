using System.Text;
using System.Text.Json;
using BookingDemo;

// Offline spike. Only policy-defined names may appear in the result.
internal static class PayloadShape
{
    public static void Check()
    {
        using var policy = JsonDocument.Parse(File.ReadAllBytes(BookingScenario.Fixture("appointment-shape.json")));
        var rule = policy.RootElement;
        const string route = "GET /api/appointments/{id}";
        const string ordinary = """{"id":123,"fixture":true}""";
        Expect(ordinary, "match");
        Expect("""{"fixture":false,"id":456}""", "match");
        Expect("""{"id":"private","fixture":true}""", "type:$.id");
        Expect("""{"id":123}""", "missing:$.fixture");
        Expect("""{"id":1,"fixture":true,"private-key":"private-value"}""", "extra:$");
        Expect("""{"id":1,"fixture":true,"staffNotes":"private"}""", "review:$.staffNotes");
        Expect("""{"id":1,"id":2,"fixture":true}""", "invalid");
        Expect("[]", "type:$");
        Expect("{", "invalid");
        Expect(new string(' ', 4097), "oversize");
        Expect(ordinary, "out-of-scope", direction: "request");
        Expect(ordinary, "out-of-scope", status: 403);
        Expect(ordinary, "out-of-scope", endpoint: "GET /calendar");
        Expect(ordinary, "out-of-scope", mediaType: "text/plain");

        void Expect(string body, string expected, string endpoint = route, string direction = "response",
            int status = 200, string mediaType = "application/json")
        {
            var result = Inspect(rule, endpoint, direction, status, mediaType, Encoding.UTF8.GetBytes(body));
            if (result != expected) throw new InvalidOperationException($"Expected shape finding {expected}.");
        }
    }

    private static string Inspect(JsonElement rule, string endpoint, string direction, int status,
        string mediaType, ReadOnlyMemory<byte> body)
    {
        if (!rule.GetProperty("endpoint").ValueEquals(endpoint) || !rule.GetProperty("direction").ValueEquals(direction)
            || rule.GetProperty("status").GetInt32() != status || !rule.GetProperty("mediaType").ValueEquals(mediaType))
            return "out-of-scope";
        if (body.Length > rule.GetProperty("maxBytes").GetInt32()) return "oversize";
        try
        {
            using var data = JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = 8, AllowDuplicateProperties = false });
            var root = data.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return "type:$";
            foreach (var name in rule.GetProperty("reviewIfPresent").EnumerateArray())
                if (root.TryGetProperty(name.GetString()!, out _)) return $"review:$.{name.GetString()}";
            var shape = rule.GetProperty("shape");
            foreach (var field in shape.EnumerateObject())
            {
                if (!root.TryGetProperty(field.Name, out var value)) return $"missing:$.{field.Name}";
                var type = value.ValueKind is JsonValueKind.True or JsonValueKind.False
                    ? "boolean" : value.ValueKind.ToString().ToLowerInvariant();
                if (!field.Value.ValueEquals(type)) return $"type:$.{field.Name}";
            }
            return root.EnumerateObject().Any(field => !shape.TryGetProperty(field.Name, out _)) ? "extra:$" : "match";
        }
        catch (JsonException)
        {
            return "invalid";
        }
    }
}
