using System;
using System.Collections.Generic;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Bssist.Services;

/// <summary>
/// Self-contained ISO/IEC 18004 QR Code generator (ECC Level L, Versions 1..15, optimal 8-mask selection)
/// producing a crisp WPF WriteableBitmap.
/// </summary>
public static class QrCodeGenerator
{
    // ISO/IEC 18004 Table 9 for ECC Level L (Versions 1..15)
    // (TotalDataBytes, EccPerBlock, NumBlocks, AlignmentPatternCenters)
    private static readonly (int TotalDataBytes, int EccPerBlock, int NumBlocks, int[] AlignCenters)[] VersionTable =
    [
        (0, 0, 0, []), // dummy 0
        (19, 7, 1, []),
        (34, 10, 1, [6, 18]),
        (55, 15, 1, [6, 22]),
        (80, 20, 1, [6, 26]),
        (108, 26, 1, [6, 30]),
        (136, 18, 2, [6, 34]),
        (156, 20, 2, [6, 22, 38]),
        (194, 24, 2, [6, 24, 42]),
        (232, 30, 2, [6, 26, 46]),
        (274, 18, 4, [6, 28, 50]),
        (324, 20, 4, [6, 30, 54]),
        (370, 24, 4, [6, 32, 58]),
        (428, 26, 4, [6, 34, 62]),
        (461, 30, 4, [6, 26, 46, 66]),
        (523, 22, 6, [6, 26, 48, 70])
    ];

    public static BitmapSource CreateQrBitmap(string text, int pixelSize = 240)
    {
        bool[,] modules = EncodeMatrix(text);
        int n = modules.GetLength(0);
        int quiet = 4; // ISO/IEC 18004 mandatory 4-module quiet zone
        int totalModules = n + quiet * 2;
        int scale = Math.Max(4, pixelSize / totalModules);
        int imgSize = totalModules * scale;

        var bmp = new WriteableBitmap(imgSize, imgSize, 96, 96, PixelFormats.Bgra32, null);
        int[] pixels = new int[imgSize * imgSize];
        Array.Fill(pixels, unchecked((int)0xFFFFFFFF));

        for (int row = 0; row < n; row++)
        {
            for (int col = 0; col < n; col++)
            {
                if (!modules[row, col]) continue;
                int startY = (row + quiet) * scale;
                int startX = (col + quiet) * scale;
                for (int dy = 0; dy < scale; dy++)
                {
                    int rowOffset = (startY + dy) * imgSize + startX;
                    for (int dx = 0; dx < scale; dx++)
                    {
                        pixels[rowOffset + dx] = unchecked((int)0xFF000000);
                    }
                }
            }
        }

        bmp.WritePixels(new Int32Rect(0, 0, imgSize, imgSize), pixels, imgSize * 4, 0);
        bmp.Freeze();
        return bmp;
    }

    public static bool[,] EncodeMatrix(string text)
    {
        byte[] payload = Encoding.UTF8.GetBytes(text);
        int version = 1;
        while (version < VersionTable.Length)
        {
            int overheadBytes = version <= 9 ? 2 : 3; // 4-bit mode + 8/16-bit length + 4-bit terminator
            int cap = VersionTable[version].TotalDataBytes - overheadBytes;
            if (payload.Length <= cap) break;
            version++;
        }
        if (version >= VersionTable.Length)
            throw new InvalidOperationException("二维码内容超出最大编码长度");

        return EncodeMatrix(payload, version);
    }

