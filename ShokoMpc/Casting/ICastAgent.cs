using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace ShokoMpc.Casting;

public sealed record CastTarget(string Id, string Name, string Kind, bool Available)
{
    private static readonly Regex idPattern = new(@"\A(miracast|(dlna|cast|hub):uuid:[0-9A-Za-z-]{8,64})\z");

    internal static bool IsValidId(string? id) => id is not null && idPattern.IsMatch(id);
    internal static bool IsHubId(string? id) => id?.StartsWith("hub:", StringComparison.Ordinal) == true;
}

public sealed record CastRequest(string MediaUrl, string Title, double StartSeconds, string ProgressUrl, string CompleteUrl,
    [property: JsonPropertyName("target"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Target = null);

public enum CastState { Idle, Connecting, Playing, Stopping, Error }

public sealed record CastOpening(
    [property: JsonPropertyName("startSeconds")] double StartSeconds,
    [property: JsonPropertyName("endSeconds")] double EndSeconds)
{
    internal sealed class StatusConverter : JsonConverter<CastOpening>
    {
        public override CastOpening? Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
        {
            using var document = JsonDocument.ParseValue(ref reader);
            var opening = document.RootElement;
            if (opening.ValueKind == JsonValueKind.Object &&
                TryReadSeconds(opening, "startSeconds", out var start) &&
                TryReadSeconds(opening, "endSeconds", out var end) && start < end)
            {
                return new CastOpening(start, end);
            }

            return null;
        }

        private static bool TryReadSeconds(JsonElement opening, string property, out double seconds)
        {
            seconds = default;
            return opening.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Number &&
                value.TryGetDouble(out seconds) && double.IsFinite(seconds);
        }

        public override void Write(Utf8JsonWriter writer, CastOpening value, JsonSerializerOptions options)
            => JsonSerializer.Serialize(writer, value, options);
    }
}

public sealed record CastStatus([property: JsonRequired] CastState State, string? Title, double? PositionSeconds, string? Error,
    [property: JsonPropertyName("target"), JsonConverter(typeof(CastStatus.TargetConverter))] string? Target = null,
    [property: JsonPropertyName("paused")] bool? Paused = null,
    [property: JsonPropertyName("durationSeconds")] double? DurationSeconds = null,
    [property: JsonPropertyName("opening"), JsonConverter(typeof(CastOpening.StatusConverter))] CastOpening? Opening = null)
{
    internal sealed class TargetConverter : JsonConverter<string>
    {
        public override string? Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
        {
            if (reader.TokenType == JsonTokenType.String) return reader.GetString();

            reader.Skip();
            return null;
        }

        public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options)
            => writer.WriteStringValue(value);
    }
}

public interface ICastAgent
{
    Task<CastStatus> StartAsync(CastRequest request, CancellationToken cancellation);
    Task<CastStatus> GetStatusAsync(CancellationToken cancellation);
    Task<CastStatus> ControlAsync(string action, int? seconds, CancellationToken cancellation);
    Task<CastStatus> SeekAsync(double positionSeconds, CancellationToken cancellation);
    Task<IReadOnlyList<CastTarget>> GetTargetsAsync(CancellationToken cancellation);
    Task OpenPageAsync(string targetId, Uri url, CancellationToken cancellation);
    Task StopAsync(CancellationToken cancellation);
}

public sealed class CastAgentUnavailableException(string message) : Exception(message);
public sealed class CastTargetRejectedException(string message) : Exception(message);
public sealed class HubUnreachableException(string message) : Exception(message);

public sealed class CastControlRejectedException(int status, string message) : Exception(message)
{
    public int Status { get; } = status;
}
