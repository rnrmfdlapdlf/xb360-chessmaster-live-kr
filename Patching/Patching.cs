using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace ChessmasterKoreanPatcher.Patching;

/// <summary>assets/Patch/manifest.json (tools/export_patcher_assets.py).</summary>
public sealed class PatchManifest
{
    public int FormatVersion { get; set; }
    public string PatchVersion { get; set; } = string.Empty;
    public string TitleId { get; set; } = string.Empty;
    public string RequiredXexToolVersion { get; set; } = string.Empty;
    public SourcePackage Source { get; set; } = new();
    public List<PatchFile> Files { get; set; } = new();
    public List<CheatEntry> Cheats { get; set; } = new();
}

public sealed class SourcePackage
{
    public string ContentId { get; set; } = string.Empty;
    public long Length { get; set; }
    public string Sha256 { get; set; } = string.Empty;
}

/// <summary>
/// One changed file. Kind "cm": 0FF512ED game file, the delta turns the decoded original into the
/// decoded target. Kind "xex": default.xex, the delta turns the plain original (xextool -c u -e u)
/// into the plain patched xex. Source* = the file as stored in the package.
/// </summary>
public sealed class PatchFile
{
    public string PathId { get; set; } = string.Empty;
    public string Kind { get; set; } = string.Empty;
    public long SourceLength { get; set; }
    public string SourceSha256 { get; set; } = string.Empty;
    public long DecodedSourceLength { get; set; }
    public string DecodedSourceSha256 { get; set; } = string.Empty;
    public long TargetLength { get; set; }
    public string TargetSha256 { get; set; } = string.Empty;
    public string DeltaFile { get; set; } = string.Empty;
}

public sealed class CheatEntry
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public List<CheatEdit> Edits { get; set; } = new();
}

public sealed class CheatEdit
{
    public string Va { get; set; } = string.Empty;
    public string Original { get; set; } = string.Empty;
    public string Patched { get; set; } = string.Empty;
}

public static class HashUtility
{
    public static string Sha256(byte[] data)
    {
        using var sha = SHA256.Create();
        return ToHex(sha.ComputeHash(data));
    }

    public static string Sha256(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.SequentialScan);
        using var sha = SHA256.Create();
        return ToHex(sha.ComputeHash(stream));
    }

    public static string ToHex(byte[] bytes)
    {
        const string alphabet = "0123456789ABCDEF";
        var result = new char[bytes.Length * 2];
        for (var i = 0; i < bytes.Length; i++)
        {
            result[i * 2] = alphabet[bytes[i] >> 4];
            result[i * 2 + 1] = alphabet[bytes[i] & 0x0F];
        }

        return new string(result);
    }
}

/// <summary>Game paths are stored only as this keyed digest (same key as tools/export_patcher_assets.py).</summary>
public static class PatchIdentity
{
    private static readonly byte[] PathKey = FromHex("3F9A1C64D2B87E05A1C3F0E9B6D24785C9E1A07B34F26D18E5B9C0A7D3F81264");

    public static string FromRelativePath(string relativePath)
    {
        var normalized = relativePath.Replace('\\', '/').TrimStart('/').ToUpperInvariant();
        using var hmac = new HMACSHA256(PathKey);
        return HashUtility.ToHex(hmac.ComputeHash(Encoding.UTF8.GetBytes(normalized)));
    }

    private static byte[] FromHex(string value)
    {
        var result = new byte[value.Length / 2];
        for (var i = 0; i < result.Length; i++)
        {
            result[i] = Convert.ToByte(value.Substring(i * 2, 2), 16);
        }

        return result;
    }
}

/// <summary>EDF patcher delta format (gzip: magic 'EDP1', version 1, lengths, copy/literal ops).</summary>
public static class BinaryDelta
{
    private const uint Magic = 0x31504445;
    private const int FormatVersion = 1;

    public static byte[] Apply(byte[] source, byte[] delta)
    {
        using var gzip = new GZipStream(new MemoryStream(delta), CompressionMode.Decompress);
        using var reader = new BinaryReader(gzip);
        if (reader.ReadUInt32() != Magic || reader.ReadInt32() != FormatVersion)
        {
            throw new InvalidDataException("지원하지 않는 델타 파일입니다.");
        }

        var sourceLength = reader.ReadInt64();
        var targetLength = reader.ReadInt64();
        var operations = reader.ReadInt32();
        if (sourceLength != source.Length || targetLength < 0 || targetLength > int.MaxValue || operations < 0)
        {
            throw new InvalidDataException("델타 파일의 크기 정보가 올바르지 않습니다.");
        }

        var target = new byte[targetLength];
        var position = 0;
        for (var i = 0; i < operations; i++)
        {
            switch (reader.ReadByte())
            {
                case 0:
                {
                    var offset = reader.ReadInt64();
                    var length = reader.ReadInt32();
                    if (offset < 0 || length < 0 || offset + length > source.Length || position + length > target.Length)
                    {
                        throw new InvalidDataException("델타 복사 범위가 올바르지 않습니다.");
                    }

                    Buffer.BlockCopy(source, (int)offset, target, position, length);
                    position += length;
                    break;
                }
                case 1:
                {
                    var length = reader.ReadInt32();
                    if (length < 0 || position + length > target.Length)
                    {
                        throw new InvalidDataException("델타 데이터 길이가 올바르지 않습니다.");
                    }

                    var read = 0;
                    while (read < length)
                    {
                        var n = reader.Read(target, position + read, length - read);
                        if (n == 0)
                        {
                            throw new EndOfStreamException();
                        }

                        read += n;
                    }

                    position += length;
                    break;
                }
                default:
                    throw new InvalidDataException("알 수 없는 델타 명령입니다.");
            }
        }

        if (position != target.Length)
        {
            throw new InvalidDataException("델타 적용 결과의 크기가 일치하지 않습니다.");
        }

        return target;
    }
}
