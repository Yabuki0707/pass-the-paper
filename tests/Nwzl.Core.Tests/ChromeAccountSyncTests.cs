using System.Text;
using Nwzl.Core.Accounts;

namespace Nwzl.Core.Tests;

public class ChromeAccountSyncTests
{
    private static byte[] BuildCredBlob(string sub, string rt, string at, string expiresAt)
    {
        string json = $"{{\"token_type\":\"Bearer\",\"access_token\":\"{at}\",\"refresh_token\":\"{rt}\",\"expires_in\":7200,\"sub\":\"{sub}\",\"expires_at\":\"{expiresAt}\"}}";
        var key = Encoding.UTF8.GetBytes("credentials_YUMx5nI8ZU8Ap8pm");
        var jsonBytes = Encoding.UTF8.GetBytes(json);
        var blob = new byte[key.Length + 8 + jsonBytes.Length];
        key.CopyTo(blob, 0);
        // 模拟 leveldb 的 value 前缀字节（非 JSON）
        blob[key.Length] = 0x01;
        jsonBytes.CopyTo(blob, key.Length + 8);
        return blob;
    }

    [Fact]
    public void ExtractCreds_parses_sub_refresh_token_and_expiry()
    {
        var blob = BuildCredBlob("uid1", "os.RT1", "AT1", "2026-12-29T12:40:11.733Z");
        var creds = ChromeAccountSync.ExtractCreds(blob).ToList();
        Assert.Single(creds);
        Assert.Equal("uid1", creds[0].Sub);
        Assert.Equal("os.RT1", creds[0].RefreshToken);
        Assert.Equal("AT1", creds[0].AccessToken);
        Assert.Equal(DateTimeOffset.Parse("2026-12-29T12:40:11.733Z").ToUnixTimeMilliseconds(), creds[0].ExpiresAtMs);
    }

    [Fact]
    public void MergeInto_overwrites_stale_pool_entry_with_newer_chrome_credential()
    {
        using var dir = new TempDir();
        // 池子里是旧 token（已过期）
        AccountTokenStore.Save(dir.Path, "uid1", "OLD_AT", "os.OLD_RT", 1000);

        var newer = new ChromeCredential("uid1", "os.NEW_RT", "NEW_AT",
            DateTimeOffset.UtcNow.AddHours(2).ToUnixTimeMilliseconds());
        bool written = ChromeAccountSync.MergeInto(dir.Path, newer);

        Assert.True(written);
        var j = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(dir.Path, "state.uid1.json"))).RootElement;
        Assert.Equal("os.NEW_RT", j.GetProperty("refresh_token").GetString());
        Assert.Equal("NEW_AT", j.GetProperty("access_token").GetString());
    }

    [Fact]
    public void MergeInto_keeps_newer_pool_token_against_older_chrome_credential()
    {
        using var dir = new TempDir();
        long poolExp = DateTimeOffset.UtcNow.AddHours(2).ToUnixTimeMilliseconds();
        AccountTokenStore.Save(dir.Path, "uid1", "FRESH_AT", "os.FRESH_RT", poolExp);

        // Pool already has a newer access_token (e.g., refreshed by nwzl) — do not overwrite with older Chrome credential.
        var older = new ChromeCredential("uid1", "os.OLD_RT", "OLD_AT", poolExp - 60_000);
        bool written = ChromeAccountSync.MergeInto(dir.Path, older);

        Assert.False(written);
        var j = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(dir.Path, "state.uid1.json"))).RootElement;
        Assert.Equal("os.FRESH_RT", j.GetProperty("refresh_token").GetString());
        Assert.Equal("FRESH_AT", j.GetProperty("access_token").GetString());
    }

    [Fact]
    public void MergeInto_creates_account_file_for_new_account()
    {
        using var dir = new TempDir();
        var cred = new ChromeCredential("uidNew", "os.NEW_RT", "NEW_AT", 0);
        Assert.True(ChromeAccountSync.MergeInto(dir.Path, cred));
        Assert.True(File.Exists(Path.Combine(dir.Path, "state.uidNew.json")));
    }
}
