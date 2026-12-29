using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Nwzl.Core.Common;

namespace Nwzl.Core.Accounts;

public sealed record Account(string UserId, string RefreshToken, string DeviceId,
    string AccessToken = "", long ExpiresAtMs = 0);

/// <summary>
/// PikPak 账号池：读取 ~/.pikpak_share_dl/state.*.json（与既有工具共用格式），
/// 记录每日配额耗尽状态（accounts_status.json，跨进程持久化），PickActive 选未耗尽的账号。
/// </summary>
public sealed class AccountPool
{
    public List<Account> Accounts { get; } = new();
    public string DeviceId { get; private set; } = "";
    public string ActiveUserId { get; private set; } = "";

    private readonly Dictionary<string, string> _exhaustedOn = new();

    private sealed class StatusFile
    {
        [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; set; }
    }

    public static AccountPool LoadFromDirectory(string dir)
    {
        var pool = new AccountPool();
        if (!Directory.Exists(dir)) return pool;

        // state.json: 当前激活账号 + device_id
        string activePath = Path.Combine(dir, "state.json");
        if (File.Exists(activePath))
        {
            try
            {
                var j = JsonDocument.Parse(File.ReadAllText(activePath)).RootElement;
                pool.DeviceId = j.TryGetProperty("device_id", out var d) ? d.GetString() ?? "" : "";
                pool.ActiveUserId = j.TryGetProperty("user_id", out var u) ? u.GetString() ?? "" : "";
            }
            catch { }
        }

        // state.<uid>.json
        foreach (var f in Directory.GetFiles(dir, "state.*.json"))
        {
            string fileName = Path.GetFileName(f);
            if (fileName == "state.json") continue;
            string uid = fileName["state.".Length..^".json".Length];
            try
            {
                var j = JsonDocument.Parse(File.ReadAllText(f)).RootElement;
                string rt = j.TryGetProperty("refresh_token", out var r) ? r.GetString() ?? "" : "";
                string dev = j.TryGetProperty("device_id", out var dd) ? dd.GetString() ?? "" : "";
                string at = j.TryGetProperty("access_token", out var a) ? a.GetString() ?? "" : "";
                long exp = j.TryGetProperty("expires_at", out var e) && e.ValueKind == JsonValueKind.Number ? e.GetInt64() : 0;
                if (rt.Length == 0 && at.Length == 0) continue;
                pool.Accounts.Add(new Account(uid, rt, dev.Length > 0 ? dev : pool.DeviceId, at, exp));
            }
            catch { }
        }

        // accounts_status.json
        string statusPath = Path.Combine(dir, "accounts_status.json");
        if (File.Exists(statusPath))
        {
            try
            {
                var j = JsonDocument.Parse(File.ReadAllText(statusPath)).RootElement;
                foreach (var p in j.EnumerateObject())
                {
                    if (p.Value.ValueKind == JsonValueKind.Object &&
                        p.Value.TryGetProperty("exhausted", out var ex) && ex.ValueKind == JsonValueKind.String)
                        pool._exhaustedOn[p.Name] = ex.GetString()!;
                }
            }
            catch { }
        }
        return pool;
    }

    public bool IsExhausted(string userId, string today)
        => _exhaustedOn.TryGetValue(userId, out var day) && day == today;

    public void MarkExhausted(string userId, string today)
        => _exhaustedOn[userId] = today;

    public void MarkUsed(string userId)
    {
        // 记录使用时间，PickActive 按最近使用排序时使用
        _usedAt[userId] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    }

    private readonly Dictionary<string, long> _usedAt = new();

    public Account? PickActive(string today)
    {
        // 优先当前激活账号（未耗尽），其次其他未耗尽账号，按最久未使用排
        if (ActiveUserId.Length > 0 && !IsExhausted(ActiveUserId, today))
        {
            var cur = Accounts.FirstOrDefault(a => a.UserId == ActiveUserId);
            if (cur is not null) return cur;
        }
        return Accounts
            .Where(a => !IsExhausted(a.UserId, today))
            .OrderBy(a => _usedAt.TryGetValue(a.UserId, out var t) ? t : 0)
            .FirstOrDefault();
    }

    public void SaveStatus(string path)
    {
        var dict = new Dictionary<string, object>();
        foreach (var (uid, day) in _exhaustedOn)
            dict[uid] = new { exhausted = day };
        AtomicFile.WriteJson(path, dict, new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        });
    }
}
