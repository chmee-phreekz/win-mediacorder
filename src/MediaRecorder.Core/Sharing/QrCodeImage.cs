using System.IO.Compression;

namespace MediaRecorder.Core.Sharing;

/// <summary>
/// QR-Code als PNG (schwarz auf weiß mit Ruhezone), damit Smartphones ihn auch vom dunklen Bildschirm lesen.
///
/// Eigener Encoder ohne Fremdpaket: QRCoder zieht unter net*-windows System.Drawing.Common nach, das im
/// framework-abhängigen MSIX-Paket doppelt landet (APPX1101). Umfang: Byte-Modus (UTF-8), Fehlerkorrektur M,
/// Versionen 1–40, Maskenwahl nach Strafpunkten wie in ISO/IEC 18004.
/// </summary>
public static class QrCodeImage
{
    /// <param name="pixelsPerModule">Kantenlänge eines QR-Punkts in Pixeln.</param>
    public static byte[] Png(string text, int pixelsPerModule = 12)
    {
        ArgumentException.ThrowIfNullOrEmpty(text);
        var modules = QrEncoder.Encode(System.Text.Encoding.UTF8.GetBytes(text));
        return PngWriter.Write(modules, pixelsPerModule, quietZone: 4);
    }
}

/// <summary>QR-Encoder (Byte-Modus, Fehlerkorrektur M). Ergebnis: true = dunkles Modul, [Zeile, Spalte], ohne Ruhezone.</summary>
public static class QrEncoder
{
    // Fehlerkorrektur M, Index = Version.
    private static readonly int[] EccPerBlock =
    {
        -1, 10, 16, 26, 18, 24, 16, 18, 22, 22, 26, 30, 22, 22, 24, 24, 28, 28, 26, 26, 26,
        26, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28,
    };
    private static readonly int[] NumBlocks =
    {
        -1, 1, 1, 1, 2, 2, 4, 4, 4, 5, 5, 5, 8, 9, 9, 10, 10, 11, 13, 14, 16,
        17, 17, 18, 20, 21, 23, 25, 26, 28, 29, 31, 33, 35, 37, 38, 40, 43, 45, 47, 49,
    };
    private const int FormatBitsM = 0;

    public static bool[,] Encode(byte[] data, int forcedMask = -1)
    {
        int version = 1;
        for (; version <= 40; version++)
        {
            int capacityBits = DataCodewords(version) * 8;
            if (4 + CountBits(version) + data.Length * 8 <= capacityBits) break;
        }
        if (version > 40) throw new ArgumentException("Text zu lang für einen QR-Code.", nameof(data));

        // Bitstrom: Modus 0100 (Byte), Länge, Daten, Abschluss, Füllbytes.
        var bits = new List<bool>();
        void Append(int value, int count) { for (int i = count - 1; i >= 0; i--) bits.Add(((value >> i) & 1) != 0); }
        Append(0b0100, 4);
        Append(data.Length, CountBits(version));
        foreach (var b in data) Append(b, 8);
        int capacity = DataCodewords(version) * 8;
        Append(0, Math.Min(4, capacity - bits.Count));
        Append(0, (8 - bits.Count % 8) % 8);
        for (int pad = 0xEC; bits.Count < capacity; pad ^= 0xEC ^ 0x11) Append(pad, 8);

        var codewords = new byte[bits.Count / 8];
        for (int i = 0; i < bits.Count; i++)
            if (bits[i]) codewords[i >> 3] |= (byte)(0x80 >> (i & 7));

        var all = AddEccAndInterleave(codewords, version);
        var qr = new Matrix(version);
        qr.DrawFunctionPatterns();
        qr.DrawCodewords(all);

        int mask = forcedMask;
        if (mask < 0)
        {
            int best = int.MaxValue;
            for (int m = 0; m < 8; m++)
            {
                qr.ApplyMask(m);
                qr.DrawFormatBits(m);
                int penalty = qr.Penalty();
                if (penalty < best) { best = penalty; mask = m; }
                qr.ApplyMask(m); // XOR: wieder entfernen
            }
        }
        qr.ApplyMask(mask);
        qr.DrawFormatBits(mask);
        return qr.Modules;
    }

    private static int CountBits(int version) => version <= 9 ? 8 : 16;

