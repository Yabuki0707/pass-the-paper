using Nwzl.Cli;
using Nwzl.Core.Common;

namespace Nwzl.Core.Tests;

public sealed class QrAndCrossPlatformTests
{
    // ISO/IEC 18004 Table C.1: all 8 valid masked 15-bit format info values for EC Level L (01).
    private static readonly HashSet<int> ValidLevelLFormatWords =
    [
        0x77C4, // mask 0
        0x72F3, // mask 1
        0x7DAA, // mask 2
        0x789D, // mask 3
        0x662F, // mask 4
        0x6318, // mask 5
        0x6C41, // mask 6
        0x6976, // mask 7
    ];

    [Theory]
    [InlineData(0, 21)]
    [InlineData(1, 21)]
    [InlineData(17, 21)]
    [InlineData(18, 25)]
    [InlineData(32, 25)]
    [InlineData(33, 29)]
    [InlineData(53, 29)]
    [InlineData(54, 33)]
    [InlineData(78, 33)]
    [InlineData(79, 37)]
    [InlineData(106, 37)]
    [InlineData(107, 41)]
    [InlineData(134, 41)]
    public void EncodeMatrix_ReturnsExactVersionDimensions(int byteCount, int expectedSize)
    {
        bool[,] matrix = AsciiQr.EncodeMatrix(new string('A', byteCount));
        Assert.Equal(expectedSize, matrix.GetLength(0));
        Assert.Equal(expectedSize, matrix.GetLength(1));
    }

    [Fact]
    public void EncodeMatrix_UsesUtf8ByteLengthForVersionSelection()
    {
        // 6 CJK chars = 18 UTF-8 bytes (> 17 byte cap of Version 1-L) -> Version 2 (25x25).
        bool[,] matrix = AsciiQr.EncodeMatrix("拿我纸来视频");
        Assert.Equal(25, matrix.GetLength(0));
        Assert.Equal(25, matrix.GetLength(1));
    }

    [Fact]
    public void EncodeMatrix_ValidatesInputs()
    {
        Assert.Throws<ArgumentNullException>(() => AsciiQr.EncodeMatrix(null!));
        Assert.Throws<ArgumentOutOfRangeException>(() => AsciiQr.EncodeMatrix("ok", quietZone: -1));
        Assert.Throws<ArgumentException>(() => AsciiQr.EncodeMatrix(new string('x', 135)));
        // 45 CJK chars = 135 UTF-8 bytes.
        Assert.Throws<ArgumentException>(() => AsciiQr.EncodeMatrix(new string('纸', 45)));
    }

