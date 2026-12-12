using System;
using System.Collections.Generic;
using System.Text;

namespace Espmon;

/// <summary>
/// A small QR Code encoder (ISO/IEC 18004), enough for the pairing link:
/// byte mode, error correction level M, versions 1 to 10 (up to 213 bytes).
/// No dependencies.
/// </summary>
public static class QrCode
{
    const int MaxVersion = 10;
    // Error correction level M, indexed by version (index 0 unused)
    static readonly int[] EccCodewordsPerBlock = [-1, 10, 16, 26, 18, 24, 16, 18, 22, 22, 26];
    static readonly int[] EccBlockCount = [-1, 1, 1, 1, 2, 2, 4, 4, 4, 5, 5];
    const int FormatEclBits = 0; // M

    /// <summary>
    /// Encodes text as UTF-8. Returns the modules as [row, column], true for dark,
    /// without the quiet zone (leave 4 modules of light around it when drawing).
    /// </summary>
    public static bool[,] Encode(string text) => Encode(text, null);

    /// <summary>For tests: <paramref name="forcedMask"/> skips the mask choice.</summary>
    internal static bool[,] Encode(string text, int? forcedMask)
    {
        var data = Encoding.UTF8.GetBytes(text);
        int version = 1;
        for (; version <= MaxVersion; version++)
        {
            int countBits = version <= 9 ? 8 : 16;
            if (4 + countBits + data.Length * 8 <= DataCodewords(version) * 8) break;
        }
        if (version > MaxVersion) throw new ArgumentException("The text is too long for a QR code here.", nameof(text));

        var codewords = AddEccAndInterleave(EncodeData(data, version), version);
        var qr = new Builder(version);
        qr.DrawFunctionPatterns();
        qr.DrawCodewords(codewords);

        // Pick the mask with the lowest penalty, as the standard asks
        int bestMask = forcedMask ?? 0;
        long bestPenalty = long.MaxValue;
        for (int mask = 0; mask < 8 && forcedMask == null; mask++)
        {
            qr.ApplyMask(mask);
            qr.DrawFormatBits(mask);
            long penalty = qr.Penalty();
            if (penalty < bestPenalty) { bestPenalty = penalty; bestMask = mask; }
            qr.ApplyMask(mask); // XOR again to undo
        }
        qr.ApplyMask(bestMask);
        qr.DrawFormatBits(bestMask);
        return qr.Modules;
    }

    // ---- data -------------------------------------------------------------------

    static int RawDataModules(int version)
    {
        int result = (16 * version + 128) * version + 64;
        if (version >= 2)
        {
            int alignCount = version / 7 + 2;
            result -= (25 * alignCount - 10) * alignCount - 55;
            if (version >= 7) result -= 36;
        }
        return result;
    }

    static int DataCodewords(int version)
        => RawDataModules(version) / 8 - EccCodewordsPerBlock[version] * EccBlockCount[version];

    static byte[] EncodeData(byte[] data, int version)
    {
        var bits = new List<bool>();
        void Append(int value, int count)
        {
            for (int i = count - 1; i >= 0; i--) bits.Add(((value >> i) & 1) != 0);
        }
        Append(0b0100, 4); // byte mode
        Append(data.Length, version <= 9 ? 8 : 16);
        foreach (var b in data) Append(b, 8);

        int capacity = DataCodewords(version) * 8;
        Append(0, Math.Min(4, capacity - bits.Count)); // terminator
        Append(0, (8 - bits.Count % 8) % 8);           // to a byte boundary
        for (int pad = 0xEC; bits.Count < capacity; pad ^= 0xEC ^ 0x11) Append(pad, 8);

        var result = new byte[bits.Count / 8];
        for (int i = 0; i < bits.Count; i++) if (bits[i]) result[i >> 3] |= (byte)(0x80 >> (i & 7));
        return result;
    }

