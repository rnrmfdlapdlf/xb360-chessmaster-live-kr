namespace ChessmasterKoreanPatcher.Formats;

/// <summary>
/// LZX (Microsoft, as used by XMemCompress / the game's XFile) decoder and verbatim-block encoder.
/// Ported line by line from the research tools (Ore no Yome tools/lzx.py and lzx_compress.py), so the
/// encoder gives the same bytes as the Python one. Bit stream: 16-bit little-endian words, MSB first;
/// every frame (chunk) is its own bit stream, the decoder state (window, trees, R0..R2) carries on.
/// </summary>
internal static class LzxTables
{
    public const int MinMatch = 2;
    public const int MaxMatch = 257;
    public const int NumChars = 256;
    public const int PretreeNum = 20;
    public const int LengthNum = 249;
    public const int AlignedNum = 8;
    public const int Frame = 0x8000;

    public static readonly int[] ExtraBits = BuildExtraBits();
    public static readonly int[] PositionBase = BuildPositionBase();

    private static int[] BuildExtraBits()
    {
        var list = new List<int>();
        var j = 0;
        for (var i = 0; i < 51; i += 2)
        {
            list.Add(j);
            list.Add(j);
            if (i != 0 && j < 17)
            {
                j++;
            }
        }

        return list.ToArray();
    }

    private static int[] BuildPositionBase()
    {
        var result = new int[51];
        var j = 0;
        for (var i = 0; i < 51; i++)
        {
            result[i] = j;
            j += 1 << ExtraBits[i];
        }

        return result;
    }

    public static int PositionSlots(int windowBits) =>
        windowBits == 20 ? 42 : windowBits == 21 ? 50 : windowBits * 2;

    public static int WindowBits(int window)
    {
        var bits = 0;
        while ((1 << (bits + 1)) <= window)
        {
            bits++;
        }

        return bits;
    }
}

internal sealed class LzxDecoder
{
    private readonly int _windowSize;
    private readonly byte[] _window;
    private readonly int _mainElements;
    private readonly int[] _mainLengths;
    private readonly int[] _lengthLengths = new int[LzxTables.LengthNum];
    private int _windowPosition;
    private int _r0 = 1, _r1 = 1, _r2 = 1;
    private bool _headerRead;
    private int _blockType;
    private int _blockRemaining;
    private int[] _mainTable = Array.Empty<int>();
    private int[] _lengthTable = Array.Empty<int>();
    private int[] _alignedTable = Array.Empty<int>();

    public LzxDecoder(int windowSize)
    {
        _windowSize = windowSize;
        _window = new byte[windowSize];
        _mainElements = LzxTables.NumChars + LzxTables.PositionSlots(LzxTables.WindowBits(windowSize)) * 8;
        _mainLengths = new int[_mainElements];
    }

    private sealed class Bits
    {
        public readonly byte[] Data;
        public readonly int End;
        public int Position;
        public ulong Buffer;
        public int Count;

        public Bits(byte[] data, int offset, int length)
        {
            Data = data;
            Position = offset;
            End = offset + length;
        }

        private void Fill(int need)
        {
            while (Count < need)
            {
                int word = Position + 1 < End ? Data[Position] | (Data[Position + 1] << 8) : 0;
                Position += 2;
                Buffer = ((Buffer << 16) | (uint)word) & 0xFFFFFFFFFFFFUL;
                Count += 16;
            }
        }

        public int Peek(int k)
        {
            Fill(k);
            return (int)((Buffer >> (Count - k)) & ((1UL << k) - 1));
        }

        public void Skip(int k) => Count -= k;

        public int Read(int k)
        {
            if (k == 0)
            {
                return 0;
            }

            var v = Peek(k);
            Count -= k;
            return v;
        }
    }

    private static int[] MakeTable(int[] lengths)
    {
        const int maxLength = 16;
        var table = new int[1 << maxLength];
        var code = 0;
        for (var length = 1; length <= maxLength; length++)
        {
            for (var symbol = 0; symbol < lengths.Length; symbol++)
            {
                if (lengths[symbol] != length)
                {
                    continue;
                }

                var start = code << (maxLength - length);
                var end = (code + 1) << (maxLength - length);
                if (end > table.Length)
                {
                    throw new InvalidDataException("LZX: 잘못된 허프만 표");
                }

                var value = (symbol << 5) | length;
                for (var i = start; i < end; i++)
                {
                    table[i] = value;
                }

                code++;
            }

            code <<= 1;
        }

        return table;
    }

    private static int Decode(Bits bits, int[] table)
    {
        var v = table[bits.Peek(16)];
        bits.Skip(v & 31);
        return v >> 5;
    }

