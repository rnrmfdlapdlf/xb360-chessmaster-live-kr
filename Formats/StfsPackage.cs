using System.Security.Cryptography;

namespace ChessmasterKoreanPatcher.Formats;

/// <summary>
/// STFS LIVE package (read-only layout: block separation 1, one table per hash level), port of
/// tools/stfs_build.py. Reading follows the file table; writing reuses the original header
/// (0..0xB000: metadata, licences, thumbnails) and file table (names, order, folders, times),
/// lays every file out contiguously in table order after the file table, and recomputes the
/// level-0 / level-1 hash tables (top table ends with the block count at 0xFF0), the volume
/// descriptor (top hash, block counts), the content size (0x34C) and the header hash (0x32C =
/// SHA-1 of 0x344..0xB000 = content ID = file name). Only two hash levels (at most 0x70E4 blocks),
/// like the original: the three-level layout did not run on a console. The RSA signature stays
/// the original one (RGH/JTAG and Xenia do not check it).
/// </summary>
internal sealed class StfsPackage
{
    private const int Base = 0xB000;
    private const int BlockSize = 0x1000;
    private const int PerTable = 0xAA;
    private const int Level1Span = 0x70E4;
    private const int VolumeDescriptor = 0x379;
    private const int Level1Position = PerTable + 1;

    public sealed class Entry
    {
        public int Index;
        public byte[] Raw = Array.Empty<byte>();
        public string Path = string.Empty;
        public bool IsDirectory;
    }

    private readonly byte[] _data;
    private readonly int _fileTableBlocks;

    public List<Entry> Entries { get; } = new();

    public uint TitleId => ReadU32(_data, 0x360);

    public string ContentId => Hex(_data, 0x32C, 20);

    public StfsPackage(byte[] data)
    {
        if (data.Length < Base || data[0] != (byte)'L' || data[1] != (byte)'I' || data[2] != (byte)'V' || data[3] != (byte)'E')
        {
            throw new InvalidDataException("STFS LIVE 패키지가 아닙니다.");
        }

        _data = data;
        if (data[VolumeDescriptor + 2] != 1)
        {
            throw new InvalidDataException("지원하지 않는 STFS 배치입니다.");
        }

        _fileTableBlocks = data[VolumeDescriptor + 3] | data[VolumeDescriptor + 4] << 8;
        var fileTableStart = data[VolumeDescriptor + 5] | data[VolumeDescriptor + 6] << 8 | data[VolumeDescriptor + 7] << 16;
        if (fileTableStart != 0 || ((ReadU32(data, 0x340) + 0xFFF) & 0xF000) != Base)
        {
            throw new InvalidDataException("지원하지 않는 STFS 헤더입니다.");
        }

        for (var i = 0; i < _fileTableBlocks; i++)
        {
            var o = Base + Physical(i) * BlockSize;
            for (var j = 0; j < 64; j++)
            {
                var e = new byte[0x40];
                Buffer.BlockCopy(data, o + j * 0x40, e, 0, 0x40);
                if (e[0] == 0)
                {
                    goto done;
                }

                Entries.Add(new Entry { Index = Entries.Count, Raw = e, IsDirectory = (e[0x28] & 0x80) != 0 });
            }
        }

    done:
        foreach (var e in Entries)
        {
            e.Path = PathOf(e.Index);
        }
    }

    private string PathOf(int i)
    {
        var e = Entries[i].Raw;
        var name = System.Text.Encoding.GetEncoding(28591).GetString(e, 0, e[0x28] & 0x3F);
        var parent = (short)(e[0x32] << 8 | e[0x33]);
        return parent == -1 ? name : PathOf(parent) + "/" + name;
    }

    public static int Physical(int b)
    {
        var a = b / PerTable + 1;
        if (b >= PerTable)
        {
            a += b / Level1Span + 1;
        }

        if (b >= Level1Span)
        {
            a += 1;
        }

        return b + a;
    }

    private static int Level0Position(int i)
    {
        if (i == 0)
        {
            return 0;
        }

        var b = i * PerTable;
        var n = i * (PerTable + 1) + (b / Level1Span + 1);
        return b < Level1Span ? n : n + 1;
    }

    public Entry? Find(string path) =>
        Entries.FirstOrDefault(e => !e.IsDirectory && string.Equals(e.Path, path, StringComparison.OrdinalIgnoreCase));