    private static bool[,] EncodeMatrix(byte[] data, int version)
    {
        var spec = VersionTable[version];
        var bits = new List<bool>(spec.TotalDataBytes * 8);

        // Mode indicator: Byte mode = 0100
        AppendBits(bits, 0b0100, 4);
        int countBits = version <= 9 ? 8 : 16;
        AppendBits(bits, data.Length, countBits);
        foreach (byte b in data) AppendBits(bits, b, 8);

        int maxBits = spec.TotalDataBytes * 8;
        int terminator = Math.Min(4, maxBits - bits.Count);
        AppendBits(bits, 0, terminator);
        while (bits.Count % 8 != 0) bits.Add(false);

        byte[] dataBytes = new byte[spec.TotalDataBytes];
        int filledBytes = bits.Count / 8;
        for (int i = 0; i < filledBytes; i++)
        {
            int val = 0;
            for (int j = 0; j < 8; j++) val = (val << 1) | (bits[i * 8 + j] ? 1 : 0);
            dataBytes[i] = (byte)val;
        }
        byte[] padBytes = [0xEC, 0x11];
        for (int i = filledBytes, p = 0; i < spec.TotalDataBytes; i++, p ^= 1)
        {
            dataBytes[i] = padBytes[p];
        }

        // Split into Reed-Solomon blocks & interleave
        int numBlocks = spec.NumBlocks;
        int shortBlockLen = spec.TotalDataBytes / numBlocks;
        int numLongBlocks = spec.TotalDataBytes % numBlocks;
        int numShortBlocks = numBlocks - numLongBlocks;

        var dataBlocks = new byte[numBlocks][];
        var eccBlocks = new byte[numBlocks][];
        byte[] genPoly = BuildGeneratorPolynomial(spec.EccPerBlock);

        int offset = 0;
        for (int b = 0; b < numBlocks; b++)
        {
            int len = shortBlockLen + (b >= numShortBlocks ? 1 : 0);
            dataBlocks[b] = new byte[len];
            Array.Copy(dataBytes, offset, dataBlocks[b], 0, len);
            offset += len;
            eccBlocks[b] = ComputeReedSolomon(dataBlocks[b], genPoly, spec.EccPerBlock);
        }

        var interleaved = new List<byte>(spec.TotalDataBytes + numBlocks * spec.EccPerBlock);
        int maxDataLen = shortBlockLen + (numLongBlocks > 0 ? 1 : 0);
        for (int i = 0; i < maxDataLen; i++)
        {
            for (int b = 0; b < numBlocks; b++)
            {
                if (i < dataBlocks[b].Length) interleaved.Add(dataBlocks[b][i]);
            }
        }
        for (int i = 0; i < spec.EccPerBlock; i++)
        {
            for (int b = 0; b < numBlocks; b++)
            {
                interleaved.Add(eccBlocks[b][i]);
            }
        }

        int size = version * 4 + 17;
        bool[,] baseModules = new bool[size, size];
        bool[,] isFunction = new bool[size, size];

        DrawFunctionPatterns(baseModules, isFunction, version, size, spec.AlignCenters);
        DrawCodewords(baseModules, isFunction, interleaved, size);

        // Evaluate all 8 ISO/IEC 18004 masks and pick the lowest penalty
        int bestMask = 0;
        int bestPenalty = int.MaxValue;
        bool[,] bestModules = baseModules;

        for (int mask = 0; mask < 8; mask++)
        {
            bool[,] candidate = (bool[,])baseModules.Clone();
            ApplyMask(candidate, isFunction, size, mask);
            DrawFormatBits(candidate, isFunction, size, mask);
            int penalty = ComputePenaltyScore(candidate, size);
            if (penalty < bestPenalty)
            {
                bestPenalty = penalty;
                bestMask = mask;
                bestModules = candidate;
            }
        }

        _ = bestMask;
        return bestModules;
    }

    private static void DrawFunctionPatterns(bool[,] modules, bool[,] isFunction, int version, int size, int[] align)
    {
        // Timing patterns (row 6 and col 6)
        for (int i = 0; i < size; i++)
        {
            SetFunctionModule(modules, isFunction, 6, i, i % 2 == 0);
            SetFunctionModule(modules, isFunction, i, 6, i % 2 == 0);
        }

        // Three 7x7 finder patterns + 1-module white separator
        DrawFinderPattern(modules, isFunction, 3, 3, size);
        DrawFinderPattern(modules, isFunction, 3, size - 4, size);
        DrawFinderPattern(modules, isFunction, size - 4, 3, size);

        // Alignment patterns (5x5)
        int n = align.Length;
        for (int i = 0; i < n; i++)
        {
            for (int j = 0; j < n; j++)
            {
                if ((i == 0 && j == 0) || (i == 0 && j == n - 1) || (i == n - 1 && j == 0))
                    continue;
                DrawAlignmentPattern(modules, isFunction, align[i], align[j]);
            }
        }

        // Reserve format information areas (exact coordinates matching DrawFormatBits)
        DrawFormatBits(modules, isFunction, size, mask: 0);

        // Version information (Versions 7..40)
        if (version >= 7)
        {
            int rem = version;
            for (int i = 0; i < 12; i++) rem = (rem << 1) ^ ((rem >> 11) * 0x1F25);
            int bits = (version << 12) | rem;
            for (int i = 0; i < 18; i++)
            {
                bool bit = ((bits >> i) & 1) != 0;
                int a = size - 11 + (i % 3);
                int b = i / 3;
                SetFunctionModule(modules, isFunction, a, b, bit);
                SetFunctionModule(modules, isFunction, b, a, bit);
            }
        }
    }