    [Theory]
    [InlineData("hi", 21)]                                                                                                   // v1
    [InlineData("http://127.0.0.1:8080/", 25)]                                                                               // v2
    [InlineData("https://example.invalid/watch?v=1234567890", 29)]                                                           // v3 (42 bytes)
    [InlineData("https://example.invalid/a/" + "0123456789012345678901234567890123456789", 33)]                              // v4 (66 bytes)
    [InlineData("https://example.invalid/b/" + "0123456789012345678901234567890123456789012345678901234567890123456789", 37)] // v5 (96 bytes)
    [InlineData("https://example.invalid/c/" + "012345678901234567890123456789012345678901234567890123456789012345678901234567890123456789", 41)] // v6 (116 bytes)
    public void EncodeMatrix_PreservesStructuralPatternsAndFormatInfo(string payload, int expectedSize)
    {
        bool[,] m = AsciiQr.EncodeMatrix(payload);
        int size = m.GetLength(0);
        Assert.Equal(expectedSize, size);
        Assert.Equal(expectedSize, m.GetLength(1));

        // 1. All three 7x7 finder patterns.
        AssertFinder(m, 0, 0);
        AssertFinder(m, 0, size - 7);
        AssertFinder(m, size - 7, 0);

        // 2. Separators around finders are light.
        for (int i = 0; i <= 7; i++)
        {
            Assert.False(m[7, i]);
            Assert.False(m[i, 7]);
            Assert.False(m[7, size - 1 - i]);
            Assert.False(m[i, size - 8]);
            Assert.False(m[size - 8, i]);
            Assert.False(m[size - 1 - i, 7]);
        }

        // 3. Timing patterns alternate dark/light starting dark at index 8.
        for (int i = 8; i <= size - 9; i++)
        {
            bool expected = (i % 2) == 0;
            Assert.Equal(expected, m[6, i]);
            Assert.Equal(expected, m[i, 6]);
        }

        // 4. Alignment pattern for Versions 2–6 (centered at size - 7, size - 7).
        if (size >= 25)
        {
            int center = size - 7;
            for (int dr = -2; dr <= 2; dr++)
            {
                for (int dc = -2; dc <= 2; dc++)
                {
                    int dist = Math.Max(Math.Abs(dr), Math.Abs(dc));
                    Assert.Equal(dist == 0 || dist == 2, m[center + dr, center + dc]);
                }
            }
        }

        // 5. Dark module at (size - 8, 8).
        Assert.True(m[size - 8, 8]);

        // 6. Both copies of 15-bit format info match and equal a valid ISO Table C.1 Level-L word.
        int copy1 = ReadFormatCopy1(m);
        int copy2 = ReadFormatCopy2(m, size);
        Assert.Equal(copy1, copy2);
        Assert.Contains(copy1, ValidLevelLFormatWords);

        // Verify BCH(15,5) divisibility by 0x537 after unmasking with 0x5412.
        int unmasked = copy1 ^ 0x5412;
        Assert.Equal(0b01, (unmasked >> 13) & 0b11); // EC level L
        int rem = unmasked;
        for (int i = 14; i >= 10; i--)
        {
            if (((rem >> i) & 1) != 0)
                rem ^= 0x537 << (i - 10);
        }
        Assert.Equal(0, rem);
    }

    [Fact]
    public void EncodeMatrix_QuietZonePadsWithLightBorderAndIsDeterministic()
    {
        const string url = "http://192.168.1.42:8080/";
        bool[,] raw1 = AsciiQr.EncodeMatrix(url);
        bool[,] raw2 = AsciiQr.EncodeMatrix(url);
        int size = raw1.GetLength(0);
        Assert.Equal(size, raw2.GetLength(0));
        Assert.Equal(raw1.GetLength(1), raw2.GetLength(1));
        for (int r = 0; r < size; r++)
            for (int c = 0; c < raw1.GetLength(1); c++)
                Assert.Equal(raw1[r, c], raw2[r, c]);

        const int qz = 2;
        bool[,] padded = AsciiQr.EncodeMatrix(url, qz);
        Assert.Equal(size + qz * 2, padded.GetLength(0));

        for (int r = 0; r < padded.GetLength(0); r++)
        {
            for (int c = 0; c < padded.GetLength(1); c++)
            {
                bool inBorder = r < qz || c < qz || r >= size + qz || c >= size + qz;
                if (inBorder)
                    Assert.False(padded[r, c]);
                else
                    Assert.Equal(raw1[r - qz, c - qz], padded[r, c]);
            }
        }
    }

    [Fact]
    public void RenderTerminal_OutputsCompactUnicodeHalfBlocks()
    {
        const string url = "http://192.168.1.42:8080/";
        const int qz = 2;
        bool[,] padded = AsciiQr.EncodeMatrix(url, qz);
        int expectedWidth = padded.GetLength(1);
        int expectedHeight = (padded.GetLength(0) + 1) / 2;

        string rendered = AsciiQr.RenderTerminal(url, qz);
        Assert.False(string.IsNullOrWhiteSpace(rendered));

        string[] lines = rendered.Split('\n');
        Assert.Equal(expectedHeight, lines.Length);

        var allowed = new HashSet<char> { ' ', '\u2580', '\u2584', '\u2588' };
        foreach (string line in lines)
        {
            Assert.Equal(expectedWidth, line.Length);
            Assert.All(line, ch => Assert.Contains(ch, allowed));
        }

        // First row is entirely light quiet zone (full blocks on dark terminals).
        Assert.Equal(new string('\u2588', expectedWidth), lines[0]);
        // Last row is also entirely light quiet zone.
        Assert.Equal(new string('\u2588', expectedWidth), lines[^1]);
    }