    private static void ReadLengths(Bits bits, int[] lengths, int first, int last)
    {
        var pre = new int[LzxTables.PretreeNum];
        for (var i = 0; i < pre.Length; i++)
        {
            pre[i] = bits.Read(4);
        }

        var pt = MakeTable(pre);
        var x = first;
        while (x < last)
        {
            var z = Decode(bits, pt);
            if (z == 17)
            {
                var run = bits.Read(4) + 4;
                for (var i = 0; i < run; i++)
                {
                    lengths[x++] = 0;
                }
            }
            else if (z == 18)
            {
                var run = bits.Read(5) + 20;
                for (var i = 0; i < run; i++)
                {
                    lengths[x++] = 0;
                }
            }
            else if (z == 19)
            {
                var run = bits.Read(1) + 4;
                z = Decode(bits, pt);
                z = Mod17(lengths[x] - z);
                for (var i = 0; i < run; i++)
                {
                    lengths[x++] = z;
                }
            }
            else
            {
                lengths[x] = Mod17(lengths[x] - z);
                x++;
            }
        }
    }

    private static int Mod17(int v) => ((v % 17) + 17) % 17;

    /// <summary>Decodes one chunk (one frame) and returns outLength bytes.</summary>
    public byte[] Frame(byte[] data, int offset, int length, int outLength)
    {
        var bits = new Bits(data, offset, length);
        var window = _window;
        var mask = _windowSize - 1;
        if (!_headerRead)
        {
            if (bits.Read(1) != 0)
            {
                bits.Read(16);
                bits.Read(16);
            }

            _headerRead = true;
        }

        var togo = outLength;
        var startPosition = _windowPosition;
        while (togo > 0)
        {
            if (_blockRemaining == 0)
            {
                _blockType = bits.Read(3);
                var hi = bits.Read(16);
                var lo = bits.Read(8);
                _blockRemaining = (hi << 8) | lo;
                if (_blockType == 2)
                {
                    var aligned = new int[LzxTables.AlignedNum];
                    for (var i = 0; i < aligned.Length; i++)
                    {
                        aligned[i] = bits.Read(3);
                    }

                    _alignedTable = MakeTable(aligned);
                }

                if (_blockType == 1 || _blockType == 2)
                {
                    ReadLengths(bits, _mainLengths, 0, LzxTables.NumChars);
                    ReadLengths(bits, _mainLengths, LzxTables.NumChars, _mainElements);
                    _mainTable = MakeTable(_mainLengths);
                    ReadLengths(bits, _lengthLengths, 0, LzxTables.LengthNum);
                    _lengthTable = MakeTable(_lengthLengths);
                }
                else if (_blockType == 3)
                {
                    bits.Count -= bits.Count % 16;
                    bits.Count = 0;
                    var p = bits.Position;
                    _r0 = (int)BitConverter.ToUInt32(data, p);
                    _r1 = (int)BitConverter.ToUInt32(data, p + 4);
                    _r2 = (int)BitConverter.ToUInt32(data, p + 8);
                    bits.Position = p + 12;
                }
                else
                {
                    throw new InvalidDataException($"LZX: 잘못된 블록 종류 {_blockType}");
                }
            }

            var thisRun = Math.Min(_blockRemaining, togo);
            togo -= thisRun;
            _blockRemaining -= thisRun;
            if (_blockType == 3)
            {
                var p = bits.Position;
                for (var i = 0; i < thisRun; i++)
                {
                    window[_windowPosition] = data[p + i];
                    _windowPosition = (_windowPosition + 1) & mask;
                }

                bits.Position = p + thisRun;
                if (_blockRemaining == 0 && ((bits.Position - offset) & 1) != 0)
                {
                    bits.Position++;
                }

                continue;
            }

            var mainTable = _mainTable;
            var lengthTable = _lengthTable;
            var alignedTable = _blockType == 2 ? _alignedTable : null;
            int r0 = _r0, r1 = _r1, r2 = _r2;
            var wpos = _windowPosition;
            while (thisRun > 0)
            {
                var m = Decode(bits, mainTable);
                if (m < LzxTables.NumChars)
                {
                    window[wpos] = (byte)m;
                    wpos = (wpos + 1) & mask;
                    thisRun--;
                    continue;
                }

                m -= LzxTables.NumChars;
                var matchLength = m & 7;
                if (matchLength == 7)
                {
                    matchLength += Decode(bits, lengthTable);
                }

                matchLength += LzxTables.MinMatch;
                var slot = m >> 3;
                int matchOffset;
                if (slot > 2)
                {
                    var extra = LzxTables.ExtraBits[slot];
                    matchOffset = LzxTables.PositionBase[slot] - 2;
                    if (alignedTable != null && extra >= 3)
                    {
                        matchOffset += bits.Read(extra - 3) << 3;
                        matchOffset += Decode(bits, alignedTable);
                    }
                    else
                    {
                        matchOffset += bits.Read(extra);
                    }

                    r2 = r1;
                    r1 = r0;
                    r0 = matchOffset;
                }
                else if (slot == 0)
                {
                    matchOffset = r0;
                }
                else if (slot == 1)
                {
                    matchOffset = r1;
                    r1 = r0;
                    r0 = matchOffset;
                }
                else
                {
                    matchOffset = r2;
                    r2 = r0;
                    r0 = matchOffset;
                }

                var source = (wpos - matchOffset) & mask;
                for (var i = 0; i < matchLength; i++)
                {
                    window[wpos] = window[source];
                    wpos = (wpos + 1) & mask;
                    source = (source + 1) & mask;
                }

                thisRun -= matchLength;
            }

            if (thisRun < 0)
            {
                _blockRemaining -= -thisRun;
            }

            _windowPosition = wpos;
            _r0 = r0;
            _r1 = r1;
            _r2 = r2;
        }

        var output = new byte[outLength];
        if (startPosition + outLength <= _windowSize)
        {
            Buffer.BlockCopy(window, startPosition, output, 0, outLength);
        }
        else
        {
            var k = _windowSize - startPosition;
            Buffer.BlockCopy(window, startPosition, output, 0, k);
            Buffer.BlockCopy(window, 0, output, k, outLength - k);
        }

        return output;
    }
}

