using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MuseLauncher.Core;

/// <summary>
/// Windows 轻量升级包（patch zip）的构建、安全解压、SHA-256 校验及热替换脚本生成（纯逻辑层，跨平台可单测）。
/// </summary>
public static class UpdatePackageHelper
{
    public const string ManifestFileName = "update-manifest.json";
    public const int SupportedSchemaVersion = 1;
    public const string DefaultEntryExecutable = "MuseLauncher.exe";
    public const string CurrentRuntimeFramework = "net8.0";

    /// <summary>zip 条目数上限（现行完整包约 480 个文件），防 zip bomb / 条目洪水。</summary>
    public const int MaximumArchiveEntries = 4096;
    /// <summary>单条目解压大小上限（现行最大单文件约 16 MB）。</summary>
    public const long MaximumEntryBytes = 256L * 1024 * 1024;
    /// <summary>解压总量上限（现行完整包解压约 173 MB），防 zip bomb 填盘。</summary>
    public const long MaximumExtractedBytes = 1024L * 1024 * 1024;

    /// <summary>更新包内允许出现的文件扩展名；脚本/批处理等可执行载体一律拒绝。</summary>
    private static readonly HashSet<string> AllowedPayloadExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".dll", ".exe", ".json", ".xml", ".pdb", ".config", ".ico",
    };

    /// <summary>removeFiles 允许删除的扩展名（仅程序文件类）。</summary>
    private static readonly HashSet<string> AllowedRemoveExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".dll", ".pdb", ".xml", ".config", ".ico",
    };

    /// <summary>绝不允许更新包覆盖或删除的数据路径段（账号/备份/头像/浏览器 profile 等）。</summary>
    private static readonly HashSet<string> ProtectedPathSegments = new(StringComparer.OrdinalIgnoreCase)
    {
        "backups", "avatars", "profiles", "backgrounds",
    };

    /// <summary>绝不允许更新包覆盖或删除的数据文件名。</summary>
    private static readonly HashSet<string> ProtectedFileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "accounts.json", "accounts.json.bak", "pending-muse-credentials.bin",
    };

    /// <summary>更新脚本绝不删除的关键程序文件。</summary>
    private static readonly HashSet<string> CriticalFileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "MuseLauncher.exe", "MuseLauncher.dll", "MuseLauncher.Core.dll",
    };

    /// <summary>相对路径是否指向受保护的数据文件/目录（更新包不得覆盖、removeFiles 不得删除）。</summary>
    public static bool IsProtectedDataPath(string? relativePath)
    {
        if (!TryNormalizeRelativePath(relativePath, out var normalized)) return true;
        var segments = normalized.Split('/');
        foreach (var segment in segments)
            if (ProtectedPathSegments.Contains(segment)) return true;
        var fileName = segments[^1];
        if (ProtectedFileNames.Contains(fileName)) return true;
        if (fileName.StartsWith("accounts.json.corrupt.", StringComparison.OrdinalIgnoreCase)) return true;
        var ext = Path.GetExtension(fileName);
        return ext.Equals(".musecred", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".musebak", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsAllowedPayloadPath(string normalized)
        => !IsProtectedDataPath(normalized)
            && AllowedPayloadExtensions.Contains(Path.GetExtension(normalized));

    private static bool IsAllowedRemovePath(string normalized)
    {
        if (IsProtectedDataPath(normalized)) return false;
        var fileName = normalized.Split('/')[^1];
        if (CriticalFileNames.Contains(fileName)) return false;
        if (fileName.Equals(ManifestFileName, StringComparison.OrdinalIgnoreCase)) return false;
        return AllowedRemoveExtensions.Contains(Path.GetExtension(normalized));
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public sealed record UpdateFileEntry(
        string Path,
        string Sha256,
        long Size);

    public sealed record UpdateManifest(
        int SchemaVersion,
        string Kind,
        string Version,
        string RuntimeFramework,
        string EntryExecutable,
        IReadOnlyList<UpdateFileEntry> Files,
        IReadOnlyList<string>? RemoveFiles = null);

    public enum StageStatus
    {
        Ok,
        InvalidArchive,
        InvalidManifest,
        IncompatibleRuntime,
        IntegrityCheckFailed,
        MissingEntryExecutable,
    }

    public sealed record StagedUpdateResult(
        StageStatus Status,
        string ErrorMessage,
        string PayloadDir,
        bool IsPatch,
        string Version,
        string EntryExecutable,
        int FileCount,
        IReadOnlyList<string> RemoveFiles,
        IReadOnlyList<string>? AllowedFiles = null)
    {
        /// <summary>更新脚本只许复制这些相对路径（清单内文件；完整包为校验过的全部文件）。</summary>
        public IReadOnlyList<string> AllowedCopyFiles => AllowedFiles ?? Array.Empty<string>();
    }

    /// <summary>
    /// 严格校验并归一化升级包内的相对路径，阻断 zip-slip、绝对路径、盘符及控制字符。
    /// </summary>
    public static bool TryNormalizeRelativePath(string? raw, out string normalized)
    {
        normalized = "";
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var s = raw.Replace('\\', '/');
        if (s.StartsWith('/') || s.EndsWith('/')) return false;
        if (s.Contains('\0') || s.Contains(':')) return false;

        var segments = s.Split('/');
        foreach (var seg in segments)
        {
            if (string.IsNullOrWhiteSpace(seg) || seg == "." || seg == "..")
                return false;
            foreach (var ch in seg)
            {
                if (char.IsControl(ch)) return false;
            }
        }

        normalized = string.Join('/', segments);
        return true;
    }

    public static string ComputeFileSha256Hex(string filePath)
    {
        using var stream = File.OpenRead(filePath);
        var hash = SHA256.HashData(stream);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    public static UpdateManifest? ParseManifest(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            return JsonSerializer.Deserialize<UpdateManifest>(json, JsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static string SerializeManifest(UpdateManifest manifest)
        => JsonSerializer.Serialize(manifest, JsonOptions);

    /// <summary>
    /// 从 MuseLauncher.deps.json 中提取应用本体与非 runtimepack 的 NuGet 依赖文件名（跳过 .NET 运行时 DLL）。
    /// </summary>
    public static IReadOnlyList<string> SelectPatchFileNamesFromDepsJson(string? depsJson)
    {
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "MuseLauncher.exe",
            "MuseLauncher.dll",
            "MuseLauncher.Core.dll",
            "MuseLauncher.deps.json",
            "MuseLauncher.runtimeconfig.json",
            "MuseLauncher.pdb",
            "MuseLauncher.Core.pdb",
        };

        if (string.IsNullOrWhiteSpace(depsJson))
            return files.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();

        try
        {
            using var doc = JsonDocument.Parse(depsJson);
            var root = doc.RootElement;
            if (!root.TryGetProperty("targets", out var targets) || targets.ValueKind != JsonValueKind.Object)
                return files.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();

            foreach (var target in targets.EnumerateObject())
            {
                if (target.Value.ValueKind != JsonValueKind.Object) continue;
                foreach (var pkg in target.Value.EnumerateObject())
                {
                    if (pkg.Name.StartsWith("runtimepack.", StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (pkg.Value.ValueKind != JsonValueKind.Object) continue;

                    CollectAssetFileNames(pkg.Value, "runtime", files);
                    CollectAssetFileNames(pkg.Value, "native", files);
                }
            }
        }
        catch (JsonException)
        {
            // 回退到基础应用文件集
        }

        return files.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static void CollectAssetFileNames(JsonElement pkgObj, string propertyName, HashSet<string> sink)
    {
        if (!pkgObj.TryGetProperty(propertyName, out var section) || section.ValueKind != JsonValueKind.Object)
            return;
        foreach (var entry in section.EnumerateObject())
        {
            var fileName = Path.GetFileName(entry.Name.Replace('\\', '/'));
            if (!string.IsNullOrWhiteSpace(fileName))
                sink.Add(fileName);
        }
    }

    /// <summary>
    /// 从自包含发布目录生成轻量升级包（包含应用文件、非运行时依赖及带 SHA-256 校验的 update-manifest.json）。
    /// </summary>
    public static UpdateManifest CreatePatchPackage(
        string publishDir,
        string outputZipPath,
        string version,
        string runtimeFramework = CurrentRuntimeFramework,
        IReadOnlyList<string>? removeFiles = null)
    {
        if (!Directory.Exists(publishDir))
            throw new DirectoryNotFoundException("Publish directory not found: " + publishDir);

        var depsPath = Path.Combine(publishDir, "MuseLauncher.deps.json");
        var depsJson = File.Exists(depsPath) ? File.ReadAllText(depsPath) : null;
        var candidateNames = SelectPatchFileNamesFromDepsJson(depsJson);

        var entries = new List<UpdateFileEntry>();
        var filesToPack = new List<(string RelPath, string FullPath)>();

        foreach (var name in candidateNames)
        {
            var fullPath = Path.Combine(publishDir, name);
            if (!File.Exists(fullPath)) continue;
            if (!TryNormalizeRelativePath(name, out var relPath)) continue;
            var info = new FileInfo(fullPath);
            entries.Add(new UpdateFileEntry(relPath, ComputeFileSha256Hex(fullPath), info.Length));
            filesToPack.Add((relPath, fullPath));
        }

        if (entries.Count == 0)
            throw new InvalidOperationException("No patch payload files found in: " + publishDir);

        var normalizedRemoves = new List<string>();
        if (removeFiles != null)
        {
            foreach (var rf in removeFiles)
            {
                if (!TryNormalizeRelativePath(rf, out var nr) || !IsAllowedRemovePath(nr))
                    throw new InvalidDataException("removeFiles contains a disallowed path: " + rf);
                normalizedRemoves.Add(nr);
            }
        }

        var manifest = new UpdateManifest(
            SchemaVersion: SupportedSchemaVersion,
            Kind: "patch",
            Version: AppUpdateHelper.NormalizeVersion(version),
            RuntimeFramework: runtimeFramework,
            EntryExecutable: DefaultEntryExecutable,
            Files: entries,
            RemoveFiles: normalizedRemoves.Count > 0 ? normalizedRemoves : null);

        var parentDir = Path.GetDirectoryName(outputZipPath);
        if (!string.IsNullOrEmpty(parentDir))
            Directory.CreateDirectory(parentDir);
        if (File.Exists(outputZipPath))
            File.Delete(outputZipPath);

        using var archive = ZipFile.Open(outputZipPath, ZipArchiveMode.Create);
        foreach (var (relPath, fullPath) in filesToPack)
        {
            archive.CreateEntryFromFile(fullPath, relPath, CompressionLevel.Optimal);
        }

        var manifestEntry = archive.CreateEntry(ManifestFileName, CompressionLevel.Optimal);
        using (var writer = new StreamWriter(manifestEntry.Open(), new UTF8Encoding(false)))
        {
            writer.Write(SerializeManifest(manifest));
        }

        return manifest;
    }

    /// <summary>
    /// 安全解压并校验下载的升级包（同时支持带 update-manifest.json 的轻量升级包与传统完整 zip）。
    /// expectedAssetDigest 为 GitHub API 返回的 asset digest：缺失/无效/与 zip 实际 SHA-256
    /// 不符一律拒绝，manifest 内的自证哈希只作第二层校验，不能替代外部摘要。
    /// 真签名（Authenticode / manifest 签名）需发布密钥，未在此实现。
    /// </summary>
    public static StagedUpdateResult VerifyAndStagePackage(
        string zipPath,
        string stagingDir,
        string? expectedAssetDigest,
        string currentRuntimeFramework = CurrentRuntimeFramework)
    {
        if (!AppUpdateHelper.TryNormalizeSha256Digest(expectedAssetDigest, out var expectedHex))
            return Fail(StageStatus.IntegrityCheckFailed,
                "Update package has no valid GitHub asset digest; refusing to install.");
        if (!File.Exists(zipPath))
            return Fail(StageStatus.InvalidArchive, "Update package file not found.");
        if (new FileInfo(zipPath).Length > AppUpdateHelper.MaximumFullAssetBytes)
            return Fail(StageStatus.InvalidArchive, "Update package exceeds the download size limit.");
        if (!string.Equals(ComputeFileSha256Hex(zipPath), expectedHex, StringComparison.OrdinalIgnoreCase))
            return Fail(StageStatus.IntegrityCheckFailed,
                "Update package SHA-256 does not match the GitHub asset digest.");

        var fullStagingRoot = Path.GetFullPath(stagingDir);
        if (Path.GetPathRoot(fullStagingRoot) == fullStagingRoot)
            return Fail(StageStatus.InvalidArchive, "Invalid staging directory.");

        try
        {
            if (Directory.Exists(stagingDir))
                Directory.Delete(stagingDir, recursive: true);
            Directory.CreateDirectory(stagingDir);

            var stagingPrefix = fullStagingRoot;
            if (!stagingPrefix.EndsWith(Path.DirectorySeparatorChar))
                stagingPrefix += Path.DirectorySeparatorChar;

            using var archive = ZipFile.OpenRead(zipPath);
            if (archive.Entries.Count > MaximumArchiveEntries)
                return Fail(StageStatus.InvalidArchive, "Archive contains too many entries.");

            var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var extractedFiles = 0;
            long extractedBytes = 0;
            foreach (var entry in archive.Entries)
            {
                // 跳过目录项
                if (string.IsNullOrEmpty(entry.Name) && (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\')))
                    continue;

                // 拒绝符号链接条目（Unix 文件类型 0xA000），避免链接指向 staging 外。
                var unixMode = (entry.ExternalAttributes >> 16) & 0xF000;
                if (unixMode == 0xA000)
                    return Fail(StageStatus.InvalidArchive, "Archive contains a symbolic link entry.");

                if (!TryNormalizeRelativePath(entry.FullName, out var safeRel))
                    return Fail(StageStatus.InvalidArchive, "Archive contains unsafe entry path: " + entry.FullName);
                if (!seenPaths.Add(safeRel))
                    return Fail(StageStatus.InvalidArchive, "Archive contains duplicate entry: " + safeRel);
                if (entry.Length > MaximumEntryBytes)
                    return Fail(StageStatus.InvalidArchive, "Archive entry too large: " + safeRel);
                extractedBytes += entry.Length;
                if (extractedBytes > MaximumExtractedBytes)
                    return Fail(StageStatus.InvalidArchive, "Archive extracted size exceeds the limit.");

                var destPath = Path.GetFullPath(Path.Combine(stagingPrefix,
                    safeRel.Replace('/', Path.DirectorySeparatorChar)));
                if (!destPath.StartsWith(stagingPrefix, StringComparison.OrdinalIgnoreCase))
                    return Fail(StageStatus.InvalidArchive, "Archive entry escapes staging directory: " + entry.FullName);

                var destDir = Path.GetDirectoryName(destPath);
                if (!string.IsNullOrEmpty(destDir))
                    Directory.CreateDirectory(destDir);

                // 流式解压并按实际字节计数，条目头谎报长度也拦得住。
                using var source = entry.Open();
                using var target = new FileStream(destPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                var buffer = new byte[65536];
                long entryBytes = 0;
                int read;
                while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
                {
                    entryBytes += read;
                    if (entryBytes > MaximumEntryBytes)
                        return Fail(StageStatus.InvalidArchive, "Archive entry too large: " + safeRel);
                    target.Write(buffer, 0, read);
                }
                if (entryBytes != entry.Length)
                    return Fail(StageStatus.InvalidArchive, "Archive entry size mismatch: " + safeRel);
                extractedFiles++;
            }

            if (extractedFiles == 0)
                return Fail(StageStatus.InvalidArchive, "Archive is empty.");
        }
        catch (InvalidDataException ex)
        {
            return Fail(StageStatus.InvalidArchive, "Corrupt update archive: " + ex.Message);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Fail(StageStatus.InvalidArchive, "Failed to extract update archive: " + ex.Message);
        }

        var payloadDir = ResolvePayloadRoot(stagingDir);
        var payloadPrefix = Path.GetFullPath(payloadDir);
        if (!payloadPrefix.EndsWith(Path.DirectorySeparatorChar))
            payloadPrefix += Path.DirectorySeparatorChar;
        var payloadFiles = Directory.EnumerateFiles(payloadDir, "*", SearchOption.AllDirectories)
            .Select(f => Path.GetFullPath(f)[payloadPrefix.Length..]
                .Replace(Path.DirectorySeparatorChar, '/'))
            .ToList();
        var manifestPath = Path.Combine(payloadDir, ManifestFileName);

        if (File.Exists(manifestPath))
        {
            var manifest = ParseManifest(File.ReadAllText(manifestPath, Encoding.UTF8));
            if (manifest == null || manifest.SchemaVersion != SupportedSchemaVersion)
                return Fail(StageStatus.InvalidManifest, "Unsupported or malformed update manifest.");

            var isPatch = string.Equals(manifest.Kind, "patch", StringComparison.OrdinalIgnoreCase);
            if (!isPatch && !string.Equals(manifest.Kind, "full", StringComparison.OrdinalIgnoreCase))
                return Fail(StageStatus.InvalidManifest, "Unknown update package kind: " + manifest.Kind);

            var version = AppUpdateHelper.NormalizeVersion(manifest.Version);
            if (!AppUpdateHelper.IsValidVersion(version))
                return Fail(StageStatus.InvalidManifest, "Invalid version in manifest.");

            if (manifest.Files == null || manifest.Files.Count == 0
                || manifest.Files.Count > MaximumArchiveEntries)
                return Fail(StageStatus.InvalidManifest, "Update manifest contains no files.");

            if (string.IsNullOrWhiteSpace(manifest.RuntimeFramework)
                || !string.Equals(manifest.RuntimeFramework.Trim(), currentRuntimeFramework,
                    StringComparison.OrdinalIgnoreCase))
            {
                return Fail(
                    StageStatus.IncompatibleRuntime,
                    $"Patch requires runtime {manifest.RuntimeFramework}, current is {currentRuntimeFramework}.");
            }

            // 清单文件：路径规范化、扩展名白名单、非数据文件、不重复、哈希与大小必填。
            var manifestPaths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var fileEntry in manifest.Files)
            {
                if (fileEntry == null || !TryNormalizeRelativePath(fileEntry.Path, out var safeRel))
                    return Fail(StageStatus.InvalidManifest, "Invalid file path in manifest: " + fileEntry?.Path);
                if (!IsAllowedPayloadPath(safeRel))
                    return Fail(StageStatus.InvalidManifest, "File not allowed in update package: " + safeRel);
                if (!manifestPaths.TryAdd(safeRel, safeRel))
                    return Fail(StageStatus.InvalidManifest, "Duplicate file in manifest: " + safeRel);
                if (fileEntry.Size <= 0 || fileEntry.Size > MaximumEntryBytes)
                    return Fail(StageStatus.InvalidManifest, "Invalid file size in manifest: " + safeRel);
                if (!AppUpdateHelper.TryNormalizeSha256Digest(fileEntry.Sha256, out _)
                    || fileEntry.Sha256.Contains(':'))
                    return Fail(StageStatus.InvalidManifest, "Missing or invalid SHA-256 in manifest: " + safeRel);
            }

            // 入口 exe 必须在清单内且为 .exe，脚本只启动清单内已校验的程序。
            var entryExeRaw = string.IsNullOrWhiteSpace(manifest.EntryExecutable)
                ? DefaultEntryExecutable
                : manifest.EntryExecutable;
            if (!TryNormalizeRelativePath(entryExeRaw, out var entryExeNormalized)
                || !entryExeNormalized.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                || !manifestPaths.TryGetValue(entryExeNormalized, out var safeExe))
                return Fail(StageStatus.InvalidManifest,
                    "entryExecutable must be an .exe listed in the manifest.");

            // 包内文件与清单严格对应：清单外文件一律拒绝（manifest 本身除外）。
            foreach (var payloadFile in payloadFiles)
            {
                if (payloadFile.Equals(ManifestFileName, StringComparison.OrdinalIgnoreCase)) continue;
                if (!manifestPaths.ContainsKey(payloadFile))
                    return Fail(StageStatus.InvalidManifest,
                        "Archive contains file not listed in manifest: " + payloadFile);
            }

            // removeFiles：只许清单声明的相对路径、程序文件类扩展名，
            // 不得删数据文件/关键程序文件，也不得与清单文件矛盾。
            var safeRemoves = new List<string>();
            if (manifest.RemoveFiles != null)
            {
                var seenRemoves = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var rf in manifest.RemoveFiles)
                {
                    if (!TryNormalizeRelativePath(rf, out var safeRemove)
                        || !IsAllowedRemovePath(safeRemove)
                        || manifestPaths.ContainsKey(safeRemove)
                        || !seenRemoves.Add(safeRemove))
                        return Fail(StageStatus.InvalidManifest, "Invalid removeFiles entry: " + rf);
                    safeRemoves.Add(safeRemove);
                }
            }

            foreach (var fileEntry in manifest.Files)
            {
                TryNormalizeRelativePath(fileEntry.Path, out var safeRel);
                var diskPath = Path.Combine(payloadDir,
                    safeRel.Replace('/', Path.DirectorySeparatorChar));
                if (!File.Exists(diskPath))
                    return Fail(StageStatus.IntegrityCheckFailed, "Missing file in patch: " + safeRel);

                var info = new FileInfo(diskPath);
                if (info.Length != fileEntry.Size)
                    return Fail(StageStatus.IntegrityCheckFailed, $"File size mismatch for {safeRel}.");

                var actualHash = ComputeFileSha256Hex(diskPath);
                if (!string.Equals(actualHash, fileEntry.Sha256.Trim(), StringComparison.OrdinalIgnoreCase))
                    return Fail(StageStatus.IntegrityCheckFailed, $"SHA-256 mismatch for {safeRel}.");
            }

            var allowedFiles = manifest.Files
                .Select(f => { TryNormalizeRelativePath(f.Path, out var rel); return rel; })
                .ToList();
            return new StagedUpdateResult(
                StageStatus.Ok,
                "",
                payloadDir,
                isPatch,
                version,
                safeExe,
                manifest.Files.Count,
                safeRemoves,
                allowedFiles);
        }

        // 无 manifest 的传统完整包：靠 GitHub digest 验真，文件仍须过扩展名/数据文件白名单，
        // 且必须包含入口 exe 与主 dll；脚本只复制这里校验过的清单。
        var exePath = Path.Combine(payloadDir, DefaultEntryExecutable);
        var dllPath = Path.Combine(payloadDir, "MuseLauncher.dll");
        if (!File.Exists(exePath) || !File.Exists(dllPath))
            return Fail(StageStatus.MissingEntryExecutable, "Update archive does not contain MuseLauncher.exe / MuseLauncher.dll.");

        foreach (var payloadFile in payloadFiles)
        {
            if (!TryNormalizeRelativePath(payloadFile, out var safeRel)
                || !IsAllowedPayloadPath(safeRel))
                return Fail(StageStatus.InvalidArchive,
                    "Full package contains disallowed file: " + payloadFile);
        }

        return new StagedUpdateResult(
            StageStatus.Ok,
            "",
            payloadDir,
            IsPatch: false,
            Version: "",
            EntryExecutable: DefaultEntryExecutable,
            FileCount: payloadFiles.Count,
            RemoveFiles: Array.Empty<string>(),
            AllowedFiles: payloadFiles);
    }

    private static string ResolvePayloadRoot(string stagingDir)
    {
        if (File.Exists(Path.Combine(stagingDir, ManifestFileName)) ||
            File.Exists(Path.Combine(stagingDir, DefaultEntryExecutable)))
            return stagingDir;

        var topFiles = Directory.GetFiles(stagingDir);
        var topDirs = Directory.GetDirectories(stagingDir);
        if (topFiles.Length == 0 && topDirs.Length == 1)
            return topDirs[0];

        return stagingDir;
    }

    /// <summary>
    /// 生成 Windows PowerShell 升级脚本：等待主进程退出 → 备份旧文件 → 只复制 allowedFiles
    /// 清单内文件（带锁重试）→ 删除校验过的 removeFiles → 失败自动回滚 → 重启应用并清理临时目录。
    /// allowedFiles 为空、入口 exe 不在清单内或清单含数据文件时抛错，绝不生成任意复制脚本。
    /// </summary>
    public static string BuildWindowsUpdaterScript(
        int targetPid,
        string installDir,
        string payloadDir,
        string stagingDir,
        string backupDir,
        string entryExecutable,
        string errorLogPath,
        IReadOnlyList<string>? removeFiles = null,
        IReadOnlyList<string>? allowedFiles = null)
    {
        if (allowedFiles == null || allowedFiles.Count == 0)
            throw new ArgumentException("allowedFiles must list the verified files to copy.", nameof(allowedFiles));
        var allowedSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var allowedList = new StringBuilder();
        foreach (var file in allowedFiles)
        {
            if (!TryNormalizeRelativePath(file, out var safe) || !IsAllowedPayloadPath(safe))
                throw new ArgumentException("allowedFiles contains a disallowed path: " + file, nameof(allowedFiles));
            if (!allowedSet.Add(safe)) continue;
            allowedList.Append("    '").Append(EscapePs(safe.Replace('/', '\\'))).AppendLine("'");
        }
        if (!TryNormalizeRelativePath(entryExecutable, out var safeEntry)
            || !safeEntry.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            || !allowedSet.Contains(safeEntry))
            throw new ArgumentException(
                "entryExecutable must be an .exe listed in allowedFiles.", nameof(entryExecutable));

        var removeList = new StringBuilder();
        if (removeFiles != null && removeFiles.Count > 0)
        {
            foreach (var rf in removeFiles)
            {
                if (!TryNormalizeRelativePath(rf, out var safe)
                    || !IsAllowedRemovePath(safe)
                    || allowedSet.Contains(safe)) continue;
                removeList.Append("    '").Append(EscapePs(safe.Replace('/', '\\'))).AppendLine("'");
            }
        }

        var sb = new StringBuilder();
        sb.AppendLine("$ErrorActionPreference = 'Stop'");
        sb.AppendLine($"$TargetPid = {targetPid}");
        sb.AppendLine($"$InstallDir = '{EscapePs(installDir.TrimEnd('\\', '/'))}'");
        sb.AppendLine($"$PayloadDir = '{EscapePs(payloadDir.TrimEnd('\\', '/'))}'");
        sb.AppendLine($"$StagingDir = '{EscapePs(stagingDir.TrimEnd('\\', '/'))}'");
        sb.AppendLine($"$BackupDir = '{EscapePs(backupDir.TrimEnd('\\', '/'))}'");
        sb.AppendLine($"$EntryExe = '{EscapePs(safeEntry.Replace('/', '\\'))}'");
        sb.AppendLine($"$ErrorLog = '{EscapePs(errorLogPath)}'");
        sb.AppendLine($"$ManifestName = '{ManifestFileName}'");
        sb.AppendLine("$RemoveFiles = @(");
        if (removeList.Length > 0) sb.Append(removeList);
        sb.AppendLine(")");
        sb.AppendLine("$AllowedFiles = @(");
        sb.Append(allowedList);
        sb.AppendLine(")");
        sb.AppendLine();
        sb.AppendLine("# 1. Wait for current MuseLauncher process to exit cleanly");
        sb.AppendLine("$deadline = (Get-Date).AddSeconds(30)");
        sb.AppendLine("while ((Get-Date) -lt $deadline) {");
        sb.AppendLine("    $proc = Get-Process -Id $TargetPid -ErrorAction SilentlyContinue");
        sb.AppendLine("    if (-not $proc) { break }");
        sb.AppendLine("    Start-Sleep -Milliseconds 250");
        sb.AppendLine("}");
        sb.AppendLine("Start-Sleep -Milliseconds 400");
        sb.AppendLine();
        sb.AppendLine("$backedUp = New-Object System.Collections.Generic.List[string]");
        sb.AppendLine("$addedFiles = New-Object System.Collections.Generic.List[string]");
        sb.AppendLine();
        sb.AppendLine("function Copy-WithRetry([string]$Src, [string]$Dst) {");
        sb.AppendLine("    $dstDir = Split-Path -Parent $Dst");
        sb.AppendLine("    if ($dstDir -and -not (Test-Path -LiteralPath $dstDir)) {");
        sb.AppendLine("        New-Item -ItemType Directory -Path $dstDir -Force | Out-Null");
        sb.AppendLine("    }");
        sb.AppendLine("    for ($i = 0; $i -lt 12; $i++) {");
        sb.AppendLine("        try {");
        sb.AppendLine("            Copy-Item -LiteralPath $Src -Destination $Dst -Force");
        sb.AppendLine("            return");
        sb.AppendLine("        } catch {");
        sb.AppendLine("            if ($i -eq 11) { throw }");
        sb.AppendLine("            Start-Sleep -Milliseconds 350");
        sb.AppendLine("        }");
        sb.AppendLine("    }");
        sb.AppendLine("}");
        sb.AppendLine();
        sb.AppendLine("try {");
        sb.AppendLine("    New-Item -ItemType Directory -Path $BackupDir -Force | Out-Null");
        sb.AppendLine("    # Copy only the verified manifest files, never arbitrary payload files.");
        sb.AppendLine("    foreach ($rel in $AllowedFiles) {");
        sb.AppendLine("        if ($rel -ieq $ManifestName) { continue }");
        sb.AppendLine("        $srcPath = Join-Path $PayloadDir $rel");
        sb.AppendLine("        if (-not (Test-Path -LiteralPath $srcPath)) { throw \"Missing payload file: $rel\" }");
        sb.AppendLine("        $targetPath = Join-Path $InstallDir $rel");
        sb.AppendLine("        if (Test-Path -LiteralPath $targetPath) {");
        sb.AppendLine("            $bakPath = Join-Path $BackupDir $rel");
        sb.AppendLine("            Copy-WithRetry -Src $targetPath -Dst $bakPath");
        sb.AppendLine("            $backedUp.Add($rel)");
        sb.AppendLine("        } else {");
        sb.AppendLine("            $addedFiles.Add($rel)");
        sb.AppendLine("        }");
        sb.AppendLine("        Copy-WithRetry -Src $srcPath -Dst $targetPath");
        sb.AppendLine("    }");
        sb.AppendLine("    foreach ($rel in $RemoveFiles) {");
        sb.AppendLine("        $targetPath = Join-Path $InstallDir $rel");
        sb.AppendLine("        if (Test-Path -LiteralPath $targetPath) {");
        sb.AppendLine("            if (-not $backedUp.Contains($rel)) {");
        sb.AppendLine("                $bakPath = Join-Path $BackupDir $rel");
        sb.AppendLine("                Copy-WithRetry -Src $targetPath -Dst $bakPath");
        sb.AppendLine("                $backedUp.Add($rel)");
        sb.AppendLine("            }");
        sb.AppendLine("            Remove-Item -LiteralPath $targetPath -Force");
        sb.AppendLine("        }");
        sb.AppendLine("    }");
        sb.AppendLine("    Remove-Item -LiteralPath $BackupDir -Recurse -Force -ErrorAction SilentlyContinue");
        sb.AppendLine("    Remove-Item -LiteralPath $StagingDir -Recurse -Force -ErrorAction SilentlyContinue");
        sb.AppendLine("} catch {");
        sb.AppendLine("    $errText = \"[$(Get-Date -Format 's')] Update failed: $($_.Exception.Message)\"");
        sb.AppendLine("    try { Add-Content -LiteralPath $ErrorLog -Value $errText -Encoding UTF8 } catch {}");
        sb.AppendLine("    # Roll back overwritten/removed files and remove newly added files");
        sb.AppendLine("    foreach ($rel in $backedUp) {");
        sb.AppendLine("        try {");
        sb.AppendLine("            $bakPath = Join-Path $BackupDir $rel");
        sb.AppendLine("            $targetPath = Join-Path $InstallDir $rel");
        sb.AppendLine("            if (Test-Path -LiteralPath $bakPath) { Copy-WithRetry -Src $bakPath -Dst $targetPath }");
        sb.AppendLine("        } catch {}");
        sb.AppendLine("    }");
        sb.AppendLine("    foreach ($rel in $addedFiles) {");
        sb.AppendLine("        try {");
        sb.AppendLine("            $targetPath = Join-Path $InstallDir $rel");
        sb.AppendLine("            if (Test-Path -LiteralPath $targetPath) { Remove-Item -LiteralPath $targetPath -Force }");
        sb.AppendLine("        } catch {}");
        sb.AppendLine("    }");
        sb.AppendLine("}");
        sb.AppendLine();
        sb.AppendLine("# 2. Relaunch MuseLauncher");
        sb.AppendLine("$launchPath = Join-Path $InstallDir $EntryExe");
        sb.AppendLine("if (Test-Path -LiteralPath $launchPath) {");
        sb.AppendLine("    Start-Process -FilePath $launchPath -WorkingDirectory $InstallDir");
        sb.AppendLine("}");
        sb.AppendLine("# 3. Self-delete updater script");
        sb.AppendLine("try { Remove-Item -LiteralPath $PSCommandPath -Force -ErrorAction SilentlyContinue } catch {}");
        return sb.ToString();
    }

    private static string EscapePs(string value) => value.Replace("'", "''");

    private static StagedUpdateResult Fail(StageStatus status, string message)
        => new(status, message, "", false, "", DefaultEntryExecutable, 0, Array.Empty<string>());
}
