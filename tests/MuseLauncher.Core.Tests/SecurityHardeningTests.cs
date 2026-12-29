using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using MuseLauncher.Core;
using Xunit;

namespace MuseLauncher.Core.Tests;

/// <summary>2026-12-29 安全批回归：头像扩展名穿越、更新 digest/清单、资产降级防护。</summary>
public sealed class SecurityHardeningTests : IDisposable
{
    private readonly string tempRoot;

    public SecurityHardeningTests()
    {
        tempRoot = Path.Combine(Path.GetTempPath(), "muse-security-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); } catch { }
    }

    private static string DigestOf(string zipPath)
        => "sha256:" + UpdatePackageHelper.ComputeFileSha256Hex(zipPath);

    private static string Sha256Hex(string content)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content))).ToLowerInvariant();

    // ---------- 头像扩展名穿越 ----------

    [Theory]
    [InlineData("/../../evil.bat")]
    [InlineData("../../../evil.exe")]
    [InlineData(".bat")]
    [InlineData(".png/../../evil.bat")]
    [InlineData("")]
    [InlineData(".jfif")]
    public void ConfigImport_TraversalAvatarExtension_Rejected(string extension)
    {
        var image = Convert.ToBase64String(Encoding.UTF8.GetBytes("GIF89a-fake"));
        var json = "{\"version\":1,\"accounts\":[{\"name\":\"A\",\"avatarImageBase64\":\""
            + image + "\",\"avatarExtension\":\"" + extension + "\"}]}";
        Assert.Throws<InvalidDataException>(() => AccountConfigTransfer.ParseJson(json));
    }

    [Theory]
    [InlineData(".png", ".png")]
    [InlineData(".JPG", ".jpg")]
    [InlineData(".jpeg", ".jpeg")]
    [InlineData(".webp", ".webp")]
    public void ConfigImport_AllowedAvatarExtension_Normalized(string extension, string expected)
    {
        var image = Convert.ToBase64String(Encoding.UTF8.GetBytes("fake-image"));
        var json = "{\"version\":1,\"accounts\":[{\"name\":\"A\",\"avatarImageBase64\":\""
            + image + "\",\"avatarExtension\":\"" + extension + "\"}]}";
        var parsed = AccountConfigTransfer.ParseJson(json);
        Assert.Equal(expected, parsed.Accounts[0].AvatarExtension);
    }

    [Fact]
    public void ResolvePathWithinDirectory_RejectsEscape()
    {
        var dir = Path.Combine(tempRoot, "avatars");
        Assert.Equal(Path.GetFullPath(Path.Combine(dir, "1-abc.png")),
            AccountConfigTransfer.ResolvePathWithinDirectory(dir, "1-abc.png"));
        Assert.Throws<InvalidDataException>(
            () => AccountConfigTransfer.ResolvePathWithinDirectory(dir, "../evil.bat"));
        Assert.Throws<InvalidDataException>(
            () => AccountConfigTransfer.ResolvePathWithinDirectory(dir, @"sub\evil.bat"));
        Assert.Throws<InvalidDataException>(
            () => AccountConfigTransfer.ResolvePathWithinDirectory(dir, ".."));
        Assert.Throws<InvalidDataException>(
            () => AccountConfigTransfer.ResolvePathWithinDirectory(dir, "C:\\evil.bat"));
    }

    [Fact]
    public void BuildConfigBundle_BadAvatarExtension_Throws()
    {
        var account = new Account(1, "A") { AvatarImage = "x.bat" };
        Assert.Throws<InvalidDataException>(() => AccountConfigTransfer.BuildConfigBundle(
            new[] { account }, null, _ => (new byte[] { 1, 2, 3 }, "/../../evil.bat")));
    }

    // ---------- 资产选择：digest / 大小 / 旧版降级 ----------

    private static string ReleaseJson(string assets)
        => "{\"tag_name\":\"v2.0.7\",\"name\":\"v2.0.7\",\"body\":\"\",\"html_url\":\"https://example.com\","
            + "\"assets\":[" + assets + "]}";

    private static string AssetJson(string name, long size, string? digest)
        => "{\"name\":\"" + name + "\",\"browser_download_url\":\"https://example.com/" + name
            + "\",\"size\":" + size
            + (digest == null ? "" : ",\"digest\":\"" + digest + "\"") + "}";

    private const string GoodDigest =
        "sha256:cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc";

    [Fact]
    public void ParseRelease_OldVersionPatch_NotSelected()
    {
        // 旧版 patch 即使排在前面、带 digest，也不能被选（防降级）。
        var info = AppUpdateHelper.ParseReleaseJson(ReleaseJson(
            AssetJson("MuseLauncher-win-x64-v2.0.4-patch.zip", 1000, GoodDigest) + ","
            + AssetJson("MuseLauncher-win-x64-v2.0.7-patch.zip", 1000, GoodDigest)));
        var selected = info!.SelectPreferredAsset();
        Assert.NotNull(selected);
        Assert.Equal("MuseLauncher-win-x64-v2.0.7-patch.zip", selected!.Name);
    }

    [Fact]
    public void ParseRelease_MissingDigest_NotDownloadable()
    {
        var info = AppUpdateHelper.ParseReleaseJson(ReleaseJson(
            AssetJson("MuseLauncher-win-x64-v2.0.7-patch.zip", 1000, null) + ","
            + AssetJson("MuseLauncher-win-x64-v2.0.7.zip", 1000, null)));
        Assert.True(info!.HasPatchAsset);
        Assert.Null(info.SelectPreferredAsset());
        Assert.False(info.HasDownloadableAsset);
    }

    [Fact]
    public void ParseRelease_PatchMissingDigest_FallsBackToFullWithDigest()
    {
        var info = AppUpdateHelper.ParseReleaseJson(ReleaseJson(
            AssetJson("MuseLauncher-win-x64-v2.0.7-patch.zip", 1000, null) + ","
            + AssetJson("MuseLauncher-win-x64-v2.0.7.zip", 1000, GoodDigest)));
        var selected = info!.SelectPreferredAsset();
        Assert.NotNull(selected);
        Assert.False(selected!.IsPatch);
    }

    [Fact]
    public void ParseRelease_OversizedAsset_NotDownloadable()
    {
        var info = AppUpdateHelper.ParseReleaseJson(ReleaseJson(
            AssetJson("MuseLauncher-win-x64-v2.0.7-patch.zip",
                AppUpdateHelper.MaximumPatchAssetBytes + 1, GoodDigest)));
        Assert.Null(info!.SelectPreferredAsset());
    }

    [Theory]
    [InlineData("sha256:cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc", true)]
    [InlineData("cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc", true)]
    [InlineData("sha256:xyz", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void TryNormalizeSha256Digest_Formats(string? raw, bool expected)
        => Assert.Equal(expected, AppUpdateHelper.TryNormalizeSha256Digest(raw, out _));

    // ---------- 更新包校验 ----------

    private string MakePatchZip(
        string name,
        IReadOnlyDictionary<string, string> files,
        string entryExecutable = "MuseLauncher.exe",
        IReadOnlyList<string>? removeFiles = null,
        IReadOnlyDictionary<string, string>? extraZipFiles = null,
        string version = "2.0.7")
    {
        var zipPath = Path.Combine(tempRoot, name);
        var manifest = new UpdatePackageHelper.UpdateManifest(
            SchemaVersion: 1,
            Kind: "patch",
            Version: version,
            RuntimeFramework: "net8.0",
            EntryExecutable: entryExecutable,
            Files: files.Select(f => new UpdatePackageHelper.UpdateFileEntry(
                f.Key, Sha256Hex(f.Value), Encoding.UTF8.GetByteCount(f.Value))).ToList(),
            RemoveFiles: removeFiles);
        using var archive = ZipFile.Open(zipPath, ZipArchiveMode.Create);
        foreach (var (path, content) in files)
        {
            using var writer = new StreamWriter(archive.CreateEntry(path).Open(), new UTF8Encoding(false));
            writer.Write(content);
        }
        if (extraZipFiles != null)
        {
            foreach (var (path, content) in extraZipFiles)
            {
                using var writer = new StreamWriter(archive.CreateEntry(path).Open(), new UTF8Encoding(false));
                writer.Write(content);
            }
        }
        using (var writer = new StreamWriter(
            archive.CreateEntry(UpdatePackageHelper.ManifestFileName).Open(), new UTF8Encoding(false)))
        {
            writer.Write(UpdatePackageHelper.SerializeManifest(manifest));
        }
        return zipPath;
    }

    private static readonly Dictionary<string, string> PatchFiles = new()
    {
        ["MuseLauncher.exe"] = "exe-v207",
        ["MuseLauncher.dll"] = "dll-v207",
    };

    [Fact]
    public void Verify_MissingOrWrongDigest_Rejected()
    {
        var zip = MakePatchZip("patch-digest.zip", PatchFiles);
        var missing = UpdatePackageHelper.VerifyAndStagePackage(
            zip, Path.Combine(tempRoot, "stage-nodigest"), expectedAssetDigest: null);
        Assert.Equal(UpdatePackageHelper.StageStatus.IntegrityCheckFailed, missing.Status);

        var wrong = UpdatePackageHelper.VerifyAndStagePackage(
            zip, Path.Combine(tempRoot, "stage-wrongdigest"),
            "sha256:0000000000000000000000000000000000000000000000000000000000000000");
        Assert.Equal(UpdatePackageHelper.StageStatus.IntegrityCheckFailed, wrong.Status);

        var ok = UpdatePackageHelper.VerifyAndStagePackage(
            zip, Path.Combine(tempRoot, "stage-okdigest"), DigestOf(zip));
        Assert.Equal(UpdatePackageHelper.StageStatus.Ok, ok.Status);
        Assert.Equal(new[] { "MuseLauncher.exe", "MuseLauncher.dll" }, ok.AllowedCopyFiles);
    }

    [Fact]
    public void Verify_FileOutsideManifest_Rejected()
    {
        var zip = MakePatchZip("patch-extra.zip", PatchFiles,
            extraZipFiles: new Dictionary<string, string> { ["evil.dll"] = "evil" });
        var result = UpdatePackageHelper.VerifyAndStagePackage(
            zip, Path.Combine(tempRoot, "stage-extra"), DigestOf(zip));
        Assert.Equal(UpdatePackageHelper.StageStatus.InvalidManifest, result.Status);
    }

    [Fact]
    public void Verify_DataFileInManifest_Rejected()
    {
        var files = new Dictionary<string, string>(PatchFiles) { ["accounts.json"] = "{}" };
        var zip = MakePatchZip("patch-data.zip", files);
        var result = UpdatePackageHelper.VerifyAndStagePackage(
            zip, Path.Combine(tempRoot, "stage-data"), DigestOf(zip));
        Assert.Equal(UpdatePackageHelper.StageStatus.InvalidManifest, result.Status);
    }

    [Theory]
    [InlineData("accounts.json")]
    [InlineData("backups/config-backup.json")]
    [InlineData("MuseLauncher.exe")]
    [InlineData("../outside.dll")]
    [InlineData("evil.bat")]
    [InlineData("MuseLauncher.dll")] // 与清单文件矛盾
    public void Verify_DangerousRemoveFiles_Rejected(string removeFile)
    {
        var zip = MakePatchZip("patch-remove.zip", PatchFiles, removeFiles: new[] { removeFile });
        var result = UpdatePackageHelper.VerifyAndStagePackage(
            zip, Path.Combine(tempRoot, "stage-remove"), DigestOf(zip));
        Assert.Equal(UpdatePackageHelper.StageStatus.InvalidManifest, result.Status);
    }

    [Fact]
    public void Verify_SafeRemoveFile_Allowed()
    {
        var zip = MakePatchZip("patch-remove-ok.zip", PatchFiles, removeFiles: new[] { "obsolete.dll" });
        var result = UpdatePackageHelper.VerifyAndStagePackage(
            zip, Path.Combine(tempRoot, "stage-remove-ok"), DigestOf(zip));
        Assert.Equal(UpdatePackageHelper.StageStatus.Ok, result.Status);
        Assert.Equal(new[] { "obsolete.dll" }, result.RemoveFiles);
    }

    [Theory]
    [InlineData("evil.exe")]        // 不在清单内
    [InlineData("MuseLauncher.dll")] // 清单内但不是 exe
    [InlineData("../evil.exe")]
    public void Verify_EntryExecutableOutsideManifest_Rejected(string entry)
    {
        var zip = MakePatchZip("patch-entry.zip", PatchFiles, entryExecutable: entry);
        var result = UpdatePackageHelper.VerifyAndStagePackage(
            zip, Path.Combine(tempRoot, "stage-entry"), DigestOf(zip));
        Assert.Equal(UpdatePackageHelper.StageStatus.InvalidManifest, result.Status);
    }

    [Fact]
    public void Verify_TooManyEntries_Rejected()
    {
        var zipPath = Path.Combine(tempRoot, "many.zip");
        using (var archive = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            for (var i = 0; i <= UpdatePackageHelper.MaximumArchiveEntries; i++)
            {
                using var writer = new StreamWriter(archive.CreateEntry($"f{i}.dll").Open());
                writer.Write("x");
            }
        }
        var result = UpdatePackageHelper.VerifyAndStagePackage(
            zipPath, Path.Combine(tempRoot, "stage-many"), DigestOf(zipPath));
        Assert.Equal(UpdatePackageHelper.StageStatus.InvalidArchive, result.Status);
    }

    [Fact]
    public void Verify_LegacyFullZipWithDataFile_Rejected()
    {
        var zipPath = Path.Combine(tempRoot, "full-data.zip");
        using (var archive = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            foreach (var (path, content) in new[]
            {
                ("MuseLauncher.exe", "exe"), ("MuseLauncher.dll", "dll"),
                ("backups/config.json", "{}"),
            })
            {
                using var writer = new StreamWriter(archive.CreateEntry(path).Open());
                writer.Write(content);
            }
        }
        var result = UpdatePackageHelper.VerifyAndStagePackage(
            zipPath, Path.Combine(tempRoot, "stage-full-data"), DigestOf(zipPath));
        Assert.Equal(UpdatePackageHelper.StageStatus.InvalidArchive, result.Status);
    }

    [Fact]
    public void BuildScript_WithoutAllowedFiles_Throws()
    {
        Assert.Throws<ArgumentException>(() => UpdatePackageHelper.BuildWindowsUpdaterScript(
            1, @"C:\App", @"C:\Temp\payload", @"C:\Temp\stage", @"C:\Temp\backup",
            "MuseLauncher.exe", @"C:\Temp\err.log"));
    }

    [Theory]
    [InlineData("accounts.json", true)]
    [InlineData("backups/a.json", true)]
    [InlineData("Avatars/a.png", true)]
    [InlineData("x.musecred", true)]
    [InlineData("MuseLauncher.dll", false)]
    [InlineData("runtimes/win-x64/native/e_sqlite3.dll", false)]
    public void IsProtectedDataPath_Cases(string path, bool expected)
        => Assert.Equal(expected, UpdatePackageHelper.IsProtectedDataPath(path));
}
