using Nwzl.Core.Accounts;

namespace Nwzl.Core.Tests;

public class AccountPoolTests
{
    [Fact]
    public void Loads_accounts_from_directory()
    {
        using var dir = new TempDir();
        File.WriteAllText(Path.Combine(dir.Path, "state.uid1.json"), """
        {"device_id":"d1","refresh_token":"rt1","user_id":"uid1","access_token":"","expires_at":0}
        """);
        File.WriteAllText(Path.Combine(dir.Path, "state.uid2.json"), """
        {"device_id":"d1","refresh_token":"rt2","user_id":"uid2","access_token":"","expires_at":0}
        """);
        var pool = AccountPool.LoadFromDirectory(dir.Path);
        Assert.Equal(2, pool.Accounts.Count);
        Assert.Contains(pool.Accounts, a => a.UserId == "uid1" && a.RefreshToken == "rt1");
    }

    [Fact]
    public void Exhausted_account_is_not_selected()
    {
        using var dir = new TempDir();
        var pool = new AccountPool();
        pool.Accounts.Add(new Account("uid1", "rt1", "d1"));
        pool.Accounts.Add(new Account("uid2", "rt2", "d1"));
        pool.MarkExhausted("uid1", "2026-12-28");
        var pick = pool.PickActive("2026-12-28");
        Assert.Equal("uid2", pick!.UserId);
    }

    [Fact]
    public void Exhausted_today_blocks_until_next_day()
    {
        using var dir = new TempDir();
        var pool = new AccountPool();
        pool.Accounts.Add(new Account("uid1", "rt1", "d1"));
        pool.MarkExhausted("uid1", "2026-12-28");
        Assert.Null(pool.PickActive("2026-12-28"));
        Assert.NotNull(pool.PickActive("2026-12-29"));
    }

    [Fact]
    public void Status_roundtrips_to_disk()
    {
        using var dir = new TempDir();
        var path = Path.Combine(dir.Path, "accounts_status.json");
        var pool = AccountPool.LoadFromDirectory(dir.Path);
        pool.Accounts.Add(new Account("uid1", "rt1", "d1"));
        pool.MarkExhausted("uid1", "2026-12-28");
        pool.SaveStatus(path);

        var pool2 = AccountPool.LoadFromDirectory(dir.Path);
        Assert.True(pool2.IsExhausted("uid1", "2026-12-28"));
    }

    [Fact]
    public void Machine_id_exposed_for_account_activation()
    {
        using var dir = new TempDir();
        File.WriteAllText(Path.Combine(dir.Path, "state.json"), """
        {"device_id":"d1","refresh_token":"rt0","user_id":"uid0","access_token":"","expires_at":0}
        """);
        var pool = AccountPool.LoadFromDirectory(dir.Path);
        Assert.Equal("d1", pool.DeviceId);
        Assert.Equal("uid0", pool.ActiveUserId);
    }
}