    private static void DrawFinderPattern(bool[,] modules, bool[,] isFunction, int centerRow, int centerCol, int size)
    {
        for (int dy = -4; dy <= 4; dy++)
        {
            for (int dx = -4; dx <= 4; dx++)
            {
                int row = centerRow + dy;
                int col = centerCol + dx;
                if (row >= 0 && row < size && col >= 0 && col < size)
                {
                    int dist = Math.Max(Math.Abs(dx), Math.Abs(dy));
                    SetFunctionModule(modules, isFunction, row, col, dist != 2 && dist != 4);
                }
            }
        }
    }

    private static void DrawAlignmentPattern(bool[,] modules, bool[,] isFunction, int centerRow, int centerCol)
    {
        for (int dy = -2; dy <= 2; dy++)
        {
            for (int dx = -2; dx <= 2; dx++)
            {
                SetFunctionModule(modules, isFunction, centerRow + dy, centerCol + dx, Math.Max(Math.Abs(dx), Math.Abs(dy)) != 1);
            }
        }
    }

    /// <summary>
    /// Draws both copies of the 15-bit format information + fixed dark module using strict (row, col) coordinates.
    /// Verified against ISO/IEC 18004 Figure 25.
    /// </summary>
    private static void DrawFormatBits(bool[,] modules, bool[,] isFunction, int size, int mask)
    {
        int data = (0b01 << 3) | mask; // ECC Level L = 01
        int rem = data;
        for (int i = 0; i < 10; i++) rem = (rem << 1) ^ ((rem >> 9) * 0x537);
        int bits = ((data << 10) | rem) ^ 0x5412;

        // Copy 1 (around top-left finder):
        // Col 8 top-to-bottom gets bits 0..7 (skipping row 6 timing pattern)
        for (int i = 0; i <= 5; i++)
            SetFunctionModule(modules, isFunction, i, 8, GetBit(bits, i));
        SetFunctionModule(modules, isFunction, 7, 8, GetBit(bits, 6));
        SetFunctionModule(modules, isFunction, 8, 8, GetBit(bits, 7));
        // Row 8 right-to-left gets bits 8..14 (skipping col 6 timing pattern)
        SetFunctionModule(modules, isFunction, 8, 7, GetBit(bits, 8));
        for (int i = 9; i < 15; i++)
            SetFunctionModule(modules, isFunction, 8, 14 - i, GetBit(bits, i));

        // Copy 2:
        // Top-right horizontal strip (row 8, right-to-left) gets bits 0..7
        for (int i = 0; i < 8; i++)
            SetFunctionModule(modules, isFunction, 8, size - 1 - i, GetBit(bits, i));
        // Bottom-left vertical strip (col 8, top-to-bottom) gets bits 8..14
        for (int i = 8; i < 15; i++)
            SetFunctionModule(modules, isFunction, size - 15 + i, 8, GetBit(bits, i));

        // Fixed dark module at (row = size - 8, col = 8)
        SetFunctionModule(modules, isFunction, size - 8, 8, true);
    }

    private static void DrawCodewords(bool[,] modules, bool[,] isFunction, List<byte> codewords, int size)
    {
        int i = 0;
        for (int right = size - 1; right >= 1; right -= 2)
        {
            if (right == 6) right = 5;
            for (int vert = 0; vert < size; vert++)
            {
                for (int j = 0; j < 2; j++)
                {
                    int col = right - j;
                    bool upward = ((right + 1) & 2) == 0;
                    int row = upward ? size - 1 - vert : vert;
                    if (!isFunction[row, col] && i < codewords.Count * 8)
                    {
                        modules[row, col] = GetBit(codewords[i >> 3], 7 - (i & 7));
                        i++;
                    }
                }
            }
        }
    }

