using System.IO;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Media.Imaging;
using MuseLauncher.Core;

namespace MuseLauncher;

public partial class MainWindow
{
    private bool credentialTransferBusy;
    private readonly HashSet<AccountWebHost> credentialTransferFailures = new();
    private readonly HashSet<long> credentialTransferRebuildIds = new();
    private CredentialBundle? pendingImportBundle;
    private ConfigBundle? pendingImportConfig;

    private void OnCredentialsClick(object sender, RoutedEventArgs e)
    {
        if (closing || credentialTransferBusy || changingAccounts.Count > 0) return;
        var dialog = new CredentialsWindow(
            ExportAccountsAsync, LoadImportPreviewAsync, ImportAccountsAsync, store.All(), ThemePalette.For(isDarkTheme))
        {
            Owner = this,
        };
        dialog.ShowDialog();
    }

    private HashSet<long> BeginCredentialTransfer()
    {
        if (closing || credentialTransferBusy || changingAccounts.Count > 0)
            throw new InvalidOperationException(Strings.CredOpBusy);
        credentialTransferBusy = true;
        transition?.Cancel();
        editId = confirmDelId = -1;
        RenderAccounts();
        WebContainer.IsEnabled = false;
        var snapshot = sessions.Snapshot();
        foreach (var host in snapshot.Values) host.SetVisible(false);
        return snapshot.Keys.ToHashSet();
    }

    private async Task EndCredentialTransferAsync(IReadOnlySet<long> activeAccounts)
    {
        var current = store.GetCurrentId();
        var rebuildCurrent = false;
        var cleanupFailed = false;
        try
        {
            while (credentialTransferFailures.Count > 0)
            {
                var failed = credentialTransferFailures.ToArray();
                credentialTransferFailures.Clear();
                foreach (var host in failed)
                {
                    if (!sessions.IsRegistered(host.AccountId, host)) continue;
                    rebuildCurrent |= host.AccountId == current;
                    try { await sessions.InvalidateAsync(host.AccountId, host); }
                    catch (Exception) { cleanupFailed = true; }
                }
            }
        }
        finally
        {
            credentialTransferBusy = false;
            WebContainer.IsEnabled = true;
            RenderAccounts();
        }
        if (closing) return;
        if (cleanupFailed)
        {
            if (current > 0) viewState.SetError(current, viewState.Version, Strings.CredBrowserReleaseFailed);
            RefreshVisibleState();
            return;
        }
        if (current > 0 && activeAccounts.Contains(current)
            && (rebuildCurrent || credentialTransferRebuildIds.Contains(current) || !viewState.HasHost))
        {
            await SwitchTo(current, animate: false);
            return;
        }
        transition?.Dispose();
        transition = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        if (sessions.Current is { } active && sessions.IsCurrent(current, active)
            && viewState.AccountId == current && viewState.HasHost)
        {
            viewState.SetError(current, viewState.Version, active.Errored ? active.ErrorMessage : null);
            if (active.LoadStartAt != null)
                _ = HideSplashAfterDelayAsync(current, viewState.Version, SplashTimeoutMs);
            else if (active.Loaded || active.Errored)
                viewState.HideSplash(current, viewState.Version);
        }
        RefreshVisibleState();
    }

    internal Task<string> ExportCredentialsAsync(string path, string passphrase, IProgress<string> progress)
        => ExportAccountsAsync(new ExportRequest(
            path, passphrase, store.All().Select(a => a.Id).ToList(), false, false), progress);

    private GlobalSettingsSnapshot CurrentSettings() => new()
    {
        IsDarkTheme = isDarkTheme,
        Language = store.GetLanguage(),
        DownloadDirectory = store.GetDownloadDirectory(),
        SidebarBackground = sidebarBackgroundId == Appearance.ImageBackgroundId ? "" : sidebarBackgroundId,
    };

    private (byte[]? Image, string Extension) LoadAvatarBytes(Account account)
    {
        if (account.AvatarImage.Length == 0) return (null, "");
        var file = new FileInfo(account.AvatarImage);
        if (!file.Exists || file.Length > 5 * 1024 * 1024)
            throw new InvalidDataException(Strings.CredAvatarBad);
        var bytes = File.ReadAllBytes(file.FullName);
        ValidateAvatar(bytes);
        var extension = AccountConfigTransfer.NormalizeAvatarExtension(file.Extension);
        if (extension.Length == 0)
            throw new InvalidDataException(Strings.CredAvatarBad);
        return (bytes, extension);
    }