    static byte[] AddEccAndInterleave(byte[] data, int version)
    {
        int blockCount = EccBlockCount[version];
        int eccLength = EccCodewordsPerBlock[version];
        int rawCodewords = RawDataModules(version) / 8;
        int shortBlockCount = blockCount - rawCodewords % blockCount;
        int shortBlockLength = rawCodewords / blockCount;

        var divisor = ReedSolomonDivisor(eccLength);
        var blocks = new List<byte[]>();
        for (int i = 0, k = 0; i < blockCount; i++)
        {
            int dataLength = shortBlockLength - eccLength + (i < shortBlockCount ? 0 : 1);
            var block = new byte[shortBlockLength + 1];
            Array.Copy(data, k, block, 0, dataLength);
            k += dataLength;
            var ecc = ReedSolomonRemainder(data.AsSpan(k - dataLength, dataLength), divisor);
            // Short blocks leave a gap before their ECC so every block lines up
            Array.Copy(ecc, 0, block, shortBlockLength + 1 - eccLength, eccLength);
            blocks.Add(block);
        }

        var result = new byte[rawCodewords];
        int n = 0;
        for (int i = 0; i < shortBlockLength + 1; i++)
        {
            for (int j = 0; j < blocks.Count; j++)
            {
                // Skip the gap in short blocks
                if (i != shortBlockLength - eccLength || j >= shortBlockCount) result[n++] = blocks[j][i];
            }
        }
        return result;
    }

    static byte[] ReedSolomonDivisor(int degree)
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

    static byte[] ReedSolomonRemainder(ReadOnlySpan<byte> data, byte[] divisor)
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

    // Multiplication in GF(2^8) modulo x^8 + x^4 + x^3 + x^2 + 1
    static byte Multiply(int x, int y)
    {
        int z = 0;
        for (int i = 7; i >= 0; i--)
        {
            z = (z << 1) ^ ((z >> 7) * 0x11D);
            z ^= ((y >> i) & 1) * x;
        }
        return (byte)z;
    }

    // ---- matrix -----------------------------------------------------------------

    sealed class Builder
    {
        readonly int _version;
        readonly int _size;
        readonly bool[,] _function;
        public readonly bool[,] Modules;

        public Builder(int version)
        {
            _version = version;
            _size = version * 4 + 17;
            Modules = new bool[_size, _size];
            _function = new bool[_size, _size];
        }

        void Set(int x, int y, bool dark)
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
            for (int i = 0; i < align.Length; i++)
            {
                for (int j = 0; j < align.Length; j++)
                {
                    // Not over the three finders
                    if ((i == 0 && j == 0) || (i == 0 && j == align.Length - 1) || (i == align.Length - 1 && j == 0)) continue;
                    DrawAlignment(align[i], align[j]);
                }
            }

            DrawFormatBits(0); // reserves the area; drawn for real once the mask is chosen
            DrawVersion();
        }

        void DrawFinder(int x, int y)
        {
            for (int dy = -4; dy <= 4; dy++)
            {
                for (int dx = -4; dx <= 4; dx++)
                {
                    int distance = Math.Max(Math.Abs(dx), Math.Abs(dy));
                    int xx = x + dx, yy = y + dy;
                    if (xx >= 0 && xx < _size && yy >= 0 && yy < _size) Set(xx, yy, distance != 2 && distance != 4);
                }
            }
        }

        void DrawAlignment(int x, int y)
        {
            for (int dy = -2; dy <= 2; dy++)
                for (int dx = -2; dx <= 2; dx++)
                    Set(x + dx, y + dy, Math.Max(Math.Abs(dx), Math.Abs(dy)) != 1);
        }

        int[] AlignmentPositions()
        {
            if (_version == 1) return [];
            int count = _version / 7 + 2;
            int step = (_version * 4 + count * 2 + 1) / (count * 2 - 2) * 2;
            var result = new int[count];
            result[0] = 6;
            for (int i = count - 1, pos = _size - 7; i >= 1; i--, pos -= step) result[i] = pos;
            return result;
        }

