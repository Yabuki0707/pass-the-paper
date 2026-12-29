using System.Text;
using System.Text.Json;

namespace Nwzl.Core.Accounts;

/// <summary>Chrome localStorage 里的一条 PikPak 登录凭据。</summary>
public sealed record ChromeCredential(string Sub, string RefreshToken, string AccessToken, long ExpiresAtMs);

/// <summary>
/// 扫描 Chrome 各 profile 的 Local Storage leveldb（.ldb 表 + .log WAL），
/// 找出 PikPak 登录凭据（localStorage key "credentials_YUMx5nI8ZU8Ap8pm" 后面的 JSON，含 sub + refresh_token + expires_at），
/// 同步进账号池 state.&lt;uid&gt;.json。
/// 关键规则：Chrome 里的凭据只有在比池子里的更新（access_token 过期时间更晚）时才覆盖，
/// 否则会把 nwzl 刚刷新写回的新 token 用 Chrome 里的旧 token 覆盖掉。
/// </summary>
public static class ChromeAccountSync
{
    private static readonly byte[] CredKey = Encoding.UTF8.GetBytes("credentials_YUMx5nI8ZU8Ap8pm");
    private static readonly byte[] CredJson = Encoding.UTF8.GetBytes("{\"token_type\":\"Bearer\"");

    public static List<string> SyncInto(string accountsDir)
    {
        string chromeData = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Google", "Chrome", "User Data");
        return SyncInto(accountsDir, chromeData);
    }

    /// <summary>扫描指定 Chrome 数据目录并同步；返回有更新（新增或覆盖）的 uid 列表。</summary>
    public static List<string> SyncInto(string accountsDir, string chromeDataDir)
    {
        var changed = new List<string>();
        foreach (var (_, cred) in Scan(chromeDataDir))
            if (MergeInto(accountsDir, cred)) changed.Add(cred.Sub);
        return changed;
    }