    internal async Task<string> ExportAccountsAsync(ExportRequest request, IProgress<string> progress)
    {
        var path = request.Path;
        var passphrase = request.Passphrase;
        if (request.ConfigOnly)
        {
            var selected = store.All().Where(a => request.AccountIds.Contains(a.Id)).ToList();
            if (selected.Count == 0) throw new InvalidDataException(Strings.CredNoAccounts);
            progress.Report(Strings.CredStatusCollecting);
            var config = AccountConfigTransfer.BuildConfigBundle(
                selected, request.IncludeSettings ? CurrentSettings() : null,
                request.IncludeAvatars ? LoadAvatarBytes : null);
            await Task.Run(() => WriteCredentialFile(path,
                System.Text.Encoding.UTF8.GetBytes(AccountConfigTransfer.ToJson(config))));
            return Strings.F(nameof(Strings.CredExportConfigDoneFmt), selected.Count);
        }
        var activeAccounts = BeginCredentialTransfer();
        var paused = new List<AccountWebHost>();
        try
        {
            foreach (var host in sessions.Snapshot().Values)
            {
                if (!await host.Core.TrySuspendAsync())
                    throw new InvalidDataException(Strings.CredPagePauseFailed);
                paused.Add(host);
            }
            var accounts = store.All().Where(a => request.AccountIds.Contains(a.Id)).ToList();
            if (accounts.Count == 0) throw new InvalidDataException(Strings.CredNoAccounts);
            if (accounts.Count > CredentialArchive.MaximumAccounts) throw new InvalidDataException(Strings.CredTooManyAccounts);
            var bundle = new CredentialBundle { Settings = request.IncludeSettings ? CurrentSettings() : null };
            var unavailable = new HashSet<string>(StringComparer.Ordinal);
            long avatarBytes = 0;
            for (var index = 0; index < accounts.Count; index++)
            {
                var account = accounts[index];
                progress.Report(Strings.F(nameof(Strings.CredCollectingAccountFmt), index + 1, accounts.Count));
                var item = new CredentialAccount
                {
                    Name = account.Name, Avatar = account.Avatar, Proxy = account.Proxy,
                    ForceProxy = account.ForceProxy, Color = account.Color, Role = account.Role,
                    Email = account.Email, EmailManual = account.EmailManual, Tags = new(account.Tags),
                    AvatarManual = account.AvatarManual && account.AvatarImage.Length > 0,
                    Pinned = account.Pinned,
                };
                if (request.IncludeAvatars && account.AvatarImage.Length > 0)
                {
                    var file = new FileInfo(account.AvatarImage);
                    if (!file.Exists || file.Length > 5 * 1024 * 1024)
                        throw new InvalidDataException(Strings.CredAvatarBad);
                    avatarBytes += file.Length;
                    if (avatarBytes > 24 * 1024 * 1024)
                        throw new InvalidDataException(Strings.CredAvatarTotalTooLarge);
                    item.AvatarExtension = AccountConfigTransfer.NormalizeAvatarExtension(file.Extension);
                    if (item.AvatarExtension.Length == 0)
                        throw new InvalidDataException(Strings.CredAvatarBad);
                    item.AvatarImage = await File.ReadAllBytesAsync(file.FullName);
                    ValidateAvatar(item.AvatarImage);
                }

                var profile = ProfilePath(account.Id);
                var active = sessions.Snapshot().TryGetValue(account.Id, out var host) && !host.IsDisposed;
                if (active)
                {
                    try
                    {
                        item.Cookies = await host!.ExportMuseCookiesAsync();
                        item.CookiesCaptured = true;
                    }
                    catch (Exception)
                    {
                        item.Cookies.Clear();
                        item.CookiesCaptured = false;
                        unavailable.Add(account.Name);
                    }
                    if (item.CookiesCaptured && !item.Cookies.Any(cookie => cookie.Name == AccountWebHost.AuthCookieName))
                        unavailable.Add(account.Name);
                }
                else if (PendingCredentials.Exists(profile))
                {
                    try
                    {
                        item.Cookies = PendingCredentials.Read(profile).Cookies;
                        item.CookiesCaptured = true;
                        if (!item.Cookies.Any(cookie => cookie.Name == AccountWebHost.AuthCookieName))
                            unavailable.Add(account.Name);
                    }
                    catch (Exception)
                    {
                        item.CookiesCaptured = false;
                        unavailable.Add(account.Name);
                    }
                }
                else if (Directory.Exists(profile))
                {
                    AccountWebHost? temporary = null;
                    try
                    {
                        temporary = await AccountWebHost.CreateAsync(account.Id,
                            new BrowserSessionConfiguration(account.Proxy, account.ForceProxy, profile),
                            control => WebContainer.Children.Add(control));
                        item.Cookies = await temporary.ExportMuseCookiesAsync();
                        item.CookiesCaptured = true;
                        if (!item.Cookies.Any(cookie => cookie.Name == AccountWebHost.AuthCookieName))
                            unavailable.Add(account.Name);
                    }
                    catch (Exception)
                    {
                        item.Cookies.Clear();
                        item.CookiesCaptured = false;
                        unavailable.Add(account.Name);
                    }
                    finally
                    {
                        if (temporary != null)
                        {
                            // A profile that cannot be released is unsafe to archive; abort.
                            await temporary.DisposeAsync();
                        }
                    }
                }
                else item.CookiesCaptured = true;
                bundle.Accounts.Add(item);
            }
            progress.Report(Strings.CredEncrypting);
            await Task.Run(() =>
            {
                var encrypted = CredentialArchive.Encrypt(bundle, passphrase);
                try { WriteCredentialFile(path, encrypted); }
                finally { CryptographicOperations.ZeroMemory(encrypted); }
            });
            var sep = Strings.IsChinese ? "、" : ", ";
            return Strings.F(nameof(Strings.CredExportDoneFmt), bundle.Accounts.Count) + (unavailable.Count == 0 ? ""
                : Strings.CredExportMissingCookies + string.Join(sep, unavailable));
        }
        finally
        {
            var resumeFailed = false;
            foreach (var host in paused)
            {
                try { if (!host.IsDisposed) host.Core.Resume(); }
                catch (Exception) { resumeFailed = true; }
            }
            await EndCredentialTransferAsync(activeAccounts);
            if (resumeFailed)
                throw new InvalidDataException(Strings.CredExportRestoreFailed);
        }
    }