    private static void ApplyMask(bool[,] modules, bool[,] isFunction, int size, int mask)
    {
        for (int r = 0; r < size; r++)
        {
            for (int c = 0; c < size; c++)
            {
                if (isFunction[r, c]) continue;
                bool invert = mask switch
                {
                    0 => (r + c) % 2 == 0,
                    1 => r % 2 == 0,
                    2 => c % 3 == 0,
                    3 => (r + c) % 3 == 0,
                    4 => ((r / 2) + (c / 3)) % 2 == 0,
                    5 => ((r * c) % 2) + ((r * c) % 3) == 0,
                    6 => (((r * c) % 2) + ((r * c) % 3)) % 2 == 0,
                    7 => (((r + c) % 2) + ((r * c) % 3)) % 2 == 0,
                    _ => false
                };
                if (invert) modules[r, c] = !modules[r, c];
            }
        }
    }

    private static int ComputePenaltyScore(bool[,] modules, int size)
    {
        int score = 0;

        // N1: adjacent same-color modules in rows and columns
        for (int r = 0; r < size; r++)
        {
            int runLen = 1;
            for (int c = 1; c < size; c++)
            {
                if (modules[r, c] == modules[r, c - 1])
                {
                    runLen++;
                    if (runLen == 5) score += 3;
                    else if (runLen > 5) score += 1;
                }
                else runLen = 1;
            }
        }
        for (int c = 0; c < size; c++)
        {
            int runLen = 1;
            for (int r = 1; r < size; r++)
            {
                if (modules[r, c] == modules[r - 1, c])
                {
                    runLen++;
                    if (runLen == 5) score += 3;
                    else if (runLen > 5) score += 1;
                }
                else runLen = 1;
            }
        }

        // N2: 2x2 same-color blocks
        for (int r = 0; r < size - 1; r++)
        {
            for (int c = 0; c < size - 1; c++)
            {
                bool v = modules[r, c];
                if (v == modules[r, c + 1] && v == modules[r + 1, c] && v == modules[r + 1, c + 1])
                    score += 3;
            }
        }

        // N3: finder-like 1:1:3:1:1 patterns
        for (int r = 0; r < size; r++)
        {
            for (int c = 0; c <= size - 11; c++)
            {
                if (IsFinderLikeRow(modules, r, c)) score += 40;
            }
        }
        for (int c = 0; c < size; c++)
        {
            for (int r = 0; r <= size - 11; r++)
            {
                if (IsFinderLikeCol(modules, r, c)) score += 40;
            }
        }

        // N4: dark/light module balance
        int dark = 0;
        for (int r = 0; r < size; r++)
            for (int c = 0; c < size; c++)
                if (modules[r, c]) dark++;
        int total = size * size;
        int k = Math.Abs(dark * 20 - total * 10) / total;
        score += k * 10;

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

    private static void SetFunctionModule(bool[,] modules, bool[,] isFunction, int row, int col, bool isDark)
    {
        modules[row, col] = isDark;
        isFunction[row, col] = true;
    }

    private static bool GetBit(int x, int i) => ((x >> i) & 1) != 0;

    private static void AppendBits(List<bool> bits, int val, int len)
    {
        for (int i = len - 1; i >= 0; i--) bits.Add(((val >> i) & 1) != 0);
    }

    private static byte[] BuildGeneratorPolynomial(int degree)
    {
        byte[] result = new byte[degree];
        result[degree - 1] = 1;
        int root = 1;
        for (int i = 0; i < degree; i++)
        {
            for (int j = 0; j < degree; j++)
            {
                result[j] = GfMultiply(result[j], (byte)root);
                if (j + 1 < degree) result[j] ^= result[j + 1];
            }
            root = GfMultiply((byte)root, 0x02);
        }
        return result;
    }

    private static byte[] ComputeReedSolomon(byte[] data, byte[] generator, int degree)
    {
        byte[] result = new byte[degree];
        foreach (byte b in data)
        {
            byte factor = (byte)(b ^ result[0]);
            Array.Copy(result, 1, result, 0, degree - 1);
            result[degree - 1] = 0;
            for (int i = 0; i < degree; i++)
            {
                result[i] ^= GfMultiply(generator[i], factor);
            }
        }
        return result;
    }

    private static byte GfMultiply(byte x, byte y)
    {
        int z = 0;
        for (int i = 7; i >= 0; i--)
        {
            z = (z << 1) ^ ((z >> 7) * 0x11D);
            z ^= ((y >> i) & 1) * x;
        }
        return (byte)z;
    }
}
