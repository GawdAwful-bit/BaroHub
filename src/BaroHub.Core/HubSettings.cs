using System.Text.Json;
using System.Text.Json.Serialization;

namespace BaroHub;

public sealed record HubSettings
{
    private int? shiftSeconds;

    [JsonPropertyName("runWhileEmpty")]
    public bool RunWhileEmpty { get; init; }

    [JsonPropertyName("shiftSeconds")]
    public int? ShiftSeconds
    {
        get => shiftSeconds;
        init => shiftSeconds = value is < 1 or > 86_400
            ? throw new InvalidDataException("shiftSeconds must be an integer between 1 and 86400.")
            : value;
    }

    [JsonPropertyName("pvpEnabled")]
    public bool PvpEnabled { get; init; }

    [JsonPropertyName("permadeath")]
    public bool Permadeath { get; init; }

    public static HubSettings Read(string path) =>
        JsonSerializer.Deserialize<HubSettings>(File.ReadAllBytes(path), new JsonSerializerOptions
        {
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
        }) ?? throw new InvalidDataException("Hub settings must be a JSON object.");
}
