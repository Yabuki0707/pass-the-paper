using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Nwzl.Core.Common;

namespace Nwzl.Core.Accounts;

/// <summary>
/// Account token persistence: PikPak rotates refresh_token on every refresh (old token becomes invalid),
/// so callers must persist rotated tokens atomically. Updates state.&lt;uid&gt;.json and active state.json.
/// </summary>
public static class AccountTokenStore
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>Mask user/account IDs so full IDs are never written to logs or telemetry (e.g. "abcd***").</summary>
    public static string MaskUserId(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return "";
        string trimmed = id.Trim();
        return trimmed.Length <= 4 ? "***" : trimmed[..4] + "***";
    }

    public static void Save(string accountsDir, string userId, string accessToken, string refreshToken,
        long expiresAtMs = 0)
    {
        if (string.IsNullOrEmpty(userId) || string.IsNullOrEmpty(refreshToken)) return;

        string perPath = Path.Combine(accountsDir, $"state.{userId}.json");
        JsonObject obj = ReadObjectOrEmpty(perPath);
        obj["user_id"] = userId;
        if (!string.IsNullOrEmpty(accessToken)) obj["access_token"] = accessToken;
        obj["refresh_token"] = refreshToken;
        PreserveSeedRefreshToken(obj, refreshToken);
        if (expiresAtMs > 0) obj["expires_at"] = expiresAtMs;
        AtomicFile.WriteJson(perPath, obj, JsonOpts);

        string activePath = Path.Combine(accountsDir, "state.json");
        if (!File.Exists(activePath)) return;
        JsonObject active = ReadObjectOrEmpty(activePath);
        if (string.Equals(active["user_id"]?.GetValue<string>() ?? "", userId, StringComparison.Ordinal))
        {
            if (!string.IsNullOrEmpty(accessToken)) active["access_token"] = accessToken;
            active["refresh_token"] = refreshToken;
            PreserveSeedRefreshToken(active, refreshToken);
            if (expiresAtMs > 0) active["expires_at"] = expiresAtMs;
            AtomicFile.WriteJson(activePath, active, JsonOpts);
        }
    }

    private static void PreserveSeedRefreshToken(JsonObject obj, string refreshToken)
    {
        string? existing = null;
        if (obj.TryGetPropertyValue("seed_refresh_token", out var node) && node is JsonValue val &&
            val.TryGetValue<string>(out var s))
        {
            existing = s;
        }
        if (string.IsNullOrEmpty(existing))
            obj["seed_refresh_token"] = refreshToken;
    }

    private static JsonObject ReadObjectOrEmpty(string path)
    {
        if (!File.Exists(path)) return new JsonObject();
        try
        {
            return JsonNode.Parse(File.ReadAllText(path))?.AsObject() ?? new JsonObject();
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"corrupt token file '{path}': refusing to overwrite seed_refresh_token ({ex.Message})", ex);
        }
    }
}
