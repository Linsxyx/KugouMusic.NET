using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace KaMusic.LocalRec.Qr;

/// <summary>
///     Zero-dependency, AOT-safe ISO/IEC 18004 QR Code (ECC Level M, Byte mode, Versions 1..10) + PNG encoder.
/// </summary>
public static class QrPngEncoder
{
    private readonly record struct VersionSpec(
        int Version,
        int EcPerBlock,
        int Group1Blocks,
        int Group1Data,
        int Group2Blocks,
        int Group2Data,
        int[] AlignCoords)
    {
        public int Size => Version * 4 + 17;
        public int TotalDataCodewords => Group1Blocks * Group1Data + Group2Blocks * Group2Data;
        public int CharCountBits => Version <= 9 ? 8 : 16;
    }

    // ISO/IEC 18004 Table 9 — Error Correction Level M (15%)
    private static readonly VersionSpec[] Specs =
    [
        new(1, 10, 1, 16, 0, 0, []),
        new(2, 16, 1, 28, 0, 0, [6, 18]),
        new(3, 26, 1, 44, 0, 0, [6, 22]),
        new(4, 18, 2, 32, 0, 0, [6, 26]),
        new(5, 24, 2, 43, 0, 0, [6, 30]),
        new(6, 16, 4, 27, 0, 0, [6, 34]),
        new(7, 18, 4, 31, 0, 0, [6, 22, 38]),
        new(8, 22, 2, 38, 2, 39, [6, 24, 42]),
        new(9, 22, 3, 36, 2, 37, [6, 26, 46]),
        new(10, 26, 4, 43, 1, 44, [6, 28, 50])
    ];

    public static bool[,] EncodeMatrix(string text)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        var payload = Encoding.UTF8.GetBytes(text);

        var spec = SelectVersion(payload.Length);
        var dataCodewords = BuildDataCodewords(payload, spec);
        var allCodewords = BuildInterleavedCodewords(dataCodewords, spec);

        var size = spec.Size;
        var modules = new bool[size, size];
        var isFunction = new bool[size, size];

        DrawFunctionPatterns(modules, isFunction, spec);
        DrawCodewords(modules, isFunction, allCodewords);

        var bestMask = 0;
        var bestPenalty = int.MaxValue;
        for (var mask = 0; mask < 8; mask++)
        {
            ApplyMask(modules, isFunction, mask);
            DrawFormatBits(modules, mask);
            var penalty = ComputePenalty(modules);
            if (penalty < bestPenalty)
            {
                bestPenalty = penalty;
                bestMask = mask;
            }
            ApplyMask(modules, isFunction, mask);
        }

