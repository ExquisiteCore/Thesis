using System.Text.Json;
using System.Text.Json.Serialization;

namespace Thesis.Schema;

public static class ThesisJson
{
    public static JsonSerializerOptions Options { get; } = CreateOptions(strict: false);
    private static JsonSerializerOptions StrictOptions { get; } = CreateOptions(strict: true);

    public static string Serialize<T>(T value)
    {
        return JsonSerializer.Serialize(value, Options);
    }

    public static T Deserialize<T>(string json)
    {
        return JsonSerializer.Deserialize<T>(json, Options)
            ?? throw new JsonException($"Unable to deserialize {typeof(T).Name}.");
    }

    public static T DeserializeStrict<T>(string json)
    {
        return JsonSerializer.Deserialize<T>(json, StrictOptions)
            ?? throw new JsonException($"Expected a {typeof(T).Name} object.");
    }

    public static T Clone<T>(T value)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value, Options);
        return JsonSerializer.Deserialize<T>(bytes, Options)
            ?? throw new JsonException($"Unable to clone {typeof(T).Name}.");
    }

    private static JsonSerializerOptions CreateOptions(bool strict)
    {
        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true
        };
        if (strict)
        {
            options.UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow;
        }
        options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
        return options;
    }
}