    internal async Task<string> ImportCredentialsAsync(string path, string passphrase, IProgress<string> progress)
    {
        await LoadImportPreviewAsync(path, passphrase);
        var count = pendingImportBundle?.Accounts.Count ?? pendingImportConfig?.Accounts.Count ?? 0;
        return await ImportAccountsAsync(
            new ImportRequest(Enumerable.Range(0, count).ToList(), ImportConflictMode.Append, false),
            progress);
    }

    internal async Task<ImportPreview> LoadImportPreviewAsync(string path, string passphrase)
    {
        if (credentialTransferBusy || changingAccounts.Count > 0)
            throw new InvalidOperationException(Strings.CredOpBusy);
        pendingImportBundle = null;
        pendingImportConfig = null;
        var bytes = await Task.Run(() =>
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (file.Length > Math.Max(CredentialArchive.MaximumFileBytes, AccountConfigTransfer.MaximumFileBytes))
                throw new InvalidDataException(Strings.CredFileTooLarge);
            var data = new byte[checked((int)file.Length)];
            file.ReadExactly(data);
            return data;
        });
        try
        {
            var isConfig = AccountConfigTransfer.IsConfigJsonFile(path, bytes.AsSpan(0, Math.Min(bytes.Length, 64)));
            List<(string Name, string Role, bool HasLogin)> items;
            if (isConfig)
            {
                pendingImportConfig = AccountConfigTransfer.ParseJson(
                    System.Text.Encoding.UTF8.GetString(bytes));
                foreach (var item in pendingImportConfig.Accounts)
                    if (item.AvatarImageBase64 != null)
                        ValidateAvatar(Convert.FromBase64String(item.AvatarImageBase64));
                items = pendingImportConfig.Accounts
                    .Select(a => (a.Name, a.Role, false)).ToList();
            }
            else
            {
                pendingImportBundle = await Task.Run(() => CredentialArchive.Decrypt(bytes, passphrase));
                foreach (var item in pendingImportBundle.Accounts)
                    if (item.AvatarImage is { Length: > 0 }) ValidateAvatar(item.AvatarImage);
                items = pendingImportBundle.Accounts
                    .Select(a => (a.Name, a.Role ?? "", a.CookiesCaptured && a.Cookies.Count > 0)).ToList();
            }
            var plan = AccountConfigTransfer.PlanImport(
                store.All().Select(a => a.Name), items.Select(i => i.Name).ToList(),
                ImportConflictMode.Append);
            return new ImportPreview(
                Path.GetFileName(path),
                items.Select((item, i) => new ImportPreviewItem(
                    i, item.Name, item.Role, item.HasLogin, plan[i].HasConflict)).ToList(),
                isConfig);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    private string BackupCurrentConfig()
    {
        var dir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "backups");
        Directory.CreateDirectory(dir);
        var name = "config-backup-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".json";
        var config = AccountConfigTransfer.BuildConfigBundle(store.All(), CurrentSettings(), LoadAvatarBytes);
        WriteCredentialFile(Path.Combine(dir, name),
            System.Text.Encoding.UTF8.GetBytes(AccountConfigTransfer.ToJson(config)));
        return name;
    }