        ApplyMask(modules, isFunction, bestMask);
        DrawFormatBits(modules, bestMask);
        return modules;
    }

    public static byte[] EncodeToPng(string text, int pixelsPerModule = 8, int quietZoneModules = 4)
    {
        var matrix = EncodeMatrix(text);
        return RenderMatrixToPng(matrix, pixelsPerModule, quietZoneModules);
    }

    public static byte[] RenderMatrixToPng(bool[,] matrix, int pixelsPerModule = 8, int quietZoneModules = 4)
    {
        var n = matrix.GetLength(0);
        var scale = Math.Clamp(pixelsPerModule, 1, 32);
        var border = Math.Clamp(quietZoneModules, 1, 12);
        var totalModules = n + border * 2;
        var imgSize = totalModules * scale;

        // 8-bit grayscale PNG: 1 filter byte + imgSize pixel bytes per row
        var rawStride = 1 + imgSize;
        var raw = new byte[rawStride * imgSize];
        Array.Fill(raw, (byte)0xFF);

        for (var y = 0; y < imgSize; y++)
        {
            var rowOffset = y * rawStride;
            raw[rowOffset] = 0; // Filter type 0 (None)
            var my = y / scale - border;
            if (my < 0 || my >= n)
                continue;

            for (var mx = 0; mx < n; mx++)
            {
                if (!matrix[my, mx])
                    continue;
                var startX = (mx + border) * scale;
                for (var dx = 0; dx < scale; dx++)
                    raw[rowOffset + 1 + startX + dx] = 0x00;
            }
        }

        byte[] compressed;
        using (var ms = new MemoryStream())
        {
            using (var zlib = new ZLibStream(ms, CompressionLevel.Optimal, leaveOpen: true))
            {
                zlib.Write(raw, 0, raw.Length);
            }
            compressed = ms.ToArray();
        }

        using var png = new MemoryStream();
        // PNG Signature
        png.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);

        // IHDR (width, height, bitDepth=8, colorType=0 Grayscale, compression=0, filter=0, interlace=0)
        Span<byte> ihdr = stackalloc byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr[0..4], imgSize);
        BinaryPrimitives.WriteInt32BigEndian(ihdr[4..8], imgSize);
        ihdr[8] = 8;
        ihdr[9] = 0;
        ihdr[10] = 0;
        ihdr[11] = 0;
        ihdr[12] = 0;
        WriteChunk(png, "IHDR"u8, ihdr);
        WriteChunk(png, "IDAT"u8, compressed);
        WriteChunk(png, "IEND"u8, []);
        return png.ToArray();
    }

    private static VersionSpec SelectVersion(int byteCount)
    {
        foreach (var spec in Specs)
        {
            var maxBytes = (spec.TotalDataCodewords * 8 - 4 - spec.CharCountBits) / 8;
            if (byteCount <= maxBytes)
                return spec;
        }

        throw new ArgumentException($"QR payload too long ({byteCount} bytes, max supported is 213 bytes).", nameof(byteCount));
    }

    private static byte[] BuildDataCodewords(byte[] payload, VersionSpec spec)
    {
        var bits = new List<bool>(spec.TotalDataCodewords * 8);

        void AppendBits(int value, int bitCount)
        {
            for (var i = bitCount - 1; i >= 0; i--)
                bits.Add(((value >> i) & 1) != 0);
        }

        // Mode indicator: Byte = 0100
        AppendBits(0b0100, 4);
        AppendBits(payload.Length, spec.CharCountBits);
        foreach (var b in payload)
            AppendBits(b, 8);

        var capacityBits = spec.TotalDataCodewords * 8;
        var terminator = Math.Min(4, capacityBits - bits.Count);
        AppendBits(0, terminator);

        while (bits.Count % 8 != 0)
            bits.Add(false);

        var padBytes = (capacityBits - bits.Count) / 8;
        for (var i = 0; i < padBytes; i++)
            AppendBits((i & 1) == 0 ? 0xEC : 0x11, 8);

        var codewords = new byte[spec.TotalDataCodewords];
        for (var i = 0; i < codewords.Length; i++)
        {
            byte val = 0;
            for (var b = 0; b < 8; b++)
            {
                if (bits[i * 8 + b])
                    val |= (byte)(1 << (7 - b));
            }
            codewords[i] = val;
        }

        return codewords;
    }

    private static byte[] BuildInterleavedCodewords(byte[] dataCodewords, VersionSpec spec)
    {
        var rsDivisor = ComputeReedSolomonDivisor(spec.EcPerBlock);
        var dataBlocks = new List<byte[]>();
        var ecBlocks = new List<byte[]>();

        var offset = 0;
        for (var i = 0; i < spec.Group1Blocks; i++)
        {
            var block = dataCodewords[offset..(offset + spec.Group1Data)];
            offset += spec.Group1Data;
            dataBlocks.Add(block);
            ecBlocks.Add(ComputeReedSolomonRemainder(block, rsDivisor));
        }

        for (var i = 0; i < spec.Group2Blocks; i++)
        {
            var block = dataCodewords[offset..(offset + spec.Group2Data)];
            offset += spec.Group2Data;
            dataBlocks.Add(block);
            ecBlocks.Add(ComputeReedSolomonRemainder(block, rsDivisor));
        }

        var maxDataLen = Math.Max(spec.Group1Data, spec.Group2Data);
        var result = new List<byte>(dataCodewords.Length + (spec.Group1Blocks + spec.Group2Blocks) * spec.EcPerBlock);

        for (var i = 0; i < maxDataLen; i++)
        {
            foreach (var block in dataBlocks)
            {
                if (i < block.Length)
                    result.Add(block[i]);
            }
        }

        for (var i = 0; i < spec.EcPerBlock; i++)
        {
            foreach (var ec in ecBlocks)
                result.Add(ec[i]);
        }

        return [.. result];
    }

    private static byte[] ComputeReedSolomonDivisor(int degree)
    {
        var result = new byte[degree];
        result[degree - 1] = 1;
        byte root = 1;
        for (var i = 0; i < degree; i++)
        {
            for (var j = 0; j < degree; j++)
            {
                result[j] = GfMultiply(result[j], root);
                if (j + 1 < degree)
                    result[j] ^= result[j + 1];
            }
            root = GfMultiply(root, 0x02);
        }
        return result;
    }

    private static byte[] ComputeReedSolomonRemainder(byte[] data, byte[] divisor)
    {
        var rem = new byte[divisor.Length];
        foreach (var b in data)
        {
            var factor = (byte)(b ^ rem[0]);
            Array.Copy(rem, 1, rem, 0, rem.Length - 1);
            rem[^1] = 0;
            for (var i = 0; i < divisor.Length; i++)
                rem[i] ^= GfMultiply(divisor[i], factor);
        }
        return rem;
    }

    private static byte GfMultiply(byte x, byte y)
    {
        var z = 0;
        for (var i = 7; i >= 0; i--)
        {
            z = (z << 1) ^ ((z >> 7) * 0x11D);
            z ^= ((y >> i) & 1) * x;
        }
        return (byte)z;
    }

    private static void DrawFunctionPatterns(bool[,] modules, bool[,] isFunction, VersionSpec spec)
    {
        var size = spec.Size;

        void SetFunc(int x, int y, bool dark)
        {
            if (x < 0 || y < 0 || x >= size || y >= size)
                return;
            modules[y, x] = dark;
            isFunction[y, x] = true;
        }

        // Timing patterns
        for (var i = 0; i < size; i++)
        {
            SetFunc(6, i, (i & 1) == 0);
            SetFunc(i, 6, (i & 1) == 0);
        }

        // Finder patterns + separators
        void DrawFinder(int cx, int cy)
        {
            for (var dy = -4; dy <= 4; dy++)
            {
                for (var dx = -4; dx <= 4; dx++)
                {
                    var dist = Math.Max(Math.Abs(dx), Math.Abs(dy));
                    var dark = dist != 2 && dist != 4;
                    SetFunc(cx + dx, cy + dy, dark);
                }
            }
        }

        DrawFinder(3, 3);
        DrawFinder(size - 4, 3);
        DrawFinder(3, size - 4);

        // Alignment patterns
        var coords = spec.AlignCoords;
        for (var i = 0; i < coords.Length; i++)
        {
            for (var j = 0; j < coords.Length; j++)
            {
                if ((i == 0 && j == 0)
                    || (i == 0 && j == coords.Length - 1)
                    || (i == coords.Length - 1 && j == 0))
                {
                    continue;
                }

                var cx = coords[i];
                var cy = coords[j];
                for (var dy = -2; dy <= 2; dy++)
                {
                    for (var dx = -2; dx <= 2; dx++)
                    {
                        var dist = Math.Max(Math.Abs(dx), Math.Abs(dy));
                        SetFunc(cx + dx, cy + dy, dist != 1);
                    }
                }
            }
        }

        // Reserve format info areas (will be overwritten after mask selection)
        for (var i = 0; i <= 5; i++) SetFunc(8, i, false);
        SetFunc(8, 7, false);
        SetFunc(8, 8, false);
        SetFunc(7, 8, false);
        for (var i = 9; i < 15; i++) SetFunc(14 - i, 8, false);
        for (var i = 0; i < 8; i++) SetFunc(size - 1 - i, 8, false);
        for (var i = 8; i < 15; i++) SetFunc(8, size - 15 + i, false);
        // Dark module
        SetFunc(8, size - 8, true);

        // Version info for version >= 7
        if (spec.Version >= 7)
        {
            var rem = spec.Version;
            for (var i = 0; i < 12; i++)
                rem = (rem << 1) ^ ((rem >> 11) * 0x1F25);
            var versionBits = (spec.Version << 12) | rem;
            for (var i = 0; i < 18; i++)
            {
                var dark = ((versionBits >> i) & 1) != 0;
                var a = size - 11 + (i % 3);
                var b = i / 3;
                SetFunc(a, b, dark);
                SetFunc(b, a, dark);
            }
        }
    }

    private static void DrawCodewords(bool[,] modules, bool[,] isFunction, byte[] codewords)
    {
        var size = modules.GetLength(0);
        var bitIndex = 0;
        var totalBits = codewords.Length * 8;

        for (var right = size - 1; right >= 1; right -= 2)
        {
            if (right == 6)
                right = 5;

            for (var vert = 0; vert < size; vert++)
            {
                for (var j = 0; j < 2; j++)
                {
                    var x = right - j;
                    var upward = ((right + 1) & 2) == 0;
                    var y = upward ? size - 1 - vert : vert;
                    if (isFunction[y, x])
                        continue;

                    var dark = false;
                    if (bitIndex < totalBits)
                    {
                        dark = ((codewords[bitIndex >> 3] >> (7 - (bitIndex & 7))) & 1) != 0;
                        bitIndex++;
                    }
                    modules[y, x] = dark;
                }
            }
        }
    }

    private static void ApplyMask(bool[,] modules, bool[,] isFunction, int mask)
    {
        var size = modules.GetLength(0);
        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < size; x++)
            {
                if (isFunction[y, x])
                    continue;

                var invert = mask switch
                {
                    0 => ((x + y) & 1) == 0,
                    1 => (y & 1) == 0,
                    2 => x % 3 == 0,
                    3 => (x + y) % 3 == 0,
                    4 => ((x / 3 + y / 2) & 1) == 0,
                    5 => (x * y) % 2 + (x * y) % 3 == 0,
                    6 => (((x * y) % 2 + (x * y) % 3) & 1) == 0,
                    7 => (((x + y) % 2 + (x * y) % 3) & 1) == 0,
                    _ => false
                };

                if (invert)
                    modules[y, x] = !modules[y, x];
            }
        }
    }

    private static void DrawFormatBits(bool[,] modules, int mask)
    {
        var size = modules.GetLength(0);
        // ECC Level M format bits = 0b00
        var data = (0 << 3) | mask;
        var rem = data;
        for (var i = 0; i < 10; i++)
            rem = (rem << 1) ^ ((rem >> 9) * 0x537);
        var bits = ((data << 10) | rem) ^ 0x5412;

        for (var i = 0; i <= 5; i++) modules[i, 8] = ((bits >> i) & 1) != 0;
        modules[7, 8] = ((bits >> 6) & 1) != 0;
        modules[8, 8] = ((bits >> 7) & 1) != 0;
        modules[8, 7] = ((bits >> 8) & 1) != 0;
        for (var i = 9; i < 15; i++) modules[8, 14 - i] = ((bits >> i) & 1) != 0;

        for (var i = 0; i < 8; i++) modules[8, size - 1 - i] = ((bits >> i) & 1) != 0;
        for (var i = 8; i < 15; i++) modules[size - 15 + i, 8] = ((bits >> i) & 1) != 0;
        modules[size - 8, 8] = true;
    }

    private static int ComputePenalty(bool[,] modules)
    {
        var size = modules.GetLength(0);
        var penalty = 0;

        // N1: adjacent same-color runs >= 5
        for (var y = 0; y < size; y++)
        {
            var runColor = modules[y, 0];
            var runLen = 1;
            for (var x = 1; x < size; x++)
            {
                if (modules[y, x] == runColor)
                {
                    runLen++;
                }
                else
                {
                    if (runLen >= 5) penalty += 3 + (runLen - 5);
                    runColor = modules[y, x];
                    runLen = 1;
                }
            }
            if (runLen >= 5) penalty += 3 + (runLen - 5);
        }

        for (var x = 0; x < size; x++)
        {
            var runColor = modules[0, x];
            var runLen = 1;
            for (var y = 1; y < size; y++)
            {
                if (modules[y, x] == runColor)
                {
                    runLen++;
                }
                else
                {
                    if (runLen >= 5) penalty += 3 + (runLen - 5);
                    runColor = modules[y, x];
                    runLen = 1;
                }
            }
            if (runLen >= 5) penalty += 3 + (runLen - 5);
        }

        // N2: 2x2 same-color blocks
        for (var y = 0; y < size - 1; y++)
        {
            for (var x = 0; x < size - 1; x++)
            {
                var c = modules[y, x];
                if (c == modules[y, x + 1] && c == modules[y + 1, x] && c == modules[y + 1, x + 1])
                    penalty += 3;
            }
        }

        // N3: finder-like 1:1:3:1:1 patterns
        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x <= size - 11; x++)
            {
                if (MatchesFinderLikeRow(modules, x, y))
                    penalty += 40;
            }
        }
        for (var x = 0; x < size; x++)
        {
            for (var y = 0; y <= size - 11; y++)
            {
                if (MatchesFinderLikeCol(modules, x, y))
                    penalty += 40;
            }
        }

        // N4: dark ratio balance
        var darkCount = 0;
        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < size; x++)
            {
                if (modules[y, x]) darkCount++;
            }
        }
        var total = size * size;
        var k = Math.Abs(darkCount * 20 - total * 10) / total;
        penalty += k * 10;

        return penalty;
    }

    private static bool MatchesFinderLikeRow(bool[,] m, int x, int y)
    {
        // 10111010000 or 00001011101
        return (m[y, x] && !m[y, x + 1] && m[y, x + 2] && m[y, x + 3] && m[y, x + 4] && !m[y, x + 5] && m[y, x + 6]
                && !m[y, x + 7] && !m[y, x + 8] && !m[y, x + 9] && !m[y, x + 10])
               || (!m[y, x] && !m[y, x + 1] && !m[y, x + 2] && !m[y, x + 3]
                   && m[y, x + 4] && !m[y, x + 5] && m[y, x + 6] && m[y, x + 7] && m[y, x + 8] && !m[y, x + 9] && m[y, x + 10]);
    }

    private static bool MatchesFinderLikeCol(bool[,] m, int x, int y)
    {
        return (m[y, x] && !m[y + 1, x] && m[y + 2, x] && m[y + 3, x] && m[y + 4, x] && !m[y + 5, x] && m[y + 6, x]
                && !m[y + 7, x] && !m[y + 8, x] && !m[y + 9, x] && !m[y + 10, x])
               || (!m[y, x] && !m[y + 1, x] && !m[y + 2, x] && !m[y + 3, x]
                   && m[y + 4, x] && !m[y + 5, x] && m[y + 6, x] && m[y + 7, x] && m[y + 8, x] && !m[y + 9, x] && m[y + 10, x]);
    }

    private static void WriteChunk(Stream output, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        Span<byte> lenBytes = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(lenBytes, data.Length);
        output.Write(lenBytes);
        output.Write(type);
        if (!data.IsEmpty)
            output.Write(data);

        var crc = ComputeCrc32(type, data);
        Span<byte> crcBytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crcBytes, crc);
        output.Write(crcBytes);
    }

    private static readonly uint[] CrcTable = BuildCrcTable();

    private static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            var c = n;
            for (var k = 0; k < 8; k++)
                c = (c & 1) != 0 ? 0xEDB88320U ^ (c >> 1) : c >> 1;
            table[n] = c;
        }
        return table;
    }

    private static uint ComputeCrc32(ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        var crc = 0xFFFFFFFFU;
        foreach (var b in type)
            crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        foreach (var b in data)
            crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return crc ^ 0xFFFFFFFFU;
    }
}