    public byte[] ReadFile(Entry e)
    {
        var raw = e.Raw;
        var size = (int)ReadU32(raw, 0x34);
        var blocks = raw[0x29] | raw[0x2A] << 8 | raw[0x2B] << 16;
        var block = raw[0x2F] | raw[0x30] << 8 | raw[0x31] << 16;
        var contiguous = (raw[0x28] & 0x40) != 0;
        var result = new byte[size];
        var done = 0;
        for (var k = 0; k < blocks && done < size; k++)
        {
            var take = Math.Min(BlockSize, size - done);
            var o = Base + Physical(block) * BlockSize;
            if (o + take > _data.Length)
            {
                throw new InvalidDataException("패키지가 잘려 있습니다.");
            }

            Buffer.BlockCopy(_data, o, result, done, take);
            done += take;
            if (contiguous)
            {
                block++;
            }
            else
            {
                var t = Base + Level0Position(block / PerTable) * BlockSize + (block % PerTable) * 0x18;
                block = _data[t + 0x15] << 16 | _data[t + 0x16] << 8 | _data[t + 0x17];
            }
        }

        if (done != size)
        {
            throw new InvalidDataException("패키지의 파일 크기가 맞지 않습니다.");
        }

        return result;
    }

    /// <summary>Writes a new package: every file from the original, replaced ones from the map (by path).</summary>
    public byte[] Build(IReadOnlyDictionary<string, byte[]> replacements)
    {
        var map = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in replacements)
        {
            map[pair.Key] = pair.Value;
        }

        var entries = Entries.Select(e => (byte[])e.Raw.Clone()).ToList();
        var contents = new List<byte[]>();
        var chains = new List<(int Start, int Count)> { (0, _fileTableBlocks) };
        var total = _fileTableBlocks;
        for (var i = 0; i < entries.Count; i++)
        {
            var e = entries[i];
            if ((e[0x28] & 0x80) != 0)
            {
                contents.Add(Array.Empty<byte>());
                continue;
            }

            var data = map.TryGetValue(Entries[i].Path, out var replaced) ? replaced : ReadFile(Entries[i]);
            map.Remove(Entries[i].Path);
            var n = (data.Length + BlockSize - 1) / BlockSize;
            var start = n != 0 ? total : 0;
            if (n != 0)
            {
                chains.Add((start, n));
            }

            e[0x28] |= 0x40;
            WriteU24Le(e, 0x29, n);
            WriteU24Le(e, 0x2C, n);
            WriteU24Le(e, 0x2F, start);
            WriteU32(e, 0x34, (uint)data.Length);
            contents.Add(data);
            total += n;
        }

        if (map.Count != 0)
        {
            throw new InvalidDataException("패키지에 없는 파일을 바꾸려 했습니다.");
        }

        if (total > Level1Span)
        {
            throw new InvalidDataException("패키지 블록 수가 너무 많습니다(2단 해시 한계 초과).");
        }

        var physicalCount = Physical(total - 1) + 1;
        var output = new byte[Base + (long)physicalCount * BlockSize];
        Buffer.BlockCopy(_data, 0, output, 0, Base);

        // file table blocks
        var fileTable = new byte[_fileTableBlocks * BlockSize];
        for (var i = 0; i < entries.Count; i++)
        {
            Buffer.BlockCopy(entries[i], 0, fileTable, i * 0x40, 0x40);
        }

        var blockHashes = new byte[total][];
        using var sha1 = SHA1.Create();
        for (var b = 0; b < _fileTableBlocks; b++)
        {
            var o = Base + Physical(b) * BlockSize;
            Buffer.BlockCopy(fileTable, b * BlockSize, output, o, BlockSize);
            blockHashes[b] = sha1.ComputeHash(fileTable, b * BlockSize, BlockSize);
        }

        var next = new int[total];
        foreach (var (start, count) in chains)
        {
            for (var k = 0; k < count; k++)
            {
                next[start + k] = k < count - 1 ? start + k + 1 : 0xFFFFFF;
            }
        }

        var blockBuffer = new byte[BlockSize];
        var current = _fileTableBlocks;
        foreach (var data in contents)
        {
            for (var k = 0; k * BlockSize < data.Length; k++)
            {
                Array.Clear(blockBuffer, 0, BlockSize);
                var take = Math.Min(BlockSize, data.Length - k * BlockSize);
                Buffer.BlockCopy(data, k * BlockSize, blockBuffer, 0, take);
                Buffer.BlockCopy(blockBuffer, 0, output, Base + Physical(current) * BlockSize, BlockSize);
                blockHashes[current] = sha1.ComputeHash(blockBuffer);
                current++;
            }
        }

