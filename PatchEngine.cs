using System.ComponentModel;
using System.Web.Script.Serialization;
using ChessmasterKoreanPatcher.Formats;
using ChessmasterKoreanPatcher.Patching;

namespace ChessmasterKoreanPatcher;

/// <summary>
/// 원본 STFS 패키지 하나 → 한글 패키지 하나. 흐름은 261206_패처계획.md 7절.
/// 게임 파일(0FF512ED)은 해제한 내용에 델타를 적용하고 LZX로 다시 압축한다.
/// default.xex는 xextool로 평문화 → 델타 → 치트 → 압축·암호화한다.
/// MainForm의 BackgroundWorker 안에서 돈다(imas RunIsoRoundTrip과 같은 방식).
/// </summary>
internal static class PatchEngine
{
    private const uint CodeDelta = 0x82005000;

    internal sealed class PatchProgressUpdate
    {
        public PatchProgressUpdate(string message, bool appendToLog)
        {
            Message = message;
            AppendToLog = appendToLog;
        }

        public string Message { get; private set; }
        public bool AppendToLog { get; private set; }
    }

    public static PatchManifest LoadManifest(string assetsRoot)
    {
        var path = Path.Combine(assetsRoot, "Patch", "manifest.json");
        if (!File.Exists(path))
        {
            throw new FileNotFoundException("패치 데이터를 찾을 수 없습니다.", path);
        }

        var serializer = new JavaScriptSerializer { MaxJsonLength = int.MaxValue, RecursionLimit = 64 };
        var manifest = serializer.Deserialize<PatchManifest>(File.ReadAllText(path, System.Text.Encoding.UTF8));
        if (manifest == null || manifest.FormatVersion != 1 || manifest.Files.Count == 0 || manifest.Files.Count(f => f.Kind == "xex") != 1)
        {
            throw new InvalidDataException("패치 데이터(Assets\\Patch)가 올바르지 않습니다.");
        }

        return manifest;
    }

    /// <summary>파일이 지원하는 원본 패키지인지 머리만 읽어 확인한다(크기·매직·Title ID·콘텐츠 ID). 아니면 이유를 돌려준다.</summary>
    public static string? CheckSource(PatchManifest manifest, string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists)
        {
            return "파일이 없습니다.";
        }

        var header = new byte[0x380];
        using (var stream = File.OpenRead(path))
        {
            if (stream.Length < header.Length || stream.Read(header, 0, header.Length) != header.Length)
            {
                return "STFS 패키지가 아닙니다.";
            }
        }

        if (header[0] != 'L' || header[1] != 'I' || header[2] != 'V' || header[3] != 'E')
        {
            return "STFS(LIVE) 패키지가 아닙니다.";
        }

        var titleId = StfsPackage.Hex(header, 0x360, 4);
        if (!titleId.Equals(manifest.TitleId, StringComparison.OrdinalIgnoreCase))
        {
            return "다른 게임의 패키지입니다 (Title ID " + titleId + ").";
        }

        var contentId = StfsPackage.Hex(header, 0x32C, 20);
        if (!contentId.Equals(manifest.Source.ContentId, StringComparison.OrdinalIgnoreCase) || info.Length != manifest.Source.Length)
        {
            return "지원하지 않는 판본입니다 (ID " + ShortId(contentId) + ").";
        }