    private static int RawDataModules(int ver)
    {
        int result = (16 * ver + 128) * ver + 64;
        if (ver >= 2)
        {
            int numAlign = ver / 7 + 2;
            result -= (25 * numAlign - 10) * numAlign - 55;
            if (ver >= 7) result -= 36;
        }
        return result;
    }

    private static int DataCodewords(int ver) => RawDataModules(ver) / 8 - EccPerBlock[ver] * NumBlocks[ver];

    private static byte[] AddEccAndInterleave(byte[] data, int ver)
    {
        int numBlocks = NumBlocks[ver];
        int eccLen = EccPerBlock[ver];
        int rawCodewords = RawDataModules(ver) / 8;
        int numShort = numBlocks - rawCodewords % numBlocks;
        int shortDataLen = rawCodewords / numBlocks - eccLen;

        var divisor = ReedSolomonDivisor(eccLen);
        var dataBlocks = new List<byte[]>();
        var eccBlocks = new List<byte[]>();
        for (int i = 0, k = 0; i < numBlocks; i++)
        {
            int len = shortDataLen + (i < numShort ? 0 : 1);
            var block = data.AsSpan(k, len).ToArray();
            k += len;
            dataBlocks.Add(block);
            eccBlocks.Add(ReedSolomonRemainder(block, divisor));
        }

        var result = new List<byte>(rawCodewords);
        for (int i = 0; i <= shortDataLen; i++)
            foreach (var b in dataBlocks)
                if (i < b.Length) result.Add(b[i]);
        for (int i = 0; i < eccLen; i++)
            foreach (var e in eccBlocks) result.Add(e[i]);
        return result.ToArray();
    }

    private static byte[] ReedSolomonDivisor(int degree)
    {
        var result = new byte[degree];
        result[degree - 1] = 1;
        int root = 1;
        for (int i = 0; i < degree; i++)
        {
            for (int j = 0; j < degree; j++)
            {
                result[j] = Multiply(result[j], root);
                if (j + 1 < degree) result[j] ^= result[j + 1];
            }
            root = Multiply(root, 0x02);
        }
        return result;
    }

    private static byte[] ReedSolomonRemainder(byte[] data, byte[] divisor)
    {
        var result = new byte[divisor.Length];
        foreach (var b in data)
        {
            int factor = b ^ result[0];
            Array.Copy(result, 1, result, 0, result.Length - 1);
            result[^1] = 0;
            for (int i = 0; i < result.Length; i++) result[i] ^= Multiply(divisor[i], factor);
        }
        return result;
    }

    private static byte Multiply(int x, int y)
    {
        int z = 0;
        for (int i = 7; i >= 0; i--)
        {
            z = (z << 1) ^ ((z >> 7) * 0x11D);
            z ^= ((y >> i) & 1) * x;
        }
        return (byte)z;
    }

    private sealed class Matrix
    {
        private readonly int _version;
        private readonly int _size;
        private readonly bool[,] _function;
        public bool[,] Modules { get; }

        public Matrix(int version)
        {
            _version = version;
            _size = version * 4 + 17;
            Modules = new bool[_size, _size];
            _function = new bool[_size, _size];
        }

        // x = Spalte, y = Zeile
        private void Set(int x, int y, bool dark)
        {
            Modules[y, x] = dark;
            _function[y, x] = true;
        }

        public void DrawFunctionPatterns()
        {
            for (int i = 0; i < _size; i++)
            {
                Set(6, i, i % 2 == 0);
                Set(i, 6, i % 2 == 0);
            }
            DrawFinder(3, 3);
            DrawFinder(_size - 4, 3);
            DrawFinder(3, _size - 4);

            var align = AlignmentPositions();
            int n = align.Length;
            for (int i = 0; i < n; i++)
                for (int j = 0; j < n; j++)
                    if (!((i == 0 && j == 0) || (i == 0 && j == n - 1) || (i == n - 1 && j == 0)))
                        DrawAlignment(align[i], align[j]);

            DrawFormatBits(0); // reserviert die Flächen, echte Werte kommen nach der Maskenwahl
            DrawVersion();
        }

        private int[] AlignmentPositions()
        {
            if (_version == 1) return Array.Empty<int>();
            int numAlign = _version / 7 + 2;
            int step = _version == 32 ? 26 : (_version * 4 + numAlign * 2 + 1) / (numAlign * 2 - 2) * 2;
            var result = new int[numAlign];
            result[0] = 6;
            for (int i = numAlign - 1, pos = _size - 7; i >= 1; i--, pos -= step) result[i] = pos;
            return result;
        }

