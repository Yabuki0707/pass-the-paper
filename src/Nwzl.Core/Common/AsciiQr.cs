using System.Text;

namespace Nwzl.Core.Common;

/// <summary>
/// Zero-dependency ISO/IEC 18004 QR Code encoder (Byte mode UTF-8, EC Level L, Versions 1–6).
/// Supports payloads up to 134 UTF-8 bytes and renders compact Unicode half-blocks for terminals.
/// </summary>
public static class AsciiQr
{
    public const int MaxUtf8Bytes = 134;

    private const int EcLevelIndicatorL = 0b01;
    private const int FormatPoly = 0x537;
    private const int FormatMask = 0x5412;

    private readonly record struct VersionSpec(
        int Version,
        int MaxDataBytes,
        int DataCodewordsPerBlock,
        int EcCodewordsPerBlock,
        int BlockCount,
        int AlignmentCenter)
    {
        public int Size => 17 + 4 * Version;
        public int TotalDataCodewords => DataCodewordsPerBlock * BlockCount;
    }

    // ISO/IEC 18004 Table 7, Table 9, and Annex E Table E.1 (Error Correction Level L, Versions 1–6).
    private static readonly VersionSpec[] Versions =
    [
        new(Version: 1, MaxDataBytes: 17, DataCodewordsPerBlock: 19, EcCodewordsPerBlock: 7, BlockCount: 1, AlignmentCenter: 0),
        new(Version: 2, MaxDataBytes: 32, DataCodewordsPerBlock: 34, EcCodewordsPerBlock: 10, BlockCount: 1, AlignmentCenter: 18),
        new(Version: 3, MaxDataBytes: 53, DataCodewordsPerBlock: 55, EcCodewordsPerBlock: 15, BlockCount: 1, AlignmentCenter: 22),
        new(Version: 4, MaxDataBytes: 78, DataCodewordsPerBlock: 80, EcCodewordsPerBlock: 20, BlockCount: 1, AlignmentCenter: 26),
        new(Version: 5, MaxDataBytes: 106, DataCodewordsPerBlock: 108, EcCodewordsPerBlock: 26, BlockCount: 1, AlignmentCenter: 30),
        new(Version: 6, MaxDataBytes: 134, DataCodewordsPerBlock: 68, EcCodewordsPerBlock: 18, BlockCount: 2, AlignmentCenter: 34),
    ];

    // GF(256) log/exp tables using primitive polynomial x^8 + x^4 + x^3 + x^2 + 1 (0x11D).
    private static readonly byte[] GfExp = new byte[512];
    private static readonly byte[] GfLog = new byte[256];

    static AsciiQr()
    {
        int x = 1;
        for (int i = 0; i < 255; i++)
        {
            GfExp[i] = (byte)x;
            GfLog[x] = (byte)i;
            x <<= 1;
            if ((x & 0x100) != 0)
                x ^= 0x11D;
        }
        for (int i = 255; i < 512; i++)
            GfExp[i] = GfExp[i - 255];
    }

    /// <summary>Encodes UTF-8 text as a QR Code matrix (<c>true</c> = dark module, <c>false</c> = light module).</summary>
    /// <param name="text">Text or URL to encode (maximum 134 UTF-8 bytes).</param>
    /// <param name="quietZone">Light module border width added on each side (default 0).</param>
    public static bool[,] EncodeMatrix(string text, int quietZone = 0)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (quietZone < 0)
            throw new ArgumentOutOfRangeException(nameof(quietZone), quietZone, "Quiet zone must be non-negative.");

        byte[] payload = Encoding.UTF8.GetBytes(text);
        if (payload.Length > MaxUtf8Bytes)
        {
            throw new ArgumentException(
                $"QR payload too long ({payload.Length} UTF-8 bytes; maximum supported is {MaxUtf8Bytes} bytes for QR Version 6-L).",
                nameof(text));
        }

        VersionSpec spec = SelectVersion(payload.Length);

        byte[] dataCodewords = EncodeDataCodewords(payload, spec.TotalDataCodewords);
        bool[] streamBits = BuildInterleavedStreamBits(dataCodewords, spec);

        int size = spec.Size;
        var baseModules = new bool[size, size];
        var isFunction = new bool[size, size];

        DrawFunctionPatterns(baseModules, isFunction, spec);
        PlaceDataBits(baseModules, isFunction, streamBits, size);

