namespace ChessmasterKoreanPatcher.Formats;

/// <summary>
/// Chessmaster LIVE '0FF512ED' game file (XDK XFile, segmented LZX). Port of tools/cmdec.py
/// (decode) and tools/cmenc.py encode_lzx (encode).
/// Header (big-endian): u32 magic 0x0FF512ED, u32 0x01000000, u32 checksum? (kept from the
/// original, the game does not check it), u32 params w: (w >> 4) &amp; 3 window code (0x8000 &lt;&lt; code),
/// w &amp; 0x00C00000 -> 32-bit size table entries else 20-bit, (w >> 6) &amp; 0xFFFF = N segments.
/// Then the bit-packed table of N uncompressed segment sizes (padded to 32 bits). Segment i is
/// one 0x20000 file block (the first also holds the header); later segments start on a 0x20000
/// boundary. A segment starting with u16 0 is stored, otherwise 0x8000-byte LZX frames (BE u16
/// compressed size, or 0xFF + BE u16 frame size + BE u16 compressed size). Each segment is an
/// independent LZX stream.
/// </summary>
internal static class CmFile
{
    private const uint Magic = 0x0FF512ED;
    private const int Block = 0x20000;
    private const int Frame = 0x8000;
    private const int MaxSegment = 31 * Frame; // fits the 20-bit size table
    private const uint ParamLow = 0x22;        // window code 2 (128 KB) + low bits of every original

    public static bool IsCmFile(byte[] d) => d.Length >= 16 && ReadU32(d, 0) == Magic;

    private static uint ReadU32(byte[] d, int o) =>
        (uint)(d[o] << 24 | d[o + 1] << 16 | d[o + 2] << 8 | d[o + 3]);

    private static int ReadU16(byte[] d, int o) => d[o] << 8 | d[o + 1];

    public static byte[] Decode(byte[] d)
    {
        if (!IsCmFile(d))
        {
            throw new InvalidDataException("게임 데이터 형식(0FF512ED)이 아닙니다.");
        }

        var w = ReadU32(d, 0x0C);
        var window = 0x8000 << (int)((w >> 4) & 3);
        var width = (w & 0x00C00000) != 0 ? 32 : 20;
        var n = (int)((w >> 6) & 0xFFFF);
        var words = (width * n + 31) >> 5;
        var dataOffset = 0x10 + words * 4;
        if (n == 0)
        {
            var raw = new byte[d.Length - dataOffset];
            Buffer.BlockCopy(d, dataOffset, raw, 0, raw.Length);
            return raw;
        }

        var sizes = new long[n];
        for (var i = 0; i < n; i++)
        {
            long value = 0;
            var bit = i * width;
            for (var k = 0; k < width; k++, bit++)
            {
                value = (value << 1) | (uint)((d[0x10 + (bit >> 3)] >> (7 - (bit & 7))) & 1);
            }

            sizes[i] = value;
        }

        var output = new MemoryStream();
        var p = dataOffset;
        for (var i = 0; i < n; i++)
        {
            var segment = sizes[i];
            if (i != 0)
            {
                p = (p + Block - 1) / Block * Block;
            }

            if (ReadU16(d, p) == 0)
            {
                output.Write(d, p + 2, (int)segment);
                p += 2 + (int)segment;
                continue;
            }

            var decoder = new LzxDecoder(window);
            var left = segment;
            while (left > 0)
            {
                if (p + 2 > d.Length)
                {
                    throw new InvalidDataException("게임 데이터가 잘려 있습니다.");
                }

                int frameSize, compressedSize;
                if (d[p] == 0xFF)
                {
                    frameSize = ReadU16(d, p + 1);
                    compressedSize = ReadU16(d, p + 3);
                    p += 5;
                }
                else
                {
                    frameSize = Frame;
                    compressedSize = ReadU16(d, p);
                    p += 2;
                }

                if (compressedSize == 0)
                {
                    throw new InvalidDataException("게임 데이터의 압축 조각이 비어 있습니다.");
                }

                var take = (int)Math.Min(frameSize, left);
                var frame = decoder.Frame(d, p, compressedSize, take);
                output.Write(frame, 0, frame.Length);
                p += compressedSize;
                left -= take;
            }
        }

        return output.ToArray();
    }

    /// <summary>
    /// LZX segments like the originals: a new LZX stream per segment, 0x8000-byte frames each with
    /// a BE u16 compressed size (the short last frame too: the game hangs on the 0xFF header), each
    /// segment's compressed bytes within one 0x20000 file block. checksum = bytes 8..12 of the
    /// original file.
    /// </summary>
    public static byte[] EncodeLzx(byte[] data, byte[] checksum)
    {
        var frames = (data.Length + Frame - 1) / Frame;
        var reservedWords = (20 * (frames + 1) + 31) >> 5;
        var capacity = Block - (0x10 + reservedWords * 4);
        var segments = new List<(int Size, byte[] Body)>();
        var position = 0;
        while (position < data.Length || segments.Count == 0)
        {
            var start = position;
            var segmentLength = Math.Min(MaxSegment, data.Length - start);
            var segment = new byte[segmentLength];
            Buffer.BlockCopy(data, start, segment, 0, segmentLength);
            var encoder = new LzxEncoder(0x20000);
            var body = new MemoryStream();
            while (position < data.Length && position - start < MaxSegment)
            {
                var end = Math.Min(data.Length, position + Frame);
                var frame = encoder.Frame(segment, segmentLength, position - start, end - start);
                if (body.Length + 2 + frame.Length > capacity)
                {
                    if (position == start)
                    {
                        throw new InvalidDataException("압축 조각이 블록보다 큽니다.");
                    }

                    break;
                }

                body.WriteByte((byte)(frame.Length >> 8));
                body.WriteByte((byte)frame.Length);
                body.Write(frame, 0, frame.Length);
                position = end;
            }

            segments.Add((position - start, body.ToArray()));
            capacity = Block;
        }

        var n = segments.Count;
        if (((20 * n + 31) >> 5) > reservedWords)
        {
            throw new InvalidDataException("크기 표가 넘칩니다.");
        }

        var words = (20 * n + 31) >> 5;
        var table = new byte[words * 4];
        var bit = 0;
        foreach (var (size, _) in segments)
        {
            for (var k = 19; k >= 0; k--, bit++)
            {
                if (((size >> k) & 1) != 0)
                {
                    table[bit >> 3] |= (byte)(0x80 >> (bit & 7));
                }
            }
        }

        var output = new MemoryStream();
        WriteU32(output, Magic);
        WriteU32(output, 0x01000000);
        output.Write(checksum, 0, 4);
        WriteU32(output, ((uint)n << 6) | ParamLow);
        output.Write(table, 0, table.Length);
        for (var i = 0; i < n; i++)
        {
            if (i != 0)
            {
                var pad = (int)((Block - output.Length % Block) % Block);
                output.Write(new byte[pad], 0, pad);
            }

            output.Write(segments[i].Body, 0, segments[i].Body.Length);
        }

        return output.ToArray();
    }

    private static void WriteU32(Stream s, uint v)
    {
        s.WriteByte((byte)(v >> 24));
        s.WriteByte((byte)(v >> 16));
        s.WriteByte((byte)(v >> 8));
        s.WriteByte((byte)v);
    }
}