        var level0Count = (total + PerTable - 1) / PerTable;
        var level0Hashes = new List<byte[]>();
        for (var i = 0; i < level0Count; i++)
        {
            var table = new byte[BlockSize];
            for (var k = 0; k < Math.Min(PerTable, total - i * PerTable); k++)
            {
                var b = i * PerTable + k;
                Buffer.BlockCopy(blockHashes[b], 0, table, k * 0x18, 20);
                table[k * 0x18 + 20] = 0x80;
                table[k * 0x18 + 21] = (byte)(next[b] >> 16);
                table[k * 0x18 + 22] = (byte)(next[b] >> 8);
                table[k * 0x18 + 23] = (byte)next[b];
            }

            Buffer.BlockCopy(table, 0, output, Base + Level0Position(i) * BlockSize, BlockSize);
            level0Hashes.Add(sha1.ComputeHash(table));
        }

        byte[] top;
        if (total > PerTable)
        {
            var table = new byte[BlockSize];
            for (var i = 0; i < level0Hashes.Count; i++)
            {
                Buffer.BlockCopy(level0Hashes[i], 0, table, i * 0x18, 20);
            }

            WriteU32(table, 0xFF0, (uint)total);
            Buffer.BlockCopy(table, 0, output, Base + Level1Position * BlockSize, BlockSize);
            top = sha1.ComputeHash(table);
        }
        else
        {
            top = level0Hashes[0];
        }

        Buffer.BlockCopy(top, 0, output, VolumeDescriptor + 8, 20);
        WriteU32(output, VolumeDescriptor + 28, (uint)total);
        WriteU32(output, VolumeDescriptor + 32, 0);
        var contentSize = (ulong)(output.LongLength - Base);
        for (var k = 0; k < 8; k++)
        {
            output[0x34C + k] = (byte)(contentSize >> (56 - 8 * k));
        }

        var headerHash = sha1.ComputeHash(output, 0x344, Base - 0x344);
        Buffer.BlockCopy(headerHash, 0, output, 0x32C, 20);
        return output;
    }

    /// <summary>Checks header hash, top hash, level-0 tables and every block hash (two-level layout).</summary>
    public static List<string> Verify(byte[] d)
    {
        var errors = new List<string>();
        using var sha1 = SHA1.Create();
        if (!Equal(sha1.ComputeHash(d, 0x344, Base - 0x344), 0, d, 0x32C))
        {
            errors.Add("header hash");
        }

        var total = (int)ReadU32(d, VolumeDescriptor + 28);
        if (total > Level1Span)
        {
            errors.Add("block count");
            return errors;
        }

        var level0Count = (total + PerTable - 1) / PerTable;
        var topPosition = total > PerTable ? Level1Position : 0;
        var topOffset = Base + topPosition * BlockSize;
        if (!Equal(sha1.ComputeHash(d, topOffset, BlockSize), 0, d, VolumeDescriptor + 8))
        {
            errors.Add("top hash");
        }

        for (var i = 0; i < level0Count; i++)
        {
            var t = Base + Level0Position(i) * BlockSize;
            if (total > PerTable && !Equal(sha1.ComputeHash(d, t, BlockSize), 0, d, topOffset + i * 0x18))
            {
                errors.Add($"L0 table {i}");
            }

            for (var k = 0; k < Math.Min(PerTable, total - i * PerTable); k++)
            {
                var b = i * PerTable + k;
                if (!Equal(sha1.ComputeHash(d, Base + Physical(b) * BlockSize, BlockSize), 0, d, t + k * 0x18))
                {
                    errors.Add($"block {b}");
                }
            }
        }

        return errors;
    }

    private static bool Equal(byte[] hash, int offset, byte[] d, int o)
    {
        for (var i = 0; i < 20; i++)
        {
            if (hash[offset + i] != d[o + i])
            {
                return false;
            }
        }

        return true;
    }

    public static string Hex(byte[] d, int o, int n)
    {
        var sb = new System.Text.StringBuilder(n * 2);
        for (var i = 0; i < n; i++)
        {
            sb.Append(d[o + i].ToString("X2"));
        }

        return sb.ToString();
    }

    private static uint ReadU32(byte[] d, int o) =>
        (uint)(d[o] << 24 | d[o + 1] << 16 | d[o + 2] << 8 | d[o + 3]);

    private static void WriteU32(byte[] d, int o, uint v)
    {
        d[o] = (byte)(v >> 24);
        d[o + 1] = (byte)(v >> 16);
        d[o + 2] = (byte)(v >> 8);
        d[o + 3] = (byte)v;
    }

    private static void WriteU24Le(byte[] d, int o, int v)
    {
        d[o] = (byte)v;
        d[o + 1] = (byte)(v >> 8);
        d[o + 2] = (byte)(v >> 16);
    }
}
