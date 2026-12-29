using System.Text;
using Nwzl.Core.Accounts;

namespace Nwzl.Core.Tests;

public class LevelDbReaderTests
{
    [Fact]
    public void Snappy_decompresses_literal_only_block()
    {
        // 手工构造：varint 长度 + literal tag
        // 原文 "hello" 长度 5，literal tag = (5-1)<<2 = 16
        byte[] compressed = { 0x05, 0x10, (byte)'h', (byte)'e', (byte)'l', (byte)'l', (byte)'o' };
        Assert.Equal("hello", Encoding.UTF8.GetString(LevelDbReader.SnappyDecompress(compressed)));
    }

    [Fact]
    public void Snappy_decompresses_copy_tag()
    {
        // "abababababab" = literal "ab" + copy offset 2 length 10
        // literal tag: (2-1)<<2 = 4; copy1 tag: len=(10-4)=6 -> (6<<2)|1 = 25, off_high=0 -> next byte=2
        byte[] compressed = { 0x0c, 0x04, (byte)'a', (byte)'b', 25, 0x02 };
        Assert.Equal("abababababab", Encoding.UTF8.GetString(LevelDbReader.SnappyDecompress(compressed)));
    }

    [Fact]
    public void ReadBlobs_reads_full_wal_record()
    {
        using var dir = new TempDir();
        string path = Path.Combine(dir.Path, "000001.log");
        byte[] payload = Encoding.UTF8.GetBytes("credentials_YUMx5nI8ZU8Ap8pm{\"token_type\":\"Bearer\"}");
        // record: crc(4) len(2) type(1) payload
        var rec = new byte[7 + payload.Length];
        rec[4] = (byte)(payload.Length & 0xff);
        rec[5] = (byte)(payload.Length >> 8);
        rec[6] = 1; // FULL
        payload.CopyTo(rec, 7);
        File.WriteAllBytes(path, rec);

        var blobs = LevelDbReader.ReadBlobs(path).ToList();
        Assert.Single(blobs);
        Assert.Equal(payload, blobs[0]);
    }

    [Fact]
    public void ReadBlobs_reassembles_fragmented_wal_record()
    {
        using var dir = new TempDir();
        string path = Path.Combine(dir.Path, "000002.log");
        byte[] part1 = Encoding.UTF8.GetBytes("hello ");
        byte[] part2 = Encoding.UTF8.GetBytes("world");
        var buf = new List<byte>();
        void Add(byte type, byte[] p)
        {
            var rec = new byte[7 + p.Length];
            rec[4] = (byte)(p.Length & 0xff);
            rec[5] = (byte)(p.Length >> 8);
            rec[6] = type;
            p.CopyTo(rec, 7);
            buf.AddRange(rec);
        }
        Add(2, part1); // FIRST
        Add(4, part2); // LAST
        File.WriteAllBytes(path, buf.ToArray());

        var blobs = LevelDbReader.ReadBlobs(path).ToList();
        Assert.Single(blobs);
        Assert.Equal("hello world", Encoding.UTF8.GetString(blobs[0]));
    }

    [Fact]
    public void SyncInto_reads_wal_and_creates_pool_account()
    {
        using var accounts = new TempDir();
        using var chrome = new TempDir();
        string lsd = Path.Combine(chrome.Path, "Default", "Local Storage", "leveldb");
        Directory.CreateDirectory(lsd);

        string json = "{\"token_type\":\"Bearer\",\"access_token\":\"AT1\",\"refresh_token\":\"os.RT1\",\"expires_in\":7200,\"sub\":\"uidX\",\"expires_at\":\"2026-12-29T12:40:11.733Z\"}";
        byte[] payload = Encoding.UTF8.GetBytes("credentials_YUMx5nI8ZU8Ap8pm" + json);
        var rec = new byte[7 + payload.Length];
        rec[4] = (byte)(payload.Length & 0xff);
        rec[5] = (byte)(payload.Length >> 8);
        rec[6] = 1;
        payload.CopyTo(rec, 7);
        File.WriteAllBytes(Path.Combine(lsd, "000003.log"), rec);

        var changed = ChromeAccountSync.SyncInto(accounts.Path, chrome.Path);

        Assert.Contains("uidX", changed);
        Assert.True(File.Exists(Path.Combine(accounts.Path, "state.uidX.json")));
        var j = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(accounts.Path, "state.uidX.json"))).RootElement;
        Assert.Equal("os.RT1", j.GetProperty("refresh_token").GetString());
        Assert.Equal("AT1", j.GetProperty("access_token").GetString());
    }
}
