using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;
using MuseLauncher.Core;

namespace MuseLauncher;

/// <summary>
/// 对接 GitHub Releases 的更新检查与下载服务：
/// 自动复用当前账号代理（经 LoopbackProxyBridge），代理不可用时自动回退直连。
/// </summary>
public static class UpdateService
{
    private static readonly TimeSpan CheckTimeout = TimeSpan.FromSeconds(12);
    private static readonly TimeSpan DownloadTimeout = TimeSpan.FromMinutes(10);

    public static string UpdatesRootDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "MuseLauncher",
        "Updates");

    public static string ErrorLogPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "MuseLauncher",
        "update-error.log");

    public static string CurrentVersion
    {
        get
        {
            var info = Assembly.GetExecutingAssembly()
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            if (!string.IsNullOrWhiteSpace(info))
            {
                var plus = info.IndexOf('+');
                return plus >= 0 ? info[..plus] : info;
            }
            return Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "1.0.4";
        }
    }

    public static async Task<AppUpdateHelper.ReleaseInfo?> FetchLatestReleaseAsync(
        string? accountProxy, CancellationToken cancellationToken, bool forceProxy = false)
    {
        ProxyConfiguration? proxy = null;
        try { proxy = ProxyConfiguration.Parse(accountProxy); } catch { }

        if (proxy != null)
        {
            try
            {
                return await FetchWithProxyAsync(proxy, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // ForceProxy 账号不回退直连，避免暴露真实 IP。
                if (forceProxy) throw;
                Log.I("Update", "proxy check failed, fallback direct: " + ex.GetType().Name);
            }
        }
        else if (forceProxy)
        {
            throw new InvalidOperationException("ForceProxy is on but no usable proxy is configured.");
        }
        return await FetchDirectAsync(cancellationToken);
    }

    public static Task<string> DownloadAssetAsync(
        AppUpdateHelper.ReleaseInfo release,
        string destinationDirectory,
        string? accountProxy,
        IProgress<(long Downloaded, long Total)> progress,
        CancellationToken cancellationToken,
        bool forceProxy = false)
    {
        var asset = release.SelectPreferredAsset(preferPatch: true)
            ?? throw new InvalidOperationException(Strings.UpdateNoWindowsAsset);
        return DownloadPackageAsync(asset, release.TagName, destinationDirectory, accountProxy,
            progress, cancellationToken, forceProxy);
    }

    public static async Task<string> DownloadPackageAsync(
        AppUpdateHelper.UpdateAsset asset,
        string tagName,
        string destinationDirectory,
        string? accountProxy,
        IProgress<(long Downloaded, long Total)> progress,
        CancellationToken cancellationToken,
        bool forceProxy = false)
    {
        if (string.IsNullOrWhiteSpace(asset.Url) || !AppUpdateHelper.IsHttpsUrl(asset.Url))
            throw new InvalidOperationException(Strings.UpdateNoWindowsAsset);
        // digest 缺失/无效或大小超限一律拒绝下载，不降级为无校验下载。
        if (!AppUpdateHelper.TryNormalizeSha256Digest(asset.Digest, out var expectedHex))
            throw new InvalidOperationException(
                "更新包缺少 GitHub 摘要校验（digest），已拒绝下载。");
        if (asset.SizeBytes <= 0 || asset.SizeBytes > AppUpdateHelper.MaximumAssetBytes(asset.IsPatch))
            throw new InvalidOperationException("更新包大小异常，已拒绝下载。");

        Directory.CreateDirectory(destinationDirectory);
        // 落盘文件名只认与 tag 版本精确对应的期望名，其余用期望名，防路径穿越/降级命名。
        var version = AppUpdateHelper.NormalizeVersion(tagName);
        var safeName = AppUpdateHelper.IsValidVersion(version)
            ? AppUpdateHelper.ExpectedAssetName(version, asset.IsPatch)
            : asset.IsPatch ? "MuseLauncher-update-patch.zip" : "MuseLauncher-update.zip";
        var finalPath = AccountConfigTransfer.ResolvePathWithinDirectory(destinationDirectory, safeName);
        var tempPath = finalPath + ".downloading";

        ProxyConfiguration? proxy = null;
        try { proxy = ProxyConfiguration.Parse(accountProxy); } catch { }
        if (forceProxy && proxy == null)
            throw new InvalidOperationException("ForceProxy is on but no usable proxy is configured.");

        async Task<string> AttemptAsync(ProxyConfiguration? useProxy)
        {
            await DownloadCoreAsync(asset.Url, tempPath, useProxy, asset.SizeBytes,
                progress, cancellationToken);
            var info = new FileInfo(tempPath);
            if (info.Length != asset.SizeBytes)
                throw new InvalidDataException("更新包大小与 GitHub 记录不一致，已拒绝。");
            var actualHex = UpdatePackageHelper.ComputeFileSha256Hex(tempPath);
            if (!string.Equals(actualHex, expectedHex, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("更新包 SHA-256 与 GitHub digest 不一致，已拒绝。");
            File.Move(tempPath, finalPath, overwrite: true);
            return finalPath;
        }

        try
        {
            if (proxy != null)
            {
                try
                {
                    return await AttemptAsync(proxy);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    // ForceProxy 账号不回退直连，避免暴露真实 IP。
                    if (forceProxy) throw;
                    Log.I("Update", "proxy download failed, fallback direct: " + ex.GetType().Name);
                    TryDelete(tempPath);
                }
            }

            return await AttemptAsync(null);
        }
        catch
        {
            TryDelete(tempPath);
            throw;
        }
    }

    /// <summary>
    /// 启动后台热替换脚本：等待当前进程退出、备份旧文件、覆盖升级包并自动重启应用。
    /// 若安装目录无写入权限（如 Program Files），自动以管理员权限（UAC）拉起脚本。
    /// </summary>
    public static void LaunchUpdaterProcess(
        UpdatePackageHelper.StagedUpdateResult staged,
        string stagingDir)
    {
        var installDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (string.IsNullOrWhiteSpace(installDir) || !Directory.Exists(installDir))
            throw new InvalidOperationException("Cannot determine installation directory.");

        Directory.CreateDirectory(UpdatesRootDirectory);
        var id = Guid.NewGuid().ToString("N")[..10];
        var backupDir = Path.Combine(UpdatesRootDirectory, "backup-" + id);
        var scriptPath = Path.Combine(UpdatesRootDirectory, $"apply-update-{id}.ps1");

        var script = UpdatePackageHelper.BuildWindowsUpdaterScript(
            targetPid: Environment.ProcessId,
            installDir: installDir,
            payloadDir: staged.PayloadDir,
            stagingDir: stagingDir,
            backupDir: backupDir,
            entryExecutable: staged.EntryExecutable,
            errorLogPath: ErrorLogPath,
            removeFiles: staged.RemoveFiles,
            allowedFiles: staged.AllowedCopyFiles);

        // 使用带 UTF-8 BOM 写入，确保 Windows PowerShell 5.1 正确解析含中文的安装路径
        File.WriteAllText(scriptPath, script, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

        var args = $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{scriptPath}\"";
        var needsElevation = !IsDirectoryWritable(installDir);
        var psi = needsElevation
            ? new ProcessStartInfo("powershell.exe", args)
            {
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden,
            }
            : new ProcessStartInfo("powershell.exe", args)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
            };

        var proc = Process.Start(psi);
        if (proc == null)
            throw new InvalidOperationException("Failed to launch updater process.");
        Log.I("Update", $"updater launched (pid={proc.Id}, patch={staged.IsPatch}, files={staged.FileCount}, elevated={needsElevation})");
    }

    public static void CleanupOldUpdateArtifacts()
    {
        try
        {
            if (!Directory.Exists(UpdatesRootDirectory)) return;
            foreach (var dir in Directory.GetDirectories(UpdatesRootDirectory))
            {
                try { Directory.Delete(dir, recursive: true); } catch { }
            }
            foreach (var file in Directory.GetFiles(UpdatesRootDirectory))
            {
                try { File.Delete(file); } catch { }
            }
        }
        catch { }
    }

    private static bool IsDirectoryWritable(string dir)
    {
        var probe = Path.Combine(dir, $".muse-write-probe-{Guid.NewGuid():N}");
        try
        {
            File.WriteAllBytes(probe, Array.Empty<byte>());
            File.Delete(probe);
            return true;
        }
        catch
        {
            TryDelete(probe);
            return false;
        }
    }

    private static async Task<AppUpdateHelper.ReleaseInfo?> FetchWithProxyAsync(
        ProxyConfiguration proxy, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(CheckTimeout);
        await using var bridge = await LoopbackProxyBridge.StartAsync(proxy, timeout.Token);
        using var handler = new HttpClientHandler
        {
            UseProxy = true,
            Proxy = new WebProxy(bridge.Address)
            {
                Credentials = new NetworkCredential(bridge.Username, bridge.Password),
            },
        };
        using var client = CreateClient(handler, CheckTimeout);
        using var response = await client.GetAsync(AppUpdateHelper.ReleasesApiUrl, timeout.Token);
        response.EnsureSuccessStatusCode();
        var json = await response.Content.ReadAsStringAsync(timeout.Token);
        return AppUpdateHelper.ParseReleaseJson(json);
    }

    private static async Task<AppUpdateHelper.ReleaseInfo?> FetchDirectAsync(CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(CheckTimeout);
        using var handler = new HttpClientHandler();
        using var client = CreateClient(handler, CheckTimeout);
        using var response = await client.GetAsync(AppUpdateHelper.ReleasesApiUrl, timeout.Token);
        response.EnsureSuccessStatusCode();
        var json = await response.Content.ReadAsStringAsync(timeout.Token);
        return AppUpdateHelper.ParseReleaseJson(json);
    }

    private static async Task DownloadCoreAsync(
        string url,
        string tempPath,
        ProxyConfiguration? proxy,
        long expectedBytes,
        IProgress<(long Downloaded, long Total)> progress,
        CancellationToken cancellationToken)
    {
        LoopbackProxyBridge? bridge = null;
        try
        {
            using var handler = new HttpClientHandler { AllowAutoRedirect = true };
            if (proxy != null)
            {
                bridge = await LoopbackProxyBridge.StartAsync(proxy, cancellationToken);
                handler.UseProxy = true;
                handler.Proxy = new WebProxy(bridge.Address)
                {
                    Credentials = new NetworkCredential(bridge.Username, bridge.Password),
                };
            }
            using var client = CreateClient(handler, DownloadTimeout);
            using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            response.EnsureSuccessStatusCode();
            var total = response.Content.Headers.ContentLength ?? -1L;
            if (total >= 0 && total != expectedBytes)
                throw new InvalidDataException("更新包大小与 GitHub 记录不一致，已拒绝。");
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            await using var output = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true);

            var buffer = new byte[65536];
            long downloaded = 0;
            int read;
            while ((read = await stream.ReadAsync(buffer, cancellationToken)) > 0)
            {
                downloaded += read;
                if (downloaded > expectedBytes)
                    throw new InvalidDataException("更新包下载大小超过 GitHub 记录，已拒绝。");
                await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                progress.Report((downloaded, total > 0 ? total : expectedBytes));
            }
            if (downloaded != expectedBytes)
                throw new InvalidDataException("更新包下载不完整，已拒绝。");
        }
        finally
        {
            if (bridge != null) await bridge.DisposeAsync();
        }
    }

    private static HttpClient CreateClient(HttpClientHandler handler, TimeSpan timeout)
    {
        var client = new HttpClient(handler) { Timeout = timeout };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("MuseLauncher-Windows/" + CurrentVersion);
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return client;
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}
