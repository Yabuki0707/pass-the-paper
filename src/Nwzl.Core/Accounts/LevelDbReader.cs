using System.Buffers.Binary;

namespace Nwzl.Core.Accounts;

/// <summary>
/// 最小化的 Chrome Local Storage leveldb 读取器：
/// .ldb 表文件（footer → index block → data block，snappy 解压）与 .log WAL（32KB block 记录重组）。
/// 只做读、只关心 value 里的 PikPak 凭据，不实现写与 compaction。
/// </summary>
public static class LevelDbReader
{
    private const int LogBlockSize = 32768;

    /// <summary>读取一个 leveldb 文件（.ldb 或 .log），产出所有可扫描的字节块（.ldb 为解压后的 data block，.log 为重组后的记录）。</summary>
    public static IEnumerable<byte[]> ReadBlobs(string path)
    {
        if (path.EndsWith(".log", StringComparison.OrdinalIgnoreCase))
            return ReadLog(path);
        return ReadTable(path);
    }

    // ---------- WAL (.log) ----------

    private static IEnumerable<byte[]> ReadLog(string path)
    {
        byte[] data;
        try { data = File.ReadAllBytes(path); } catch { yield break; }
        var result = new List<byte[]>();
        using var current = new MemoryStream();
        int off = 0;
        while (off + 7 <= data.Length)
        {
            int blockEnd = Math.Min(data.Length, (off / LogBlockSize + 1) * LogBlockSize);
            int length = data[off + 4] | (data[off + 5] << 8);
            byte type = data[off + 6];
            off += 7;
            if (type == 0 && length == 0)
            {
                off = blockEnd;
                continue;
            }
            if (off + length > data.Length) break;
            switch (type)
            {
                case 1: // FULL
                    result.Add(data.AsSpan(off, length).ToArray());
                    break;
                case 2: // FIRST
                    current.SetLength(0);
                    current.Write(data, off, length);
                    break;
                case 3: // MIDDLE
                    current.Write(data, off, length);
                    break;
                case 4: // LAST
                    current.Write(data, off, length);
                    result.Add(current.ToArray());
                    current.SetLength(0);
                    break;
            }
            off += length;
        }
        foreach (var r in result) yield return r;
    }

    // ---------- Table (.ldb) ----------

    private static IEnumerable<byte[]> ReadTable(string path)
    {
        byte[] data;
        try { data = File.ReadAllBytes(path); } catch { yield break; }
        if (data.Length < 48) yield break;

        int footerPos = data.Length - 48;
        int pos = footerPos;
        var meta = ReadHandle(data, ref pos);
        var index = ReadHandle(data, ref pos);
        if (index is null) yield break;

        byte[]? indexBlock;
        try { indexBlock = ReadBlock(data, index.Value); } catch { yield break; }
        if (indexBlock is null) yield break;

        foreach (var (_, value) in ParseEntries(indexBlock))
        {
            int vp = 0;
            var h = ReadHandle(value, ref vp);
            if (h is null) continue;
            byte[]? block;
            try { block = ReadBlock(data, h.Value); } catch { continue; }
            if (block is not null) yield return block;
        }
    }

    private static (int Offset, int Size)? ReadHandle(byte[] buf, ref int pos)
    {
        if (!TryReadVarint(buf, ref pos, out int offset)) return null;
        if (!TryReadVarint(buf, ref pos, out int size)) return null;
        return (offset, size);
    }

    private static byte[]? ReadBlock(byte[] data, (int Offset, int Size) handle)
    {
        if (handle.Offset < 0 || handle.Size < 0 || handle.Offset + handle.Size + 1 > data.Length) return null;
        byte compression = data[handle.Offset + handle.Size];
        var raw = data.AsSpan(handle.Offset, handle.Size).ToArray();
        return compression switch
        {
            0 => raw,
            1 => SnappyDecompress(raw),
            _ => null,
        };
    }

    private static List<(byte[] Key, byte[] Value)> ParseEntries(byte[] block)
    {
        var list = new List<(byte[], byte[])>();
        if (block.Length < 4) return list;
        int numRestarts = BinaryPrimitives.ReadInt32LittleEndian(block.AsSpan(block.Length - 4));
        int end = block.Length - 4 - 4 * numRestarts;
        if (end < 0 || end > block.Length) return list;
        int pos = 0;
        var prev = Array.Empty<byte>();
        while (pos < end)
        {
            if (!TryReadVarint(block, ref pos, out int shared)) break;
            if (!TryReadVarint(block, ref pos, out int nonShared)) break;
            if (!TryReadVarint(block, ref pos, out int valueLen)) break;
            if (pos + nonShared + valueLen > block.Length) break;
            var key = new byte[shared + nonShared];
            if (shared > 0) Array.Copy(prev, 0, key, 0, Math.Min(shared, prev.Length));
            Array.Copy(block, pos, key, shared, nonShared);
            pos += nonShared;
            var value = block.AsSpan(pos, valueLen).ToArray();
            pos += valueLen;
            prev = key;
            list.Add((key, value));
        }
        return list;
    }

    private static bool TryReadVarint(byte[] buf, ref int pos, out int value)
    {
        value = 0;
        int shift = 0;
        while (pos < buf.Length && shift <= 28)
        {
            byte b = buf[pos++];
            value |= (b & 0x7f) << shift;
            if ((b & 0x80) == 0) return true;
            shift += 7;
        }
        return false;
    }

    // ---------- Snappy ----------

    /// <summary>解压 leveldb 使用的 raw snappy 块（varint 原始长度 + literal/copy tag 流）。</summary>
    public static byte[] SnappyDecompress(byte[] data)
    {
        int pos = 0;
        ulong ulen = 0;
        int shift = 0;
        while (pos < data.Length)
        {
            byte b = data[pos++];
            ulen |= (ulong)(b & 0x7f) << shift;
            if ((b & 0x80) == 0) break;
            shift += 7;
        }
        if (ulen > int.MaxValue) throw new InvalidDataException("snappy length too large");
        var output = new byte[(int)ulen];
        int op = 0;
        while (pos < data.Length)
        {
            byte tag = data[pos++];
            int t = tag & 3;
            if (t == 0)
            {
                int len = tag >> 2;
                if (len < 60) len += 1;
                else
                {
                    int extra = len - 59;
                    len = 0;
                    for (int i = 0; i < extra; i++) len |= data[pos++] << (8 * i);
                    len += 1;
                }
                if (pos + len > data.Length || op + len > output.Length) throw new InvalidDataException("snappy literal out of range");
                Array.Copy(data, pos, output, op, len);
                pos += len;
                op += len;
            }
            else
            {
                int len;
                int off;
                if (t == 1)
                {
                    len = ((tag >> 2) & 7) + 4;
                    off = ((tag >> 5) << 8) | data[pos++];
                }
                else if (t == 2)
                {
                    len = (tag >> 2) + 1;
                    off = data[pos] | (data[pos + 1] << 8);
                    pos += 2;
                }
                else
                {
                    len = (tag >> 2) + 1;
                    off = data[pos] | (data[pos + 1] << 8) | (data[pos + 2] << 16) | (data[pos + 3] << 24);
                    pos += 4;
                }
                if (off <= 0 || op - off < 0 || op + len > output.Length) throw new InvalidDataException("snappy copy out of range");
                for (int i = 0; i < len; i++)
                {
                    output[op] = output[op - off];
                    op++;
                }
            }
        }
        if (op != output.Length) throw new InvalidDataException($"snappy size mismatch: {op}/{output.Length}");
        return output;
    }
}