internal sealed class LzxEncoder
{
    private const int Chain = 24;
    private readonly int _window;
    private readonly int _mainElements;
    private int[] _previousMain;
    private int[] _previousLength = new int[LzxTables.LengthNum];
    private bool _first = true;
    private readonly int[] _r = { 1, 1, 1 };

    // hash chains: 3-byte key -> most recent positions first, at most Chain entries
    private readonly Dictionary<int, int[]> _table = new();
    private readonly Dictionary<int, int> _tableCount = new();

    public LzxEncoder(int window = 0x20000)
    {
        _window = window;
        _mainElements = LzxTables.NumChars + LzxTables.PositionSlots(LzxTables.WindowBits(window)) * 8;
        _previousMain = new int[_mainElements];
    }

    private sealed class BitWriter
    {
        private readonly List<byte> _out = new();
        private ulong _acc;
        private int _n;

        public void Write(int value, int bits)
        {
            if (bits == 0)
            {
                return;
            }

            _acc = (_acc << bits) | ((ulong)value & ((1UL << bits) - 1));
            _n += bits;
            while (_n >= 16)
            {
                _n -= 16;
                var word = (int)((_acc >> _n) & 0xFFFF);
                _out.Add((byte)word);
                _out.Add((byte)(word >> 8));
            }

            _acc &= (1UL << _n) - 1;
        }

        public byte[] Flush16()
        {
            if (_n != 0)
            {
                Write(0, 16 - _n);
            }

            return _out.ToArray();
        }
    }

    private static int Key(byte[] d, int i) => (d[i] << 16) | (d[i + 1] << 8) | d[i + 2];

    private static bool InR(int off, int[] r) => off == r[0] || off == r[1] || off == r[2];

    private (int Length, int Offset) Longest(byte[] data, int i, int end, int[] r)
    {
        var limit = Math.Min(LzxTables.MaxMatch, end - i);
        int bestLength = 0, bestOffset = 0;
        if (limit < 2)
        {
            return (0, 0);
        }

        for (var k = 0; k < 3; k++)
        {
            var off = r[k];
            var p = i - off;
            if (p < 0 || data[p] != data[i] || data[p + 1] != data[i + 1])
            {
                continue;
            }

            var length = 2;
            while (length < limit && data[p + length] == data[i + length])
            {
                length++;
            }

            if (length > bestLength)
            {
                bestLength = length;
                bestOffset = off;
            }
        }

        if (limit >= 3 && _table.TryGetValue(Key(data, i), out var candidates))
        {
            var count = _tableCount[Key(data, i)];
            var maxOffset = _window - 3;
            for (var c = 0; c < count; c++)
            {
                var p = candidates[c];
                var off = i - p;
                if (off > maxOffset)
                {
                    break;
                }

                if (bestLength >= limit || data[p + bestLength] != data[i + bestLength])
                {
                    continue;
                }

                var length = 0;
                while (length < limit && data[p + length] == data[i + length])
                {
                    length++;
                }

                if (length >= 3 && length > bestLength + (InR(bestOffset, r) ? 1 : 0))
                {
                    bestLength = length;
                    bestOffset = off;
                    if (length == limit)
                    {
                        break;
                    }
                }
            }
        }

        if (bestLength == 2 && !InR(bestOffset, r))
        {
            return (0, 0);
        }

        return (bestLength, bestOffset);
    }