        private void DrawFinder(int x, int y)
        {
            for (int dy = -4; dy <= 4; dy++)
                for (int dx = -4; dx <= 4; dx++)
                {
                    int dist = Math.Max(Math.Abs(dx), Math.Abs(dy));
                    int xx = x + dx, yy = y + dy;
                    if (xx >= 0 && xx < _size && yy >= 0 && yy < _size) Set(xx, yy, dist != 2 && dist != 4);
                }
        }

        private void DrawAlignment(int x, int y)
        {
            for (int dy = -2; dy <= 2; dy++)
                for (int dx = -2; dx <= 2; dx++)
                    Set(x + dx, y + dy, Math.Max(Math.Abs(dx), Math.Abs(dy)) != 1);
        }

        public void DrawFormatBits(int mask)
        {
            int data = FormatBitsM << 3 | mask;
            int rem = data;
            for (int i = 0; i < 10; i++) rem = (rem << 1) ^ ((rem >> 9) * 0x537);
            int bits = (data << 10 | rem) ^ 0x5412;

            for (int i = 0; i <= 5; i++) Set(8, i, Bit(bits, i));
            Set(8, 7, Bit(bits, 6));
            Set(8, 8, Bit(bits, 7));
            Set(7, 8, Bit(bits, 8));
            for (int i = 9; i < 15; i++) Set(14 - i, 8, Bit(bits, i));
            for (int i = 0; i < 8; i++) Set(_size - 1 - i, 8, Bit(bits, i));
            for (int i = 8; i < 15; i++) Set(8, _size - 15 + i, Bit(bits, i));
            Set(8, _size - 8, true); // dunkles Modul
        }

        private void DrawVersion()
        {
            if (_version < 7) return;
            int rem = _version;
            for (int i = 0; i < 12; i++) rem = (rem << 1) ^ ((rem >> 11) * 0x1F25);
            long bits = (long)_version << 12 | (uint)rem;
            for (int i = 0; i < 18; i++)
            {
                bool bit = ((bits >> i) & 1) != 0;
                int a = _size - 11 + i % 3, b = i / 3;
                Set(a, b, bit);
                Set(b, a, bit);
            }
        }

        public void DrawCodewords(byte[] data)
        {
            int i = 0;
            for (int right = _size - 1; right >= 1; right -= 2)
            {
                if (right == 6) right = 5;
                for (int vert = 0; vert < _size; vert++)
                    for (int j = 0; j < 2; j++)
                    {
                        int x = right - j;
                        bool upward = ((right + 1) & 2) == 0;
                        int y = upward ? _size - 1 - vert : vert;
                        if (!_function[y, x] && i < data.Length * 8)
                        {
                            Modules[y, x] = ((data[i >> 3] >> (7 - (i & 7))) & 1) != 0;
                            i++;
                        }
                    }
            }
        }

        public void ApplyMask(int mask)
        {
            for (int y = 0; y < _size; y++)
                for (int x = 0; x < _size; x++)
                {
                    bool invert = mask switch
                    {
                        0 => (x + y) % 2 == 0,
                        1 => y % 2 == 0,
                        2 => x % 3 == 0,
                        3 => (x + y) % 3 == 0,
                        4 => (x / 3 + y / 2) % 2 == 0,
                        5 => x * y % 2 + x * y % 3 == 0,
                        6 => (x * y % 2 + x * y % 3) % 2 == 0,
                        _ => ((x + y) % 2 + x * y % 3) % 2 == 0,
                    };
                    if (invert && !_function[y, x]) Modules[y, x] = !Modules[y, x];
                }
        }

        /// <summary>Strafpunkte N1–N4 (gleichfarbige Läufe, 2×2-Blöcke, Finder-ähnliche Muster, Hell/Dunkel-Verhältnis).</summary>
        public int Penalty()
        {
            int result = 0;
            for (int pass = 0; pass < 2; pass++)
            {
                for (int a = 0; a < _size; a++)
                {
                    bool runColor = false;
                    int run = 0;
                    var history = new int[7];
                    for (int b = 0; b < _size; b++)
                    {
                        bool m = pass == 0 ? Modules[a, b] : Modules[b, a];
                        if (m == runColor)
                        {
                            run++;
                            if (run == 5) result += 3;
                            else if (run > 5) result++;
                        }
                        else
                        {
                            AddHistory(run, history);
                            if (!runColor) result += CountFinderLike(history) * 40;
                            runColor = m;
                            run = 1;
                        }
                    }
                    result += TerminateAndCount(runColor, run, history) * 40;
                }
            }

            for (int y = 0; y < _size - 1; y++)
                for (int x = 0; x < _size - 1; x++)
                {
                    bool c = Modules[y, x];
                    if (c == Modules[y, x + 1] && c == Modules[y + 1, x] && c == Modules[y + 1, x + 1]) result += 3;
                }

            int dark = 0;
            foreach (var m in Modules) if (m) dark++;
            int total = _size * _size;
            int k = (Math.Abs(dark * 20 - total * 10) + total - 1) / total - 1;
            result += k * 10;
            return result;
        }