    /// <summary>只读扫描 Chrome 数据目录，返回每个 sub 最新的一条凭据（不写盘，供 doctor 诊断用）。</summary>
    public static Dictionary<string, ChromeCredential> Scan(string chromeDataDir)
    {
        var latest = new Dictionary<string, ChromeCredential>();
        if (!Directory.Exists(chromeDataDir)) return latest;

        foreach (var prof in Directory.GetDirectories(chromeDataDir))
        {
            string lsd = Path.Combine(prof, "Local Storage", "leveldb");
            if (!Directory.Exists(lsd)) continue;

            // 拷贝到临时目录避免 LOCK 占用
            string tmp = Path.Combine(Path.GetTempPath(), "nwzl_ls_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tmp);
            try
            {
                var copied = new List<(string Path, DateTime Mtime)>();
                foreach (var f in Directory.GetFiles(lsd))
                {
                    string dst = Path.Combine(tmp, Path.GetFileName(f));
                    try
                    {
                        File.Copy(f, dst, overwrite: true);
                        copied.Add((dst, File.GetLastWriteTimeUtc(f)));
                    }
                    catch { }
                }
                // 旧文件先读、新文件后读，同 key 后来的覆盖前面的
                foreach (var (path, _) in copied.OrderBy(x => x.Mtime))
                {
                    try
                    {
                        foreach (var blob in LevelDbReader.ReadBlobs(path))
                        foreach (var cred in ExtractCreds(blob))
                        {
                            if (!latest.TryGetValue(cred.Sub, out var prev) || cred.ExpiresAtMs >= prev.ExpiresAtMs)
                                latest[cred.Sub] = cred;
                        }
                    }
                    catch { }
                }
            }
            finally
            {
                try { Directory.Delete(tmp, true); } catch { }
            }
        }
        return latest;
    }

    /// <summary>把一条 Chrome 凭据合并进账号池；只有 Chrome 的更新时才写盘。返回是否写入。</summary>
    public static bool MergeInto(string accountsDir, ChromeCredential cred)
    {
        if (string.IsNullOrEmpty(cred.Sub) || string.IsNullOrEmpty(cred.RefreshToken)) return false;
        string per = Path.Combine(accountsDir, $"state.{cred.Sub}.json");
        long poolExp = 0;
        string poolRt = "";
        if (File.Exists(per))
        {
            try
            {
                var j = JsonDocument.Parse(File.ReadAllText(per)).RootElement;
                if (j.TryGetProperty("refresh_token", out var r)) poolRt = r.GetString() ?? "";
                if (j.TryGetProperty("expires_at", out var e) && e.ValueKind == JsonValueKind.Number) poolExp = e.GetInt64();
            }
            catch { }
        }
        // 池子里已有更新的 access_token（例如 nwzl 刚刷新写回）→ 不能用 Chrome 的旧凭据覆盖
        if (poolExp > 0 && cred.ExpiresAtMs <= poolExp) return false;
        if (poolExp == 0 && poolRt == cred.RefreshToken && cred.ExpiresAtMs == 0) return false;

        Directory.CreateDirectory(accountsDir);
        AccountTokenStore.Save(accountsDir, cred.Sub, cred.AccessToken, cred.RefreshToken, cred.ExpiresAtMs);
        return true;
    }

    /// <summary>从 leveldb 的字节流里提取 PikPak creds JSON。</summary>
    public static IEnumerable<ChromeCredential> ExtractCreds(byte[] blob)
    {
        int pos = 0;
        while (true)
        {
            int i = IndexOf(blob, CredKey, pos);
            if (i < 0) yield break;
            int j = IndexOf(blob, CredJson, i, Math.Min(blob.Length, i + 800));
            if (j >= 0)
            {
                // 平衡花括号找 JSON 结束
                int depth = 0, k = j;
                bool inStr = false, esc = false;
                for (; k < blob.Length; k++)
                {
                    byte c = blob[k];
                    if (inStr)
                    {
                        if (esc) esc = false;
                        else if (c == (byte)'\\') esc = true;
                        else if (c == (byte)'"') inStr = false;
                        continue;
                    }
                    if (c == (byte)'"') inStr = true;
                    else if (c == (byte)'{') depth++;
                    else if (c == (byte)'}')
                    {
                        depth--;
                        if (depth == 0) break;
                    }
                }
                if (depth == 0 && k < blob.Length)
                {
                    string json = Encoding.UTF8.GetString(blob, j, k - j + 1);
                    ChromeCredential? cred = null;
                    try
                    {
                        var d = JsonDocument.Parse(json).RootElement;
                        string? sub = d.TryGetProperty("sub", out var s) ? s.GetString() : null;
                        string? rt = d.TryGetProperty("refresh_token", out var r) ? r.GetString() : null;
                        string at = d.TryGetProperty("access_token", out var a) ? a.GetString() ?? "" : "";
                        long expMs = ParseExpiresAt(d);
                        if (!string.IsNullOrEmpty(sub) && !string.IsNullOrEmpty(rt))
                            cred = new ChromeCredential(sub!, rt!, at, expMs);
                    }
                    catch { }
                    if (cred is not null) yield return cred;
                }
            }
            pos = i + CredKey.Length;
        }
    }

    private static long ParseExpiresAt(JsonElement d)
    {
        if (!d.TryGetProperty("expires_at", out var e)) return 0;
        if (e.ValueKind == JsonValueKind.Number) return e.GetInt64();
        if (e.ValueKind == JsonValueKind.String &&
            DateTimeOffset.TryParse(e.GetString(), out var dt))
            return dt.ToUnixTimeMilliseconds();
        return 0;
    }

    private static int IndexOf(byte[] haystack, byte[] needle, int start, int end = -1)
    {
        if (end < 0 || end > haystack.Length) end = haystack.Length;
        for (int i = start; i <= end - needle.Length; i++)
        {
            int j = 0;
            for (; j < needle.Length; j++)
                if (haystack[i + j] != needle[j]) break;
            if (j == needle.Length) return i;
        }
        return -1;
    }
}