    private void Insert(byte[] data, int i, int dataLength)
    {
        if (i + 3 > dataLength)
        {
            return;
        }

        var key = Key(data, i);
        if (!_table.TryGetValue(key, out var list))
        {
            list = new int[Chain];
            _table[key] = list;
            _tableCount[key] = 0;
        }

        var count = _tableCount[key];
        var keep = Math.Min(count, Chain - 1);
        Array.Copy(list, 0, list, 1, keep);
        list[0] = i;
        _tableCount[key] = keep + 1;
    }

    private List<int> Tokens(byte[] data, int dataLength, int start, int end)
    {
        // token: literal = byte value (0..255); match = 0x10000 + index into _matches
        var tokens = new List<int>();
        var r = _r;
        var i = start;
        while (i < end)
        {
            var (length, offset) = Longest(data, i, end, r);
            int stopInsertFrom;
            if (length >= 2 && length < LzxTables.MaxMatch && i + 1 < end)
            {
                Insert(data, i, dataLength);
                var (length2, offset2) = Longest(data, i + 1, end, r);
                if (length2 > length + 1)
                {
                    tokens.Add(data[i]);
                    i++;
                    length = length2;
                    offset = offset2;
                    stopInsertFrom = i;
                }
                else
                {
                    stopInsertFrom = i + 1;
                }
            }
            else
            {
                stopInsertFrom = i;
            }

            int stop;
            if (length >= 2)
            {
                _matches.Add((length, offset));
                tokens.Add(0x10000 + _matches.Count - 1);
                if (offset == r[0])
                {
                }
                else if (offset == r[1])
                {
                    (r[0], r[1]) = (r[1], r[0]);
                }
                else if (offset == r[2])
                {
                    (r[0], r[2]) = (r[2], r[0]);
                }
                else
                {
                    r[2] = r[1];
                    r[1] = r[0];
                    r[0] = offset;
                }

                stop = i + length;
            }
            else
            {
                tokens.Add(data[i]);
                stop = i + 1;
            }

            for (var k = stopInsertFrom; k < stop; k++)
            {
                Insert(data, k, dataLength);
            }

            i = stop;
        }

        return tokens;
    }

    private readonly List<(int Length, int Offset)> _matches = new();

    /// <summary>Code lengths; same tie-breaking as Python heapq on (frequency, id).</summary>
    internal static int[] HuffmanLengths(int[] frequencies, int maxLength)
    {
        var freqs = (int[])frequencies.Clone();
        var used = new List<int>();
        for (var i = 0; i < freqs.Length; i++)
        {
            if (freqs[i] > 0)
            {
                used.Add(i);
            }
        }

        if (used.Count < 2)
        {
            for (var i = 0; i < freqs.Length; i++)
            {
                if (!used.Contains(i))
                {
                    freqs[i] = 1;
                    used.Add(i);
                    if (used.Count >= 2)
                    {
                        break;
                    }
                }
            }
        }

        var scale = 0;
        while (true)
        {
            var heap = new SortedSet<(long Frequency, int Id)>();
            foreach (var i in used)
            {
                heap.Add((Math.Max(1, freqs[i] >> scale), i));
            }

            var parent = new Dictionary<int, int>();
            var uid = freqs.Length;
            while (heap.Count > 1)
            {
                var a = heap.Min;
                heap.Remove(a);
                var b = heap.Min;
                heap.Remove(b);
                parent[a.Id] = uid;
                parent[b.Id] = uid;
                heap.Add((a.Frequency + b.Frequency, uid));
                uid++;
            }

            var lengths = new int[freqs.Length];
            var max = 0;
            foreach (var i in used)
            {
                int depth = 0, n = i;
                while (parent.TryGetValue(n, out var p))
                {
                    n = p;
                    depth++;
                }

                lengths[i] = depth;
                max = Math.Max(max, depth);
            }

            if (max <= maxLength)
            {
                return lengths;
            }

            scale++;
        }
    }

    internal static int[] CanonicalCodes(int[] lengths)
    {
        var codes = new int[lengths.Length];
        var code = 0;
        for (var length = 1; length <= 16; length++)
        {
            for (var symbol = 0; symbol < lengths.Length; symbol++)
            {
                if (lengths[symbol] == length)
                {
                    codes[symbol] = code++;
                }
            }

            code <<= 1;
        }

        return codes;
    }