    private void ApplyImportedSettings(GlobalSettingsSnapshot? settings)
    {
        if (settings == null) return;
        store.SetDarkTheme(settings.IsDarkTheme);
        store.SetDownloadDirectory(settings.DownloadDirectory);
        if (Appearance.FindPreset(settings.SidebarBackground) != null)
        {
            sidebarBackgroundId = settings.SidebarBackground;
            try { store.SetSidebarBackground(sidebarBackgroundId); } catch (Exception) { }
        }
        isDarkTheme = settings.IsDarkTheme;
        palette = ThemePalette.For(isDarkTheme);
        ApplyThemeVisuals();
        if (!string.IsNullOrWhiteSpace(settings.Language))
            SetLanguage(settings.Language);
        RenderAccounts();
    }

    internal async Task<string> ImportAccountsAsync(ImportRequest request, IProgress<string> progress)
    {
        var incoming = new List<CredentialAccount>();
        GlobalSettingsSnapshot? settings = null;
        var isConfig = pendingImportConfig != null;
        if (pendingImportBundle != null)
        {
            incoming = pendingImportBundle.Accounts;
            settings = pendingImportBundle.Settings;
        }
        else if (pendingImportConfig != null)
        {
            settings = pendingImportConfig.Settings;
            incoming = pendingImportConfig.Accounts.Select(a => new CredentialAccount
            {
                Name = a.Name, Avatar = a.Avatar, Proxy = a.Proxy, ForceProxy = a.ForceProxy,
                Color = a.Color, Role = a.Role, Email = a.Email, EmailManual = a.EmailManual, Tags = new(a.Tags),
                AvatarManual = a.AvatarManual, Pinned = a.Pinned,
                AvatarImage = a.AvatarImageBase64 == null ? null : Convert.FromBase64String(a.AvatarImageBase64),
                AvatarExtension = a.AvatarExtension,
                CookiesCaptured = false,
            }).ToList();
        }
        else throw new InvalidDataException(Strings.CredErrNoPreview);

        var selected = request.Indexes.Where(i => i >= 0 && i < incoming.Count)
            .Distinct().OrderBy(i => i).ToList();
        if (selected.Count == 0) throw new InvalidDataException(Strings.CredErrNoSelection);
        var plan = AccountConfigTransfer.PlanImport(
            store.All().Select(a => a.Name),
            selected.Select(i => incoming[i].Name).ToList(), request.Mode);

        var activeAccounts = BeginCredentialTransfer();
        try
        {
            string? backupName = null;
            if (request.BackupBefore)
            {
                progress.Report(Strings.CredPreparing);
                backupName = BackupCurrentConfig();
            }
            var added = 0;
            var overwritten = 0;
            var skipped = 0;
            var needsLogin = new List<string>();
            var toAppend = new List<(CredentialAccount Item, int PlanIndex)>();
            for (var p = 0; p < plan.Count; p++)
            {
                var item = incoming[selected[p]];
                switch (plan[p].Action)
                {
                    case ImportItemAction.Skip:
                        skipped++;
                        break;
                    case ImportItemAction.Overwrite:
                        await OverwriteAccountAsync(item, isConfig, needsLogin);
                        overwritten++;
                        break;
                    default:
                        toAppend.Add((item, p));
                        break;
                }
            }
            if (toAppend.Count > 0)
            {
                progress.Report(Strings.CredAppending);
                added = await AppendAccountsAsync(
                    toAppend.Select(t => t.Item).ToList(), progress, needsLogin);
            }
            ApplyImportedSettings(settings);
            pendingImportBundle = null;
            pendingImportConfig = null;
            var sep = Strings.IsChinese ? "、" : ", ";
            var result = Strings.F(nameof(Strings.CredImportSummaryFmt), added, overwritten, skipped);
            if (backupName != null)
                result += Strings.F(nameof(Strings.CredBackupDoneFmt), backupName);
            if (settings != null) result += Strings.CredSettingsApplied;
            if (needsLogin.Count > 0)
                result += Strings.CredImportNeedRelogin + string.Join(sep, needsLogin);
            return result;
        }
        finally
        {
            await EndCredentialTransferAsync(activeAccounts);
            credentialTransferRebuildIds.Clear();
        }
    }