        private void AddHistory(int run, int[] history)
        {
            if (history[0] == 0) run += _size; // helle Fläche vor dem Rand
            Array.Copy(history, 0, history, 1, history.Length - 1);
            history[0] = run;
        }

        private int CountFinderLike(int[] h)
        {
            int n = h[1];
            bool core = n > 0 && h[2] == n && h[3] == n * 3 && h[4] == n && h[5] == n;
            return (core && h[0] >= n * 4 && h[6] >= n ? 1 : 0) + (core && h[6] >= n * 4 && h[0] >= n ? 1 : 0);
        }

        private int TerminateAndCount(bool runColor, int run, int[] history)
        {
            if (runColor)
            {
                AddHistory(run, history);
                run = 0;
            }
            run += _size;
            AddHistory(run, history);
            return CountFinderLike(history);
        }

        private static bool Bit(int value, int i) => ((value >> i) & 1) != 0;
    }
}

/// <summary>Minimaler PNG-Schreiber (8-Bit-Graustufen) für den QR-Code.</summary>
internal static class PngWriter
{
    private static readonly uint[] CrcTable = BuildCrcTable();

    public static byte[] Write(bool[,] modules, int scale, int quietZone)
    {
        int n = modules.GetLength(0);
        int size = (n + 2 * quietZone) * scale;

        var raw = new byte[size * (size + 1)];
        for (int py = 0; py < size; py++)
        {
            int row = py * (size + 1);
            raw[row] = 0; // Filter: keiner
            int my = py / scale - quietZone;
            for (int px = 0; px < size; px++)
            {
                int mx = px / scale - quietZone;
                bool dark = my >= 0 && my < n && mx >= 0 && mx < n && modules[my, mx];
                raw[row + 1 + px] = dark ? (byte)0 : (byte)255;
            }
        }

        byte[] compressed;
        using (var ms = new MemoryStream())
        {
            using (var z = new ZLibStream(ms, CompressionLevel.Optimal, leaveOpen: true)) z.Write(raw);
            compressed = ms.ToArray();
        }

        using var png = new MemoryStream();
        png.Write(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A });
        var ihdr = new byte[13];
        WriteBigEndian(ihdr, 0, (uint)size);
        WriteBigEndian(ihdr, 4, (uint)size);
        ihdr[8] = 8;  // Bittiefe
        ihdr[9] = 0;  // Graustufen
        WriteChunk(png, "IHDR", ihdr);
        WriteChunk(png, "IDAT", compressed);
        WriteChunk(png, "IEND", Array.Empty<byte>());
        return png.ToArray();
    }

    private static void WriteChunk(Stream s, string type, byte[] data)
    {
        var head = new byte[8];
        WriteBigEndian(head, 0, (uint)data.Length);
        for (int i = 0; i < 4; i++) head[4 + i] = (byte)type[i];
        s.Write(head);
        s.Write(data);
        uint crc = 0xFFFFFFFF;
        for (int i = 4; i < 8; i++) crc = CrcTable[(crc ^ head[i]) & 0xFF] ^ (crc >> 8);
        foreach (var b in data) crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        var tail = new byte[4];
        WriteBigEndian(tail, 0, crc ^ 0xFFFFFFFF);
        s.Write(tail);
    }

    private static void WriteBigEndian(byte[] b, int o, uint v)
    {
        b[o] = (byte)(v >> 24); b[o + 1] = (byte)(v >> 16); b[o + 2] = (byte)(v >> 8); b[o + 3] = (byte)v;
    }

    private static uint[] BuildCrcTable()
    {
        var t = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            uint c = n;
            for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
            t[n] = c;
        }
        return t;
    }
}