        return null;
    }

    /// <summary>
    /// 폴더를 넣었을 때 그 안의 원본 패키지를 찾는다. 넣은 폴더, 그 아래 000D0000, 그 아래 58410866\000D0000만 본다
    /// (콘솔 Content 폴더 구조). 크기가 맞고 CheckSource를 통과한 첫 파일, 없으면 null.
    /// </summary>
    public static string? FindSourceInFolder(PatchManifest manifest, string folder)
    {
        var candidates = new[]
        {
            folder,
            Path.Combine(folder, "000D0000"),
            Path.Combine(folder, manifest.TitleId, "000D0000"),
        };

        foreach (var directory in candidates.Where(Directory.Exists))
        {
            foreach (var file in Directory.GetFiles(directory))
            {
                if (new FileInfo(file).Length == manifest.Source.Length && CheckSource(manifest, file) == null)
                {
                    return file;
                }
            }
        }

        return null;
    }

    /// <summary>
    /// 입력 폴더: 끌어 놓은 폴더, 파일이면 그 파일이 있는 폴더. 그 폴더가 ...\58410866\000D0000이면
    /// 58410866 폴더로 본다. 결과는 이 폴더 옆의 "<이름>_KR" 폴더(예: 58410866 → 58410866_KR).
    /// </summary>
    private static DirectoryInfo GetInputFolder(PatchManifest manifest, string sourcePath, string? inputFolder)
    {
        var folder = new DirectoryInfo(Path.GetFullPath(inputFolder ?? Path.GetDirectoryName(sourcePath) ?? throw new InvalidOperationException("원본 폴더를 알 수 없습니다.")));
        if (folder.Name.Equals("000D0000", StringComparison.OrdinalIgnoreCase) &&
            folder.Parent != null &&
            folder.Parent.Name.Equals(manifest.TitleId, StringComparison.OrdinalIgnoreCase))
        {
            folder = folder.Parent;
        }

        if (folder.Parent == null)
        {
            throw new InvalidOperationException("드라이브 맨 위 폴더에는 결과 폴더를 만들 수 없습니다. 원본을 폴더 안에 넣어 주세요.");
        }

        return folder;
    }

    public static void Run(BackgroundWorker worker, string assetsRoot, string sourcePath, string? inputFolder, bool introSkip, bool chessCoach)
    {
        var xexToolPath = Path.Combine(assetsRoot, "Tools", "xextool.exe");
        ReportStage(worker, 1, "패치 데이터 확인 중...");
        var manifest = LoadManifest(assetsRoot);
        var cheatIds = new List<string>();
        if (introSkip)
        {
            cheatIds.Add("intro_skip");
        }

        if (chessCoach)
        {
            cheatIds.Add("chess_coach");
        }

        var cheats = manifest.Cheats.Where(c => cheatIds.Contains(c.Id)).ToList();
        if (cheats.Count != cheatIds.Count)
        {
            throw new InvalidDataException("패치 데이터에 치트 정보가 없습니다.");
        }

        ReportStage(worker, 3, "원본 패키지 확인 중...");
        sourcePath = Path.GetFullPath(sourcePath);
        var problem = CheckSource(manifest, sourcePath);
        if (problem != null)
        {
            throw new GameDataException(problem);
        }

        var source = File.ReadAllBytes(sourcePath);
        var sourceHash = HashUtility.Sha256(source);
        if (source.LongLength != manifest.Source.Length || !sourceHash.Equals(manifest.Source.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new GameDataException("원본 패키지 해시가 다릅니다 (ID " + ShortId(sourceHash) + ").");
        }

        var package = new StfsPackage(source);
        var targets = FindPatchTargets(package, manifest);

        // 결과는 입력 폴더 옆의 "<입력 폴더 이름>_KR". 그 안에서 패키지는 입력 폴더 안의 원본과 같은 상대 경로에 둔다.
        var input = GetInputFolder(manifest, sourcePath, inputFolder);
        var outputDirectory = input.Parent!.FullName;
        var baseName = input.Name;
        var relativeDirectory = GetRelativeDirectory(input.FullName, Path.GetDirectoryName(sourcePath)!);
        var workRoot = GetAvailableDirectoryPath(Path.Combine(outputDirectory, baseName + "_patcher_work"));
        var resultDirectory = GetAvailableDirectoryPath(Path.Combine(outputDirectory, baseName + "_KR"));
        try
        {
            Directory.CreateDirectory(workRoot);
            ReportStage(worker, 5, "바꿀 파일 " + targets.Count + "개를 찾았습니다.");

            // 게임 파일(0FF512ED): 10~70%
            var replacements = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
            var cmFiles = manifest.Files.Where(f => f.Kind == "cm").ToList();
            var done = 0;
            var gate = new object();
            var options = new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount - 1) };
            Parallel.ForEach(cmFiles, options, file =>
            {
                var entry = targets[file.PathId];
                var patched = PatchGameFile(assetsRoot, package.ReadFile(entry), file);
                lock (gate)
                {
                    replacements[entry.Path] = patched;
                    done++;
                    Report(worker, 10 + 60 * done / cmFiles.Count, "게임 데이터 패치 중... (" + done + "/" + cmFiles.Count + ")");
                }
            });
            ReportStage(worker, 70, "게임 데이터 " + cmFiles.Count + "개를 패치했습니다.");

            // default.xex: 70~85%
            var xexFile = manifest.Files.Single(f => f.Kind == "xex");
            var xexEntry = targets[xexFile.PathId];
            replacements[xexEntry.Path] = PatchXex(worker, assetsRoot, xexToolPath, package.ReadFile(xexEntry), xexFile, cheats, workRoot);

            // STFS: 85~97%
            ReportStage(worker, 85, "패키지 쓰는 중...");
            var output = package.Build(replacements);
            ReportStage(worker, 92, "패키지 검사 중...");
            VerifyPackage(output, replacements);
            var contentId = StfsPackage.Hex(output, 0x32C, 20);

            var packageDirectory = relativeDirectory.Length == 0 ? resultDirectory : Path.Combine(resultDirectory, relativeDirectory);
            Directory.CreateDirectory(packageDirectory);
            var packagePath = Path.Combine(packageDirectory, contentId);
            var temporaryPath = Path.Combine(workRoot, contentId + ".tmp");
            File.WriteAllBytes(temporaryPath, output);
            File.Move(temporaryPath, packagePath);

            ReportStage(worker, 99, "임시 작업 폴더 정리 중...");
            DeleteTemporaryWorkDirectory(workRoot, outputDirectory, baseName + "_patcher_work");

            ReportStage(
                worker,
                100,
                "완료: 게임 데이터 " + cmFiles.Count + "개, XEX 1개 반영" +
                (cheats.Count == 0 ? string.Empty : ", 치트: " + string.Join(", ", cheats.Select(c => c.Name).ToArray())) +
                ", " + packagePath);
            ReportStage(worker, 100, "이 패키지를 콘솔의 Content\\0000000000000000\\58410866\\000D0000\\ 폴더에 넣으세요. 원본 패키지는 그 폴더에서 빼 두세요.");
        }
        catch
        {
            // 중간에 실패하면 이번 실행에서 만든 작업 폴더와 덜 만들어진 결과물을 지우고, 오류는 그대로 알린다.
            ReportStage(worker, 0, "오류가 발생해 임시 파일을 정리하는 중...");
            TryCleanUp(() => DeleteTemporaryWorkDirectory(workRoot, outputDirectory, baseName + "_patcher_work"));
            TryCleanUp(() => DeleteTemporaryWorkDirectory(resultDirectory, outputDirectory, baseName + "_KR"));
            throw;
        }
    }

    private static Dictionary<string, StfsPackage.Entry> FindPatchTargets(StfsPackage package, PatchManifest manifest)
    {
        var wanted = new HashSet<string>(manifest.Files.Select(f => f.PathId), StringComparer.OrdinalIgnoreCase);
        var result = new Dictionary<string, StfsPackage.Entry>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in package.Entries.Where(e => !e.IsDirectory))
        {
            var id = PatchIdentity.FromRelativePath(entry.Path);
            if (wanted.Contains(id))
            {
                result[id] = entry;
            }
        }

        if (result.Count != wanted.Count)
        {
            throw new GameDataException("패치 대상 파일 수가 맞지 않습니다 (" + result.Count + "/" + wanted.Count + ").");
        }

        return result;
    }

    /// <summary>원본 해시 → 해제 → 해제 해시 → 델타 → 결과 해시 → LZX 압축 → 다시 해제해 결과 해시.</summary>
    private static byte[] PatchGameFile(string assetsRoot, byte[] raw, PatchFile file)
    {
        VerifySource(raw, file.SourceLength, file.SourceSha256, "원본 파일");
        var decoded = CmFile.Decode(raw);
        VerifySource(decoded, file.DecodedSourceLength, file.DecodedSourceSha256, "원본 데이터");
        var target = BinaryDelta.Apply(decoded, File.ReadAllBytes(ResolveDeltaPath(assetsRoot, file.DeltaFile)));
        VerifyResult(target, file.TargetLength, file.TargetSha256, "패치 결과");
        var checksum = new byte[4];
        Buffer.BlockCopy(raw, 8, checksum, 0, 4);
        var encoded = CmFile.EncodeLzx(target, checksum);
        VerifyResult(CmFile.Decode(encoded), file.TargetLength, file.TargetSha256, "압축 결과");
        return encoded;
    }

    private static byte[] PatchXex(
        BackgroundWorker worker,
        string assetsRoot,
        string xexToolPath,
        byte[] raw,
        PatchFile file,
        IReadOnlyList<CheatEntry> cheats,
        string workRoot)
    {
        ReportStage(worker, 72, "default.xex 패치 중...");
        string detectedVersion;
        if (!XexToolValidator.IsSupported(xexToolPath, out detectedVersion))
        {
            throw new InvalidOperationException(string.IsNullOrEmpty(detectedVersion)
                ? "내장 xextool.exe 6.3을 확인할 수 없습니다. Assets\\Tools 폴더를 확인해 주세요."
                : "내장 xextool.exe가 6.3 버전이 아닙니다. 감지된 버전: " + detectedVersion);
        }

        VerifySource(raw, file.SourceLength, file.SourceSha256, "원본 default.xex");
        var original = Path.Combine(workRoot, "original.xex");
        var plain = Path.Combine(workRoot, "plain.xex");
        var patched = Path.Combine(workRoot, "patched.xex");
        var release = Path.Combine(workRoot, "release.xex");
        File.WriteAllBytes(original, raw);
        RunXexTool(xexToolPath, workRoot, "-c u -e u -o " + Quote(plain) + " " + Quote(original));
        var decoded = File.ReadAllBytes(plain);
        VerifySource(decoded, file.DecodedSourceLength, file.DecodedSourceSha256, "원본 default.xex(평문)");

        var target = BinaryDelta.Apply(decoded, File.ReadAllBytes(ResolveDeltaPath(assetsRoot, file.DeltaFile)));
        VerifyResult(target, file.TargetLength, file.TargetSha256, "default.xex 패치 결과");
        foreach (var cheat in cheats)
        {
            ApplyCheat(target, cheat);
            ReportStage(worker, 76, "치트 적용: " + cheat.Name);
        }

        File.WriteAllBytes(patched, target);
        ReportStage(worker, 78, "default.xex 압축·암호화 중...");
        RunXexTool(xexToolPath, workRoot, "-c c -e e -o " + Quote(release) + " " + Quote(patched));

        // 압축·암호화한 결과를 다시 풀어 메모리 이미지(basefile)가 패치한 평문과 같은지 본다.
        var expectedBase = Path.Combine(workRoot, "expected.bin");
        var releaseBase = Path.Combine(workRoot, "release.bin");
        RunXexTool(xexToolPath, workRoot, "-b " + Quote(expectedBase) + " " + Quote(patched));
        RunXexTool(xexToolPath, workRoot, "-b " + Quote(releaseBase) + " " + Quote(release));
        if (!HashUtility.Sha256(expectedBase).Equals(HashUtility.Sha256(releaseBase), StringComparison.Ordinal))
        {
            throw new InvalidDataException("default.xex 압축 결과를 검증하지 못했습니다.");
        }

        ReportStage(worker, 84, "default.xex 패치를 마쳤습니다.");
        return File.ReadAllBytes(release);
    }

    private static void RunXexTool(string xexToolPath, string workRoot, string arguments)
    {
        ExternalToolRunner.Run(xexToolPath, arguments, workRoot, "xextool.exe");
    }

    private static string Quote(string value) => ExternalToolRunner.QuoteArgument(value);

    private static void ApplyCheat(byte[] plain, CheatEntry cheat)
    {
        foreach (var edit in cheat.Edits)
        {
            var va = Convert.ToUInt32(edit.Va, 16);
            var original = Convert.ToUInt32(edit.Original, 16);
            var patched = Convert.ToUInt32(edit.Patched, 16);
            var offset = checked((int)(va - CodeDelta));
            if (offset < 0 || offset + 4 > plain.Length)
            {
                throw new InvalidDataException("치트 위치가 올바르지 않습니다 (" + cheat.Name + ").");
            }

            var current = (uint)(plain[offset] << 24 | plain[offset + 1] << 16 | plain[offset + 2] << 8 | plain[offset + 3]);
            if (current != original)
            {
                throw new GameDataException("치트를 넣을 코드가 예상과 다릅니다 (" + cheat.Name + ", " + edit.Va + ").");
            }

            plain[offset] = (byte)(patched >> 24);
            plain[offset + 1] = (byte)(patched >> 16);
            plain[offset + 2] = (byte)(patched >> 8);
            plain[offset + 3] = (byte)patched;
        }
    }

    /// <summary>해시 트리·헤더 해시를 검사하고, 바꾼 파일을 다시 읽어 같은지 본다.</summary>
    private static void VerifyPackage(byte[] output, IReadOnlyDictionary<string, byte[]> replacements)
    {
        var errors = StfsPackage.Verify(output);
        if (errors.Count != 0)
        {
            throw new InvalidDataException("만든 패키지의 해시 검사에 실패했습니다: " + errors[0]);
        }

        var written = new StfsPackage(output);
        foreach (var pair in replacements)
        {
            var entry = written.Find(pair.Key) ?? throw new InvalidDataException("만든 패키지에 파일이 없습니다.");
            if (!HashUtility.Sha256(written.ReadFile(entry)).Equals(HashUtility.Sha256(pair.Value), StringComparison.Ordinal))
            {
                throw new InvalidDataException("만든 패키지의 파일 내용이 다릅니다.");
            }
        }
    }

    // 원본 쪽 해시가 다르면 원본이 아니다(GameDataException). 결과 쪽이 다르면 패처 오류다.
    private static void VerifySource(byte[] data, long length, string sha256, string what)
    {
        if (data.LongLength != length || !HashUtility.Sha256(data).Equals(sha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new GameDataException(what + "의 내용이 다릅니다 (ID " + ShortId(sha256) + ").");
        }
    }

    private static void VerifyResult(byte[] data, long length, string sha256, string what)
    {
        if (data.LongLength != length || !HashUtility.Sha256(data).Equals(sha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException(what + "를 검증하지 못했습니다 (ID " + ShortId(sha256) + ").");
        }
    }

    private static string ResolveDeltaPath(string assetsRoot, string relativePath)
    {
        var packageRoot = Path.Combine(assetsRoot, "Patch");
        var fullPath = Path.GetFullPath(Path.Combine(packageRoot, relativePath));
        var root = Path.GetFullPath(packageRoot) + Path.DirectorySeparatorChar;
        if (!fullPath.StartsWith(root, StringComparison.OrdinalIgnoreCase) || !File.Exists(fullPath))
        {
            throw new FileNotFoundException("패치 델타 파일이 없거나 경로가 올바르지 않습니다.", relativePath);
        }

        return fullPath;
    }

    private static string ShortId(string value) => value.Length <= 8 ? value : value.Substring(0, 8);

    private static string GetAvailableDirectoryPath(string desiredPath)
    {
        if (!Directory.Exists(desiredPath) && !File.Exists(desiredPath))
        {
            return desiredPath;
        }

        for (var i = 1; i < 1000; i++)
        {
            var candidate = desiredPath + "_" + i;
            if (!Directory.Exists(candidate) && !File.Exists(candidate))
            {
                return candidate;
            }
        }

        throw new IOException("사용 가능한 폴더 이름을 찾을 수 없습니다.");
    }

    /// <summary>원본 폴더 바로 아래에 있고 이름이 예상한 형식(name 또는 name_숫자)인 폴더만 지운다.</summary>
    private static void DeleteTemporaryWorkDirectory(string workRoot, string outputDirectory, string expectedName)
    {
        var workDirectory = new DirectoryInfo(Path.GetFullPath(workRoot));
        if (!workDirectory.Exists)
        {
            return;
        }

        var fullOutputDirectory = new DirectoryInfo(Path.GetFullPath(outputDirectory)).FullName.TrimEnd('\\');
        if (workDirectory.Parent == null || !workDirectory.Parent.FullName.TrimEnd('\\').Equals(fullOutputDirectory, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("임시 작업 폴더가 원본 폴더 바로 아래에 있지 않습니다.");
        }

        if (!IsExpectedName(workDirectory.Name, expectedName))
        {
            throw new InvalidOperationException("임시 작업 폴더 이름이 예상한 형식과 다릅니다.");
        }

        EnsureNoReparsePoints(workDirectory.FullName);
        Directory.Delete(workDirectory.FullName, true);
    }

    /// <summary>root 안에서 directory의 상대 경로(같으면 빈 문자열). 원본은 입력 폴더 안에 있어야 한다.</summary>
    private static string GetRelativeDirectory(string root, string directory)
    {
        var rootPath = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar);
        var path = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar);
        if (path.Equals(rootPath, StringComparison.OrdinalIgnoreCase))
        {
            return string.Empty;
        }

        if (!path.StartsWith(rootPath + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("원본 패키지가 입력 폴더 안에 없습니다.");
        }

        return path.Substring(rootPath.Length + 1);
    }

    private static bool IsExpectedName(string name, string expectedName)
    {
        if (name.Equals(expectedName, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var prefix = expectedName + "_";
        return name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
               name.Length > prefix.Length &&
               name.Substring(prefix.Length).All(char.IsDigit);
    }

    private static void EnsureNoReparsePoints(string directoryPath)
    {
        if ((File.GetAttributes(directoryPath) & FileAttributes.ReparsePoint) != 0)
        {
            throw new IOException("임시 작업 폴더에 재분석 지점이 있어 안전하게 삭제할 수 없습니다.");
        }

        foreach (var entry in Directory.GetFileSystemEntries(directoryPath))
        {
            var attributes = File.GetAttributes(entry);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                throw new IOException("임시 작업 폴더에 재분석 지점이 있어 안전하게 삭제할 수 없습니다.");
            }

            if ((attributes & FileAttributes.Directory) != 0)
            {
                EnsureNoReparsePoints(entry);
            }
        }
    }

    private static void TryCleanUp(Action cleanUp)
    {
        try
        {
            cleanUp();
        }
        catch
        {
        }
    }

    private static void Report(BackgroundWorker worker, int percent, string message)
    {
        worker.ReportProgress(percent, new PatchProgressUpdate(message, false));
    }

    private static void ReportStage(BackgroundWorker worker, int percent, string message)
    {
        worker.ReportProgress(percent, new PatchProgressUpdate(message, true));
    }
}