    /// <summary>覆盖同名：保留本机 ID 与 profile 目录，只更新资料并重新注入 Cookie。</summary>
    private async Task OverwriteAccountAsync(
        CredentialAccount item, bool isConfig, List<string> needsLogin)
    {
        var existing = store.All().FirstOrDefault(a =>
            string.Equals(a.Name.Trim(), item.Name.Trim(), StringComparison.OrdinalIgnoreCase));
        if (existing == null) return;
        var updated = existing.Clone();
        updated.Avatar = item.Avatar;
        updated.Color = item.Color ?? "";
        updated.Role = item.Role ?? "";
        updated.Email = EmailHelper.Normalize(item.Email);
        updated.EmailManual = item.EmailManual && updated.Email.Length > 0;
        updated.Tags = new(item.Tags);
        updated.Pinned = item.Pinned;
        updated.ForceProxy = item.ForceProxy;
        // 配置 JSON 的代理已去密码：地址相同时保留本机含密码的代理（含解不开的旧密文）。
        if (!isConfig || AccountConfigTransfer.StripProxyPassword(existing.Proxy)
                != AccountConfigTransfer.StripProxyPassword(item.Proxy))
        {
            updated.Proxy = item.Proxy;
            updated.UndecryptableProxySecret = "";
        }
        if (item.AvatarImage is { Length: > 0 })
        {
            updated.AvatarImage = WriteAvatarFile(existing.Id, item);
            updated.AvatarManual = item.AvatarManual ?? true;
        }
        store.Update(updated);

        if (item.CookiesCaptured && item.Cookies.Count > 0)
        {
            var profile = ProfilePath(existing.Id);
            Directory.CreateDirectory(profile);
            PendingCredentials.Write(profile, new CredentialAccount
            {
                Name = existing.Name, CookiesCaptured = true, Cookies = item.Cookies,
            });
            // 失效现有会话，下次打开时从 pending 恢复新 Cookie；当前账号随后重建。
            credentialTransferRebuildIds.Add(existing.Id);
            try { await sessions.InvalidateAsync(existing.Id); }
            catch (Exception) { needsLogin.Add(existing.Name); }
        }
        else needsLogin.Add(existing.Name);
    }

    private string WriteAvatarFile(long accountId, CredentialAccount item)
    {
        // 扩展名白名单 + 最终路径目录内校验：导入文件构造的穿越扩展名在此拒绝。
        var extension = AccountConfigTransfer.NormalizeAvatarExtension(item.AvatarExtension);
        if (extension.Length == 0)
            throw new InvalidDataException(Strings.CredAvatarBad);
        Directory.CreateDirectory(avatarDirectory);
        var target = AccountConfigTransfer.ResolvePathWithinDirectory(avatarDirectory, accountId + "-"
            + Convert.ToHexString(SHA256.HashData(item.AvatarImage!)) + extension);
        if (!File.Exists(target))
        {
            using var avatar = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            avatar.Write(item.AvatarImage!);
            avatar.Flush(flushToDisk: true);
        }
        return target;
    }