        int bestPenalty = int.MaxValue;
        bool[,]? bestMatrix = null;

        for (int mask = 0; mask < 8; mask++)
        {
            var candidate = (bool[,])baseModules.Clone();
            ApplyMask(candidate, isFunction, mask, size);
            DrawFormatInfo(candidate, mask, size);

            int penalty = ComputePenalty(candidate, size);
            if (penalty < bestPenalty)
            {
                bestPenalty = penalty;
                bestMatrix = candidate;
            }
        }

        bool[,] symbol = bestMatrix!;
        if (quietZone == 0)
            return symbol;

        int fullSize = size + quietZone * 2;
        var padded = new bool[fullSize, fullSize];
        for (int r = 0; r < size; r++)
            for (int c = 0; c < size; c++)
                padded[r + quietZone, c + quietZone] = symbol[r, c];
        return padded;
    }

    /// <summary>
    /// Renders a QR Code using Unicode half-block characters (<c>▀</c>, <c>▄</c>, <c>█</c>, and space)
    /// so dark modules render crisp with a solid light quiet zone on dark terminals.
    /// </summary>
    public static string RenderTerminal(string text, int quietZone = 2)
    {
        bool[,] matrix = EncodeMatrix(text, quietZone);
        int height = matrix.GetLength(0);
        int width = matrix.GetLength(1);
        int lineCount = (height + 1) / 2;

        var sb = new StringBuilder(lineCount * (width + 1));
        for (int r = 0; r < height; r += 2)
        {
            if (r > 0)
                sb.Append('\n');
            for (int c = 0; c < width; c++)
            {
                bool topDark = matrix[r, c];
                bool bottomDark = r + 1 < height && matrix[r + 1, c];
                sb.Append((topDark, bottomDark) switch
                {
                    (true, true) => ' ',
                    (false, true) => '\u2580',  // ▀ upper light, lower dark
                    (true, false) => '\u2584',  // ▄ upper dark, lower light
                    (false, false) => '\u2588', // █ both light
                });
            }
        }
        return sb.ToString();
    }

    private static VersionSpec SelectVersion(int byteLength)
    {
        foreach (VersionSpec spec in Versions)
        {
            if (byteLength <= spec.MaxDataBytes)
                return spec;
        }
        throw new ArgumentException(
            $"QR payload too long ({byteLength} UTF-8 bytes; maximum supported is {MaxUtf8Bytes} bytes for QR Version 6-L).");
    }

    private static byte[] EncodeDataCodewords(byte[] payload, int totalDataCodewords)
    {
        int totalBits = totalDataCodewords * 8;
        var bits = new List<bool>(totalBits);

        // Mode indicator: Byte mode (0100).
        AppendBits(bits, 0b0100, 4);
        // Character count indicator: 8 bits for Versions 1–9 in Byte mode.
        AppendBits(bits, payload.Length, 8);
        foreach (byte b in payload)
            AppendBits(bits, b, 8);

        // Terminator: up to 4 zero bits.
        int terminatorLen = Math.Min(4, totalBits - bits.Count);
        AppendBits(bits, 0, terminatorLen);

        // Align to byte boundary.
        int padBits = (8 - (bits.Count % 8)) % 8;
        AppendBits(bits, 0, padBits);

        var codewords = new byte[totalDataCodewords];
        int cwCount = bits.Count / 8;
        for (int i = 0; i < cwCount; i++)
        {
            int val = 0;
            for (int b = 0; b < 8; b++)
                val = (val << 1) | (bits[i * 8 + b] ? 1 : 0);
            codewords[i] = (byte)val;
        }

        // Pad codewords alternating 0xEC and 0x11.
        for (int i = cwCount; i < totalDataCodewords; i++)
            codewords[i] = ((i - cwCount) % 2 == 0) ? (byte)0xEC : (byte)0x11;

        return codewords;
    }

    private static bool[] BuildInterleavedStreamBits(byte[] dataCodewords, VersionSpec spec)
    {
        int blocks = spec.BlockCount;
        int dataPerBlock = spec.DataCodewordsPerBlock;
        int ecPerBlock = spec.EcCodewordsPerBlock;

        byte[] generator = BuildRsGenerator(ecPerBlock);
        var dataBlocks = new byte[blocks][];
        var ecBlocks = new byte[blocks][];

        int offset = 0;
        for (int b = 0; b < blocks; b++)
        {
            var block = new byte[dataPerBlock];
            Array.Copy(dataCodewords, offset, block, 0, dataPerBlock);
            offset += dataPerBlock;

            dataBlocks[b] = block;
            ecBlocks[b] = ComputeReedSolomon(block, generator, ecPerBlock);
        }

        int totalCodewords = (dataPerBlock + ecPerBlock) * blocks;
        var stream = new bool[totalCodewords * 8];
        int bitPos = 0;

        for (int i = 0; i < dataPerBlock; i++)
            for (int b = 0; b < blocks; b++)
                WriteByteBits(stream, ref bitPos, dataBlocks[b][i]);

        for (int i = 0; i < ecPerBlock; i++)
            for (int b = 0; b < blocks; b++)
                WriteByteBits(stream, ref bitPos, ecBlocks[b][i]);

        return stream;
    }

    private static byte[] BuildRsGenerator(int degree)
    {
        byte[] gen = [1];
        for (int i = 0; i < degree; i++)
        {
            var next = new byte[gen.Length + 1];
            byte factor = GfExp[i];
            for (int j = 0; j < gen.Length; j++)
            {
                next[j] ^= gen[j];
                next[j + 1] ^= GfMul(gen[j], factor);
            }
            gen = next;
        }
        return gen;
    }

    private static byte[] ComputeReedSolomon(byte[] data, byte[] generator, int ecCount)
    {
        var rem = new byte[ecCount];
        for (int i = 0; i < data.Length; i++)
        {
            byte factor = (byte)(data[i] ^ rem[0]);
            Array.Copy(rem, 1, rem, 0, ecCount - 1);
            rem[ecCount - 1] = 0;
            if (factor != 0)
            {
                for (int j = 0; j < ecCount; j++)
                    rem[j] ^= GfMul(generator[j + 1], factor);
            }
        }
        return rem;
    }

    private static byte GfMul(byte a, byte b)
        => (a == 0 || b == 0) ? (byte)0 : GfExp[GfLog[a] + GfLog[b]];

    private static void DrawFunctionPatterns(bool[,] modules, bool[,] isFunction, VersionSpec spec)
    {
        int size = spec.Size;

        // Finder patterns (7x7) and light separators (8x8 area).
        DrawFinderWithSeparator(modules, isFunction, size, 0, 0);
        DrawFinderWithSeparator(modules, isFunction, size, 0, size - 7);
        DrawFinderWithSeparator(modules, isFunction, size, size - 7, 0);

        // Timing patterns along row 6 and column 6.
        for (int i = 8; i <= size - 9; i++)
        {
            bool dark = (i % 2) == 0;
            SetFunction(modules, isFunction, 6, i, dark);
            SetFunction(modules, isFunction, i, 6, dark);
        }

        // Alignment pattern (Versions 2–6 have a single non-overlapping 5x5 pattern).
        if (spec.AlignmentCenter > 0)
        {
            int center = spec.AlignmentCenter;
            for (int dr = -2; dr <= 2; dr++)
            {
                for (int dc = -2; dc <= 2; dc++)
                {
                    int dist = Math.Max(Math.Abs(dr), Math.Abs(dc));
                    bool dark = dist == 0 || dist == 2;
                    SetFunction(modules, isFunction, center + dr, center + dc, dark);
                }
            }
        }

        // Reserve both 15-bit format information strips before placing data bits.
        ReserveFormatInfo(isFunction, size);

        // Fixed dark module at (4 * version + 9, 8) == (size - 8, 8).
        SetFunction(modules, isFunction, size - 8, 8, true);
    }

    private static void DrawFinderWithSeparator(bool[,] modules, bool[,] isFunction, int size, int top, int left)
    {
        for (int r = top - 1; r <= top + 7; r++)
        {
            if (r < 0 || r >= size) continue;
            for (int c = left - 1; c <= left + 7; c++)
            {
                if (c < 0 || c >= size) continue;
                int dr = r - top;
                int dc = c - left;
                bool inFinder = dr >= 0 && dr <= 6 && dc >= 0 && dc <= 6;
                bool dark = false;
                if (inFinder)
                {
                    int dist = Math.Max(Math.Abs(dr - 3), Math.Abs(dc - 3));
                    dark = dist == 0 || dist == 1 || dist == 3;
                }
                SetFunction(modules, isFunction, r, c, dark);
            }
        }
    }

    private static void ReserveFormatInfo(bool[,] isFunction, int size)
    {
        // Copy 1 (around top-left finder).
        for (int c = 0; c <= 5; c++) isFunction[8, c] = true;
        isFunction[8, 7] = true;
        isFunction[8, 8] = true;
        isFunction[7, 8] = true;
        for (int r = 0; r <= 5; r++) isFunction[r, 8] = true;

        // Copy 2 (bottom-left vertical + top-right horizontal).
        for (int r = size - 7; r <= size - 1; r++) isFunction[r, 8] = true;
        for (int c = size - 8; c <= size - 1; c++) isFunction[8, c] = true;
    }

    private static void DrawFormatInfo(bool[,] modules, int mask, int size)
    {
        int formatBits = ComputeFormatBits(EcLevelIndicatorL, mask);

        // Copy 1: MSB (bit 14) at (8,0) .. LSB (bit 0) at (0,8), skipping timing row/col 6.
        for (int i = 0; i <= 5; i++)
            modules[8, i] = GetBit(formatBits, 14 - i);
        modules[8, 7] = GetBit(formatBits, 8);
        modules[8, 8] = GetBit(formatBits, 7);
        modules[7, 8] = GetBit(formatBits, 6);
        for (int i = 0; i <= 5; i++)
            modules[5 - i, 8] = GetBit(formatBits, 5 - i);

        // Copy 2: MSB (bit 14) at (size-1,8) .. bit 8 at (size-7,8); bit 7 at (8,size-8) .. LSB (bit 0) at (8,size-1).
        for (int i = 0; i < 7; i++)
            modules[size - 1 - i, 8] = GetBit(formatBits, 14 - i);
        for (int i = 0; i < 8; i++)
            modules[8, size - 8 + i] = GetBit(formatBits, 7 - i);
    }

    private static int ComputeFormatBits(int ecIndicator, int mask)
    {
        int data = (ecIndicator << 3) | mask;
        int rem = data << 10;
        for (int i = 14; i >= 10; i--)
        {
            if (((rem >> i) & 1) != 0)
                rem ^= FormatPoly << (i - 10);
        }
        return ((data << 10) | rem) ^ FormatMask;
    }

    private static void PlaceDataBits(bool[,] modules, bool[,] isFunction, bool[] streamBits, int size)
    {
        int bitIndex = 0;
        bool upward = true;

        for (int col = size - 1; col > 0; col -= 2)
        {
            if (col == 6)
                col--; // Skip vertical timing pattern column.

            for (int step = 0; step < size; step++)
            {
                int row = upward ? (size - 1 - step) : step;
                for (int dx = 0; dx < 2; dx++)
                {
                    int c = col - dx;
                    if (!isFunction[row, c])
                    {
                        modules[row, c] = bitIndex < streamBits.Length && streamBits[bitIndex];
                        bitIndex++;
                    }
                }
            }
            upward = !upward;
        }
    }

    private static void ApplyMask(bool[,] modules, bool[,] isFunction, int mask, int size)
    {
        for (int r = 0; r < size; r++)
        {
            for (int c = 0; c < size; c++)
            {
                if (isFunction[r, c]) continue;
                bool invert = mask switch
                {
                    0 => ((r + c) % 2) == 0,
                    1 => (r % 2) == 0,
                    2 => (c % 3) == 0,
                    3 => ((r + c) % 3) == 0,
                    4 => (((r / 2) + (c / 3)) % 2) == 0,
                    5 => (((r * c) % 2) + ((r * c) % 3)) == 0,
                    6 => ((((r * c) % 2) + ((r * c) % 3)) % 2) == 0,
                    7 => ((((r + c) % 2) + ((r * c) % 3)) % 2) == 0,
                    _ => false,
                };
                if (invert)
                    modules[r, c] = !modules[r, c];
            }
        }
    }

    private static int ComputePenalty(bool[,] m, int size)
    {
        int penalty = 0;

        // Rule 1: Runs of >= 5 identical modules in rows and columns.
        for (int r = 0; r < size; r++)
            penalty += ScoreRunsRow(m, r, size);
        for (int c = 0; c < size; c++)
            penalty += ScoreRunsCol(m, c, size);

        // Rule 2: 2x2 blocks of identical modules.
        for (int r = 0; r < size - 1; r++)
        {
            for (int c = 0; c < size - 1; c++)
            {
                bool v = m[r, c];
                if (m[r, c + 1] == v && m[r + 1, c] == v && m[r + 1, c + 1] == v)
                    penalty += 3;
            }
        }

        // Rule 3: Finder-like 1:1:3:1:1 patterns bordered by 4 light modules on either side.
        for (int r = 0; r < size; r++)
            for (int c = 0; c <= size - 11; c++)
                if (IsFinderLikeRow(m, r, c))
                    penalty += 40;

        for (int c = 0; c < size; c++)
            for (int r = 0; r <= size - 11; r++)
                if (IsFinderLikeCol(m, r, c))
                    penalty += 40;

        // Rule 4: Deviation of dark module proportion from 50%.
        int dark = 0;
        int total = size * size;
        for (int r = 0; r < size; r++)
            for (int c = 0; c < size; c++)
                if (m[r, c])
                    dark++;

        int pct = (dark * 100) / total;
        int prev5 = (pct / 5) * 5;
        int next5 = prev5 + 5;
        penalty += Math.Min(Math.Abs(prev5 - 50), Math.Abs(next5 - 50)) * 2;

        return penalty;
    }

    private static int ScoreRunsRow(bool[,] m, int r, int size)
    {
        int score = 0;
        bool last = m[r, 0];
        int run = 1;
        for (int c = 1; c < size; c++)
        {
            if (m[r, c] == last)
            {
                run++;
            }
            else
            {
                if (run >= 5) score += run - 2;
                last = m[r, c];
                run = 1;
            }
        }
        if (run >= 5) score += run - 2;
        return score;
    }

    private static int ScoreRunsCol(bool[,] m, int c, int size)
    {
        int score = 0;
        bool last = m[0, c];
        int run = 1;
        for (int r = 1; r < size; r++)
        {
            if (m[r, c] == last)
            {
                run++;
            }
            else
            {
                if (run >= 5) score += run - 2;
                last = m[r, c];
                run = 1;
            }
        }
        if (run >= 5) score += run - 2;
        return score;
    }

    private static bool IsFinderLikeRow(bool[,] m, int r, int c)
    {
        bool p1 = m[r, c] && !m[r, c + 1] && m[r, c + 2] && m[r, c + 3] && m[r, c + 4] && !m[r, c + 5] && m[r, c + 6]
                  && !m[r, c + 7] && !m[r, c + 8] && !m[r, c + 9] && !m[r, c + 10];
        bool p2 = !m[r, c] && !m[r, c + 1] && !m[r, c + 2] && !m[r, c + 3]
                  && m[r, c + 4] && !m[r, c + 5] && m[r, c + 6] && m[r, c + 7] && m[r, c + 8] && !m[r, c + 9] && m[r, c + 10];
        return p1 || p2;
    }

    private static bool IsFinderLikeCol(bool[,] m, int r, int c)
    {
        bool p1 = m[r, c] && !m[r + 1, c] && m[r + 2, c] && m[r + 3, c] && m[r + 4, c] && !m[r + 5, c] && m[r + 6, c]
                  && !m[r + 7, c] && !m[r + 8, c] && !m[r + 9, c] && !m[r + 10, c];
        bool p2 = !m[r, c] && !m[r + 1, c] && !m[r + 2, c] && !m[r + 3, c]
                  && m[r + 4, c] && !m[r + 5, c] && m[r + 6, c] && m[r + 7, c] && m[r + 8, c] && !m[r + 9, c] && m[r + 10, c];
        return p1 || p2;
    }

    private static void SetFunction(bool[,] modules, bool[,] isFunction, int r, int c, bool dark)
    {
        modules[r, c] = dark;
        isFunction[r, c] = true;
    }

    private static void AppendBits(List<bool> target, int value, int bitCount)
    {
        for (int i = bitCount - 1; i >= 0; i--)
            target.Add(((value >> i) & 1) != 0);
    }

    private static void WriteByteBits(bool[] target, ref int pos, byte value)
    {
        for (int i = 7; i >= 0; i--)
            target[pos++] = ((value >> i) & 1) != 0;
    }

    private static bool GetBit(int value, int bitIndex) => ((value >> bitIndex) & 1) != 0;
}
