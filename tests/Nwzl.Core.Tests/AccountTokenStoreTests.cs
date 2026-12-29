using Nwzl.Core.Accounts;
using Nwzl.Core.PikPak;

namespace Nwzl.Core.Tests;

public class AccountTokenStoreTests
{
    [Fact]
    public void Save_writes_per_account_and_active_files()
    {
        using var dir = new TempDir();
        string active = Path.Combine(dir.Path, "state.json");
        File.WriteAllText(active, """{"device_id":"d1","refresh_token":"old","user_id":"uid1","access_token":"at0"}""");
        string per = Path.Combine(dir.Path, "state.uid1.json");
        File.WriteAllText(per, """{"refresh_token":"old","user_id":"uid1"}""");

        AccountTokenStore.Save(dir.Path, "uid1", "at1", "rt-new", 123456789);

        var a = System.Text.Json.JsonDocument.Parse(File.ReadAllText(active)).RootElement;
        Assert.Equal("rt-new", a.GetProperty("refresh_token").GetString());
        Assert.Equal("at1", a.GetProperty("access_token").GetString());
        Assert.Equal("d1", a.GetProperty("device_id").GetString());
        var p = System.Text.Json.JsonDocument.Parse(File.ReadAllText(per)).RootElement;
        Assert.Equal("rt-new", p.GetProperty("refresh_token").GetString());
        Assert.Equal(123456789, p.GetProperty("expires_at").GetInt64());
    }

    [Fact]
    public void Save_does_not_touch_active_file_for_other_account()
    {
        using var dir = new TempDir();
        string active = Path.Combine(dir.Path, "state.json");
        File.WriteAllText(active, """{"device_id":"d1","refresh_token":"keep","user_id":"other"}""");

        AccountTokenStore.Save(dir.Path, "uid1", "at1", "rt-new");

        var a = System.Text.Json.JsonDocument.Parse(File.ReadAllText(active)).RootElement;
        Assert.Equal("keep", a.GetProperty("refresh_token").GetString());
        Assert.True(File.Exists(Path.Combine(dir.Path, "state.uid1.json")));
    }

    [Fact]
    public void Save_preserves_existing_seed_refresh_token()
    {
        using var dir = new TempDir();
        string active = Path.Combine(dir.Path, "state.json");
        File.WriteAllText(active, """{"device_id":"d1","refresh_token":"rt-1","seed_refresh_token":"seed-0","user_id":"uid1"}""");
        string per = Path.Combine(dir.Path, "state.uid1.json");
        File.WriteAllText(per, """{"refresh_token":"rt-1","seed_refresh_token":"seed-0","user_id":"uid1"}""");

        AccountTokenStore.Save(dir.Path, "uid1", "at-2", "rt-2", 999999);

        var p = System.Text.Json.JsonDocument.Parse(File.ReadAllText(per)).RootElement;
        Assert.Equal("rt-2", p.GetProperty("refresh_token").GetString());
        Assert.Equal("seed-0", p.GetProperty("seed_refresh_token").GetString());

        var a = System.Text.Json.JsonDocument.Parse(File.ReadAllText(active)).RootElement;
        Assert.Equal("rt-2", a.GetProperty("refresh_token").GetString());
        Assert.Equal("seed-0", a.GetProperty("seed_refresh_token").GetString());
    }

    [Fact]
    public void Save_propagates_write_errors_instead_of_swallowing()
    {
        using var dir = new TempDir();
        // Create a directory at the target file path so File.Move fails deterministically.
        string blockingDir = Path.Combine(dir.Path, "state.uid1.json");
        Directory.CreateDirectory(blockingDir);

        Assert.ThrowsAny<Exception>(() =>
            AccountTokenStore.Save(dir.Path, "uid1", "at-1", "rt-1", 123));
    }

    [Fact]
    public void Save_throws_on_corrupt_existing_json_instead_of_overwriting_seed()
    {
        using var dir = new TempDir();
        string path = Path.Combine(dir.Path, "state.uid1.json");
        File.WriteAllText(path, "{corrupt json");
        Assert.Throws<InvalidDataException>(() => AccountTokenStore.Save(dir.Path, "uid1", "at-1", "rt-1", 123));
    }

    [Fact]
    public void MaskUserId_masks_full_identifiers()
    {
        Assert.Equal("abcd***", AccountTokenStore.MaskUserId("abcdef123456"));
        Assert.Equal("***", AccountTokenStore.MaskUserId("abc"));
        Assert.Equal("", AccountTokenStore.MaskUserId(""));
    }
}

public class PikPakTokenTests
{
    private const string AuthTokenJson = """
        {"access_token":"AT1","refresh_token":"RT1","expires_in":7200,"sub":"uid1","token_type":"Bearer"}
        """;

    [Fact]
    public async Task OnTokenRefreshed_fires_with_new_refresh_token()
    {
        var h = new FakeHttpHandler();
        h.Enqueue(200, AuthTokenJson);
        var c = new PikPakClient(new HttpClient(h), new PikPakClientOptions { DeviceId = "d", RefreshToken = "RT0" });
        string? got = null;
        c.OnTokenRefreshed = t => got = t;

        await c.EnsureLoginAsync();

        Assert.Equal("RT1", got);
    }

    [Fact]
    public async Task Valid_cached_access_token_skips_refresh()
    {
        var h = new FakeHttpHandler();
        var c = new PikPakClient(new HttpClient(h), new PikPakClientOptions
        {
            DeviceId = "d",
            RefreshToken = "RT0",
            AccessToken = "CACHED",
            ExpiresAtMs = DateTimeOffset.UtcNow.AddMinutes(30).ToUnixTimeMilliseconds(),
        });

        await c.EnsureLoginAsync();

        Assert.True(c.LoggedIn);
        Assert.Equal("CACHED", c.AccessToken);
        Assert.Empty(h.Requests);
    }

    [Fact]
    public async Task Expired_cached_access_token_triggers_refresh()
    {
        var h = new FakeHttpHandler();
        h.Enqueue(200, AuthTokenJson);
        var c = new PikPakClient(new HttpClient(h), new PikPakClientOptions
        {
            DeviceId = "d",
            RefreshToken = "RT0",
            AccessToken = "EXPIRED",
            ExpiresAtMs = DateTimeOffset.UtcNow.AddMinutes(-5).ToUnixTimeMilliseconds(),
        });

        await c.EnsureLoginAsync();

        Assert.Equal("AT1", c.AccessToken);
        Assert.Single(h.Requests);
    }
}
