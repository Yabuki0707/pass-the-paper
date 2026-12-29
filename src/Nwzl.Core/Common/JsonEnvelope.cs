using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Nwzl.Core.Common;

/// <summary>Unified machine-readable JSON output envelope emitted by every CLI command when --json is passed.</summary>
public sealed record JsonEnvelope<T>(
    string SchemaVersion,
    string Command,
    bool Ok,
    int ExitCode,
    DateTimeOffset TimestampUtc,
    string? Summary,
    string? Error,
    string? ErrorCode,
    T? Data)
{
    public const string CurrentSchemaVersion = "1.0";

    public static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static JsonEnvelope<T> Success(string command, T data, string? summary = null, int exitCode = ExitCodes.Ok)
        => new(CurrentSchemaVersion, command, exitCode == ExitCodes.Ok, exitCode, DateTimeOffset.UtcNow, summary, null, null, data);

    public static JsonEnvelope<T> Failure(string command, int exitCode, string error, string? errorCode = null, T? data = default, string? summary = null)
        => new(CurrentSchemaVersion, command, false, exitCode, DateTimeOffset.UtcNow, summary, error, errorCode, data);

    public string ToJson(bool indented = true)
    {
        if (indented) return JsonSerializer.Serialize(this, SerializerOptions);
        var compact = new JsonSerializerOptions(SerializerOptions) { WriteIndented = false };
        return JsonSerializer.Serialize(this, compact);
    }
}
