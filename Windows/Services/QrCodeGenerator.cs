using System;
using System.Collections.Generic;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Bssist.Services;

/// <summary>
/// Self-contained ISO/IEC 18004 QR Code generator (ECC Level L, Versions 1..10) producing a crisp WPF WriteableBitmap.
/// </summary>
public static class QrCodeGenerator
{
    // Total data codewords and ECC codewords per block for ECC Level L (Versions 1..10, 1 or 2 blocks)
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
        (274, 18, 4, [6, 28, 50])
    ];

    public static BitmapSource CreateQrBitmap(string text, int pixelSize = 200)
    {
        byte[] payload = Encoding.UTF8.GetBytes(text);
        int version = 1;
        while (version <= 10)
        {
            int cap = VersionTable[version].TotalDataBytes - (version <= 9 ? 2 : 3);
            if (payload.Length <= cap) break;
            version++;
        }
        if (version > 10) version = 10;

        bool[,] modules = EncodeMatrix(payload, version);
        int n = modules.GetLength(0);
        int quiet = 2;
        int totalModules = n + quiet * 2;
        int scale = Math.Max(4, pixelSize / totalModules);
        int imgSize = totalModules * scale;

        var bmp = new WriteableBitmap(imgSize, imgSize, 96, 96, PixelFormats.Bgra32, null);
        int[] pixels = new int[imgSize * imgSize];
        Array.Fill(pixels, unchecked((int)0xFFFFFFFF));

        for (int y = 0; y < n; y++)
        {
            for (int x = 0; x < n; x++)
            {
                if (!modules[y, x]) continue;
                int startY = (y + quiet) * scale;
                int startX = (x + quiet) * scale;
                for (int dy = 0; dy < scale; dy++)
                {
                    int rowOffset = (startY + dy) * imgSize + startX;
                    for (int dx = 0; dx < scale; dx++)
                    {
                        pixels[rowOffset + dx] = unchecked((int)0xFF111113);
                    }
                }
            }
        }

        bmp.WritePixels(new Int32Rect(0, 0, imgSize, imgSize), pixels, imgSize * 4, 0);
        bmp.Freeze();
        return bmp;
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
        for (int i = 0; i < bits.Count / 8; i++)
        {
            int val = 0;
            for (int j = 0; j < 8; j++) val = (val << 1) | (bits[i * 8 + j] ? 1 : 0);
            dataBytes[i] = (byte)val;
        }
        byte[] padBytes = [0xEC, 0x11];
        for (int i = bits.Count / 8, p = 0; i < spec.TotalDataBytes; i++, p ^= 1)
        {
            dataBytes[i] = padBytes[p];
        }

        // Split into blocks & compute Reed-Solomon ECC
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
        bool[,] modules = new bool[size, size];
        bool[,] isFunction = new bool[size, size];

        DrawFunctionPatterns(modules, isFunction, version, size, spec.AlignCenters);
        DrawCodewords(modules, isFunction, interleaved, size);

        // Apply Mask 0 ((row + col) % 2 == 0) and Format Info for ECC Level L (01) + Mask 0 (000)
        for (int r = 0; r < size; r++)
        {
            for (int c = 0; c < size; c++)
            {
                if (!isFunction[r, c] && ((r + c) % 2 == 0))
                {
                    modules[r, c] = !modules[r, c];
                }
            }
        }
        DrawFormatBits(modules, isFunction, size, mask: 0);
        return modules;
    }

    private static void DrawFunctionPatterns(bool[,] modules, bool[,] isFunction, int version, int size, int[] align)
    {
        for (int i = 0; i < size; i++)
        {
            SetFunctionModule(modules, isFunction, 6, i, i % 2 == 0);
            SetFunctionModule(modules, isFunction, i, 6, i % 2 == 0);
        }

        DrawFinderPattern(modules, isFunction, 3, 3, size);
        DrawFinderPattern(modules, isFunction, size - 4, 3, size);
        DrawFinderPattern(modules, isFunction, 3, size - 4, size);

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

        // Reserve format bits
        for (int i = 0; i <= 8; i++)
        {
            if (i != 6)
            {
                isFunction[8, i] = true;
                isFunction[i, 8] = true;
            }
        }
        for (int i = 0; i < 8; i++)
        {
            isFunction[8, size - 1 - i] = true;
            isFunction[size - 1 - i, 8] = true;
        }
        SetFunctionModule(modules, isFunction, size - 8, 8, true);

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

    private static void DrawFinderPattern(bool[,] modules, bool[,] isFunction, int cy, int cx, int size)
    {
        for (int dy = -4; dy <= 4; dy++)
        {
            for (int dx = -4; dx <= 4; dx++)
            {
                int y = cy + dy, x = cx + dx;
                if (y >= 0 && y < size && x >= 0 && x < size)
                {
                    int dist = Math.Max(Math.Abs(dx), Math.Abs(dy));
                    SetFunctionModule(modules, isFunction, y, x, dist != 2 && dist != 4);
                }
            }
        }
    }

    private static void DrawAlignmentPattern(bool[,] modules, bool[,] isFunction, int cy, int cx)
    {
        for (int dy = -2; dy <= 2; dy++)
        {
            for (int dx = -2; dx <= 2; dx++)
            {
                SetFunctionModule(modules, isFunction, cy + dy, cx + dx, Math.Max(Math.Abs(dx), Math.Abs(dy)) != 1);
            }
        }
    }

    private static void DrawFormatBits(bool[,] modules, bool[,] isFunction, int size, int mask)
    {
        int data = (0b01 << 3) | mask; // ECC Level L = 01
        int rem = data;
        for (int i = 0; i < 10; i++) rem = (rem << 1) ^ ((rem >> 9) * 0x537);
        int bits = ((data << 10) | rem) ^ 0x5412;

        for (int i = 0; i <= 5; i++) SetFunctionModule(modules, isFunction, 8, i, GetBit(bits, i));
        SetFunctionModule(modules, isFunction, 8, 7, GetBit(bits, 6));
        SetFunctionModule(modules, isFunction, 8, 8, GetBit(bits, 7));
        SetFunctionModule(modules, isFunction, 7, 8, GetBit(bits, 8));
        for (int i = 9; i < 15; i++) SetFunctionModule(modules, isFunction, 14 - i, 8, GetBit(bits, i));

        for (int i = 0; i < 8; i++) SetFunctionModule(modules, isFunction, size - 1 - i, 8, GetBit(bits, i));
        for (int i = 8; i < 15; i++) SetFunctionModule(modules, isFunction, 8, size - 15 + i, GetBit(bits, i));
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
                    int x = right - j;
                    bool upward = ((right + 1) & 2) == 0;
                    int y = upward ? size - 1 - vert : vert;
                    if (!isFunction[y, x] && i < codewords.Count * 8)
                    {
                        modules[y, x] = GetBit(codewords[i >> 3], 7 - (i & 7));
                        i++;
                    }
                }
            }
        }
    }

    private static void SetFunctionModule(bool[,] modules, bool[,] isFunction, int y, int x, bool isDark)
    {
        modules[y, x] = isDark;
        isFunction[y, x] = true;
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