    private async Task<int> AppendAccountsAsync(
        List<CredentialAccount> items, IProgress<string> progress, List<string> needsLogin)
    {
        progress.Report(Strings.CredPreparing);
        var drafts = items.Select(item => new Account(1, item.Name)
        {
            Avatar = item.Avatar, Proxy = item.Proxy, ForceProxy = item.ForceProxy,
            Color = item.Color ?? "", Role = item.Role ?? "",
            Email = EmailHelper.Normalize(item.Email),
            EmailManual = item.EmailManual && EmailHelper.IsValid(item.Email),
            AvatarManual = (item.AvatarManual ?? item.AvatarImage is { Length: > 0 })
                && item.AvatarImage is { Length: > 0 },
            Pinned = item.Pinned,
            Tags = new(item.Tags),
        }).ToArray();
        var createdProfiles = new List<string>();
        var createdAvatars = new List<string>();
        IReadOnlyList<Account> imported;
        try
        {
            imported = store.AppendImported(drafts, added =>
            {
                for (var index = 0; index < added.Count; index++)
                {
                    var account = added[index];
                    var item = items[index];
                    var profile = ProfilePath(account.Id);
                    if (Directory.Exists(profile) || File.Exists(profile))
                        throw new IOException(Strings.CredDirOccupied);
                    Directory.CreateDirectory(profile);
                    createdProfiles.Add(profile);
                    if (item.CookiesCaptured && item.Cookies.Count > 0)
                    {
                        PendingCredentials.Write(profile, new CredentialAccount
                        {
                            Name = account.Name, CookiesCaptured = true, Cookies = item.Cookies,
                        });
                    }
                    if (item.AvatarImage is { Length: > 0 })
                    {
                        var target = WriteAvatarFile(account.Id, item);
                        createdAvatars.Add(target);
                        account.AvatarImage = target;
                    }
                }
            });
        }
        catch
        {
            foreach (var file in createdAvatars)
            {
                try { File.Delete(file); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
            foreach (var directory in createdProfiles)
            {
                try { Directory.Delete(directory, recursive: true); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
            throw;
        }
        for (var index = 0; index < imported.Count; index++)
        {
            progress.Report(Strings.F(nameof(Strings.CredRestoringCookiesFmt), index + 1, imported.Count));
            var account = imported[index];
            var item = items[index];
            if (!item.CookiesCaptured || item.Cookies.Count == 0)
            {
                needsLogin.Add(account.Name);
                continue;
            }
            AccountWebHost? temporary = null;
            try
            {
                temporary = await AccountWebHost.CreateAsync(account.Id,
                    new BrowserSessionConfiguration("", false, ProfilePath(account.Id)),
                    control => WebContainer.Children.Add(control));
                if (!await temporary.RestoreMuseCookiesAsync(item.Cookies)) needsLogin.Add(account.Name);
            }
            catch (Exception) { needsLogin.Add(account.Name); }
            finally
            {
                if (temporary != null)
                {
                    try { await temporary.DisposeAsync(); }
                    catch (Exception) { if (!needsLogin.Contains(account.Name)) needsLogin.Add(account.Name); }
                }
            }
        }
        return imported.Count;
    }

    private static void ValidateAvatar(byte[] bytes)
    {
        // 动图 GIF/WebP 按结构校验（系统 WIC 未必能解 WebP），静态图走 BitmapImage 解码。
        if (GifAnimationDecoder.TryDecode(bytes) != null || AvatarHelper.IsAnimatedWebP(bytes))
            return;
        try
        {
            using var stream = new MemoryStream(bytes, writable: false);
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.DecodePixelWidth = 128;
            image.StreamSource = stream;
            image.EndInit();
            image.Freeze();
        }
        catch (Exception) { throw new InvalidDataException(Strings.CredAvatarInvalidInArchive); }
    }

    private static void WriteCredentialFile(string path, byte[] encrypted)
    {
        var target = Path.GetFullPath(path);
        var temporary = target + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                file.Write(encrypted);
                file.Flush(flushToDisk: true);
            }
            File.Move(temporary, target, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