    private static int OffsetSlot(int formatted)
    {
        int lo = 3, hi = LzxTables.PositionBase.Length - 1;
        while (lo < hi)
        {
            var mid = (lo + hi + 1) / 2;
            if (LzxTables.PositionBase[mid] <= formatted)
            {
                lo = mid;
            }
            else
            {
                hi = mid - 1;
            }
        }

        return lo;
    }

    private static void WriteTree(BitWriter bw, int[] lengths, int[] previous, int first, int last)
    {
        var codes = new int[last - first];
        var freq = new int[LzxTables.PretreeNum];
        for (var x = first; x < last; x++)
        {
            var c = ((previous[x] - lengths[x]) % 17 + 17) % 17;
            codes[x - first] = c;
            freq[c]++;
        }

        var preLengths = HuffmanLengths(freq, 15);
        var preCodes = CanonicalCodes(preLengths);
        foreach (var l in preLengths)
        {
            bw.Write(l, 4);
        }

        foreach (var c in codes)
        {
            bw.Write(preCodes[c], preLengths[c]);
        }
    }

    /// <summary>Encodes data[start..end) as one verbatim block; history is data[0..start).</summary>
    public byte[] Frame(byte[] data, int dataLength, int start, int end)
    {
        var r = (int[])_r.Clone();
        _matches.Clear();
        var tokens = Tokens(data, dataLength, start, end);
        var mainFreq = new int[_mainElements];
        var lengthFreq = new int[LzxTables.LengthNum];
        var encoded = new List<(int Symbol, int LengthSymbol, int Extra, int ExtraBits)>(tokens.Count);
        foreach (var t in tokens)
        {
            if (t < 0x10000)
            {
                mainFreq[t]++;
                encoded.Add((t, -1, 0, 0));
                continue;
            }

            var (length, offset) = _matches[t - 0x10000];
            int slot, extra, extraBits;
            if (offset == r[0])
            {
                slot = 0;
                extra = 0;
                extraBits = 0;
            }
            else if (offset == r[1])
            {
                slot = 1;
                extra = 0;
                extraBits = 0;
                (r[0], r[1]) = (r[1], r[0]);
            }
            else if (offset == r[2])
            {
                slot = 2;
                extra = 0;
                extraBits = 0;
                (r[0], r[2]) = (r[2], r[0]);
            }
            else
            {
                var formatted = offset + 2;
                slot = OffsetSlot(formatted);
                extra = LzxTables.ExtraBits[slot];
                extraBits = formatted - LzxTables.PositionBase[slot];
                r[2] = r[1];
                r[1] = r[0];
                r[0] = offset;
            }

            var m = length - LzxTables.MinMatch;
            var head = Math.Min(m, 7);
            var symbol = LzxTables.NumChars + slot * 8 + head;
            mainFreq[symbol]++;
            var lengthSymbol = m >= 7 ? m - 7 : -1;
            if (lengthSymbol >= 0)
            {
                lengthFreq[lengthSymbol]++;
            }

            encoded.Add((symbol, lengthSymbol, extra, extraBits));
        }

        var mainLengths = HuffmanLengths(mainFreq, 16);
        var lengthLengths = HuffmanLengths(lengthFreq, 16);
        var mainCodes = CanonicalCodes(mainLengths);
        var lengthCodes = CanonicalCodes(lengthLengths);
        var bw = new BitWriter();
        if (_first)
        {
            bw.Write(0, 1);
            _first = false;
        }

        bw.Write(1, 3);
        var size = end - start;
        bw.Write(size >> 8, 16);
        bw.Write(size & 0xFF, 8);
        WriteTree(bw, mainLengths, _previousMain, 0, LzxTables.NumChars);
        WriteTree(bw, mainLengths, _previousMain, LzxTables.NumChars, _mainElements);
        WriteTree(bw, lengthLengths, _previousLength, 0, LzxTables.LengthNum);
        _previousMain = mainLengths;
        _previousLength = lengthLengths;
        foreach (var (symbol, lengthSymbol, extra, extraBits) in encoded)
        {
            bw.Write(mainCodes[symbol], mainLengths[symbol]);
            if (lengthSymbol >= 0)
            {
                bw.Write(lengthCodes[lengthSymbol], lengthLengths[lengthSymbol]);
            }

            if (extra != 0)
            {
                bw.Write(extraBits, extra);
            }
        }

        return bw.Flush16();
    }
}