        public void DrawFormatBits(int mask)
        {
            int data = FormatEclBits << 3 | mask;
            int rem = data;
            for (int i = 0; i < 10; i++) rem = (rem << 1) ^ ((rem >> 9) * 0x537);
            int bits = (data << 10 | rem) ^ 0x5412;
            static bool Bit(int value, int i) => ((value >> i) & 1) != 0;

            for (int i = 0; i <= 5; i++) Set(8, i, Bit(bits, i));
            Set(8, 7, Bit(bits, 6));
            Set(8, 8, Bit(bits, 7));
            Set(7, 8, Bit(bits, 8));
            for (int i = 9; i < 15; i++) Set(14 - i, 8, Bit(bits, i));

            for (int i = 0; i < 8; i++) Set(_size - 1 - i, 8, Bit(bits, i));
            for (int i = 8; i < 15; i++) Set(8, _size - 15 + i, Bit(bits, i));
            Set(8, _size - 8, true); // always dark
        }

        void DrawVersion()
        {
            if (_version < 7) return;
            int rem = _version;
            for (int i = 0; i < 12; i++) rem = (rem << 1) ^ ((rem >> 11) * 0x1F25);
            int bits = _version << 12 | rem;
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
                if (right == 6) right = 5; // skip the vertical timing column
                for (int vert = 0; vert < _size; vert++)
                {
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
        }

        public void ApplyMask(int mask)
        {
            for (int y = 0; y < _size; y++)
            {
                for (int x = 0; x < _size; x++)
                {
                    if (_function[y, x]) continue;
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
                    if (invert) Modules[y, x] = !Modules[y, x];
                }
            }
        }

        /// <summary>The standard's mask penalty: runs, 2x2 blocks, finder look-alikes, dark/light balance.</summary>
        public long Penalty()
        {
            long result = 0;
            // Runs of 5+ in a row or column, and finder-like 1:1:3:1:1 patterns with 4 light on one side
            for (int pass = 0; pass < 2; pass++)
            {
                for (int a = 0; a < _size; a++)
                {
                    int run = 0;
                    bool previous = false;
                    var line = new bool[_size];
                    for (int b = 0; b < _size; b++)
                    {
                        bool dark = pass == 0 ? Modules[a, b] : Modules[b, a];
                        line[b] = dark;
                        if (b > 0 && dark == previous) run++;
                        else
                        {
                            if (run >= 5) result += 3 + (run - 5);
                            run = 1;
                        }
                        previous = dark;
                    }
                    if (run >= 5) result += 3 + (run - 5);
                    result += 40 * FinderLikeCount(line);
                }
            }
            for (int y = 0; y < _size - 1; y++)
            {
                for (int x = 0; x < _size - 1; x++)
                {
                    bool c = Modules[y, x];
                    if (c == Modules[y, x + 1] && c == Modules[y + 1, x] && c == Modules[y + 1, x + 1]) result += 3;
                }
            }
            int darkCount = 0;
            foreach (var m in Modules) if (m) darkCount++;
            int total = _size * _size;
            // Every 5% away from half dark costs 10
            int k = (Math.Abs(darkCount * 20 - total * 10) + total - 1) / total - 1;
            result += Math.Max(0, k) * 10;
            return result;
        }

        static int FinderLikeCount(bool[] line)
        {
            // dark-light-dark dark dark-light-dark, with four light modules (or the edge) before or after
            ReadOnlySpan<bool> pattern = [true, false, true, true, true, false, true];
            int count = 0;
            for (int i = 0; i + pattern.Length <= line.Length; i++)
            {
                bool match = true;
                for (int j = 0; j < pattern.Length && match; j++) match = line[i + j] == pattern[j];
                if (!match) continue;
                if (LightRun(line, i - 4, 4) || LightRun(line, i + pattern.Length, 4)) count++;
            }
            return count;
        }

        static bool LightRun(bool[] line, int start, int length)
        {
            for (int i = start; i < start + length; i++)
            {
                if (i >= 0 && i < line.Length && line[i]) return false; // outside the line counts as light
            }
            return true;
        }
    }
}