    [Fact]
    public void ParseSsListeningPids_MatchesExactPortOnly()
    {
        const string ss = """
            State  Recv-Q Send-Q Local Address:Port  Peer Address:Port Process
            LISTEN 0      4096   127.0.0.1:8101      0.0.0.0:*         users:(("usque",pid=1234,fd=3))
            LISTEN 0      4096   [::1]:8101          [::]:*            users:(("usque",pid=1234,fd=4),("usque",pid=5678,fd=5))
            LISTEN 0      4096   127.0.0.1:18101     0.0.0.0:*         users:(("other",pid=9999,fd=3))
            ESTAB  0      0      127.0.0.1:8101      127.0.0.1:50000   users:(("client",pid=4444,fd=9))
            LISTEN 0      4096   *:81010             *:*               users:(("other",pid=8888,fd=6))
            """;

        IReadOnlyList<int> pids = UsqueRestarter.ParseSsListeningPids(ss, 8101);
        Assert.Equal(new[] { 1234, 5678 }, pids);
    }

    [Fact]
    public void ParseLsofPids_ParsesValidDistinctPids()
    {
        const string lsof = """
            42
            108
            42
            not-a-pid

            -5
            0
            """;

        IReadOnlyList<int> pids = UsqueRestarter.ParseLsofPids(lsof);
        Assert.Equal(new[] { 42, 108 }, pids);
    }

    [Fact]
    public void ParseProcNetTcpListeningInodes_MatchesHexPortAndListenState()
    {
        // 0x1FA5 = 8101, 0x1FA6 = 8102; state 0A = TCP_LISTEN, 01 = TCP_ESTABLISHED.
        const string procNet = """
              sl  local_address rem_address   st tx_queue rx_queue tr tm->when retrnsmt   uid  timeout inode
               0: 0100007F:1FA5 00000000:0000 0A 00000000:00000000 00:00000000 00000000  1000        0 54321 1 0000000000000000 100 0 0 10 0
               1: 0100007F:1FA5 0100007F:C350 01 00000000:00000000 00:00000000 00000000  1000        0 99999 1 0000000000000000 100 0 0 10 0
               2: 0100007F:1FA6 00000000:0000 0A 00000000:00000000 00:00000000 00000000  1000        0 65432 1 0000000000000000 100 0 0 10 0
               3: 00000000000000000000000001000000:1fa5 00000000000000000000000000000000:0000 0A 00000000:00000000 00:00000000 00000000  1000        0 77777 1 0000000000000000 100 0 0 10 0
            """;

        IReadOnlyList<string> inodes = UsqueRestarter.ParseProcNetTcpListeningInodes(procNet, 8101);
        Assert.Equal(new[] { "54321", "77777" }, inodes);
    }

    private static void AssertFinder(bool[,] m, int top, int left)
    {
        for (int dr = 0; dr < 7; dr++)
        {
            for (int dc = 0; dc < 7; dc++)
            {
                int dist = Math.Max(Math.Abs(dr - 3), Math.Abs(dc - 3));
                bool expected = dist == 0 || dist == 1 || dist == 3;
                Assert.Equal(expected, m[top + dr, left + dc]);
            }
        }
    }

    private static int ReadFormatCopy1(bool[,] m)
    {
        int value = 0;
        for (int c = 0; c <= 5; c++) value = (value << 1) | (m[8, c] ? 1 : 0);
        value = (value << 1) | (m[8, 7] ? 1 : 0);
        value = (value << 1) | (m[8, 8] ? 1 : 0);
        value = (value << 1) | (m[7, 8] ? 1 : 0);
        for (int r = 5; r >= 0; r--) value = (value << 1) | (m[r, 8] ? 1 : 0);
        return value;
    }

    private static int ReadFormatCopy2(bool[,] m, int size)
    {
        int value = 0;
        for (int i = 0; i < 7; i++) value = (value << 1) | (m[size - 1 - i, 8] ? 1 : 0);
        for (int i = 0; i < 8; i++) value = (value << 1) | (m[8, size - 8 + i] ? 1 : 0);
        return value;
    }
}
