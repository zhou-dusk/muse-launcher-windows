using System.Collections.Concurrent;
using System.IO;
using System.Text.Json;
using System.Windows;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using MuseLauncher.Core;

namespace MuseLauncher;

/// <summary>每账号独立的浏览器和本机代理桥接。初始化不导航，由调用方注册事件后开始加载。</summary>
public sealed class AccountWebHost : IAsyncDisposable
{
    public const string StartUrl = "https://muse.ai/";
    public const string AuthCookieName = "hatch_sess";
    private static readonly TimeSpan ExitTimeout = TimeSpan.FromSeconds(15);
    private static readonly ConcurrentDictionary<string, Task> PendingProfileExits =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly TaskCompletionSource<bool> browserExited =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly string profileDirectory;
    private CoreWebView2Environment? environment;
    private LoopbackProxyBridge? proxyBridge;
    private Task? disposeTask;
    private int? browserProcessId;
    private bool disposing;
    private bool failureReported;
    private bool isDarkTheme = true;
    private bool? syncedThemeCookieDark;
    private int activeDownloads;

    public long AccountId { get; }
    public WebView2 Control { get; }
    public bool Loaded { get; private set; }
    public bool Errored { get; private set; }
    public string? ErrorMessage { get; private set; }
    public bool HasNavigated { get; private set; }
    public long? LoadStartAt { get; private set; }
    public string CurrentUrl { get; private set; } = "";
    public bool IsNavigating { get; private set; }
    public bool IsSuspended { get; private set; }
    /// <summary>当前内存保活档位（活跃/闲置低内存/深度挂起），见 IdleSuspendPolicy。</summary>
    public IdleSuspendPolicy.KeepAliveTier KeepAliveTier { get; private set; }
        = IdleSuspendPolicy.KeepAliveTier.Active;
    private bool isVisible;
    public long LastActiveAt { get; private set; } = Environment.TickCount64;
    public bool IsBusyInBackground => activeDownloads > 0 || (!disposing && Control.CoreWebView2?.IsDocumentPlayingAudio == true);
    public bool IsDisposed => disposing;

    public CoreWebView2 Core
    {
        get
        {
            ObjectDisposedException.ThrowIf(disposing, this);
            return Control.CoreWebView2 ?? throw new InvalidOperationException("浏览器尚未初始化");
        }
    }

    public event Action<AccountWebHost>? NavigationStarting;
    public event Action<AccountWebHost, bool, string?>? NavigationCompleted;
    public event Action<AccountWebHost>? RendererFailed;
    public event Action<AccountWebHost, string>? CurrentUrlChanged;
    public event Action<AccountWebHost, string>? DownloadCompleted;
    /// <summary>本人账号名/邮箱提供方（MainWindow 注入，取最新值），头像扫描强锚定用。</summary>
    public Func<(string Name, string Email)>? ProfileIdentityProvider { get; set; }

    private string AvatarScanScript()
    {
        var (name, email) = ProfileIdentityProvider?.Invoke() ?? ("", "");
        return AvatarHelper.BuildScanScript(name, email);
    }

    private string EmailScanScript()
    {
        var (name, _) = ProfileIdentityProvider?.Invoke() ?? ("", "");
        return EmailHelper.BuildScanScript(name);
    }

    /// <summary>弹窗（Meta 账号中心/muse.ai）扫描到的邮箱/头像候选原始 JSON 与本轮扫描距导航完成的毫秒数，供回填当前账号。</summary>
    public event Action<AccountWebHost, string, string, int>? ProfileCandidatesFound;

    internal AccountWebHost(long accountId, string profileDirectory, WebView2 control)
    {
        AccountId = accountId;
        this.profileDirectory = profileDirectory;
        Control = control;
    }

    public static string ProfilesRoot => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "MuseLauncher", "Profiles");

    public static string ProfileDir(long id)
    {
        if (id <= 0) throw new ArgumentOutOfRangeException(nameof(id));
        return Path.Combine(ProfilesRoot, "acct_" + id);
    }

    public static async Task<AccountWebHost> CreateAsync(
        long accountId,
        BrowserSessionConfiguration configuration,
        Action<WebView2> attachControl,
        CancellationToken cancellationToken = default,
        bool isDarkTheme = true,
        string? downloadDirectory = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var proxy = ProxyConfiguration.Parse(configuration.Proxy);
        if (configuration.ForceProxy && proxy == null)
            throw new FormatException("启用代理绕过控制时必须填写有效代理，不能回退为系统网络");

        var profile = Path.GetFullPath(configuration.ProfileDirectory ?? ProfileDir(accountId));
        if (PendingProfileExits.TryGetValue(profile, out var pendingExit))
        {
            try { await pendingExit.WaitAsync(ExitTimeout, cancellationToken); }
            catch (TimeoutException)
            {
                throw new IOException("旧浏览器仍在使用该账号目录。请稍后重试，或关闭其他使用此目录的启动器。");
            }
            PendingProfileExits.TryRemove(profile, out _);
        }

        var control = new WebView2
        {
            DefaultBackgroundColor = ThemePalette.For(isDarkTheme).WebViewBgColor,
            Visibility = Visibility.Hidden,
        };
        var host = new AccountWebHost(accountId, profile, control)
        {
            isDarkTheme = isDarkTheme,
        };
        try
        {
            if (proxy != null)
                host.proxyBridge = await LoopbackProxyBridge.StartAsync(proxy, cancellationToken);

            var arguments = new List<string>();
            if (host.proxyBridge != null)
                arguments.Add("--proxy-server=" + host.proxyBridge.Address.GetLeftPart(UriPartial.Authority));
            if (configuration.ForceProxy)
                arguments.Add("--proxy-bypass-list=<-loopback>");

            var options = new CoreWebView2EnvironmentOptions(string.Join(" ", arguments))
            {
                ExclusiveUserDataFolderAccess = true,
                Language = LanguageHelper.ToBrowserLocaleTag(Strings.CurrentPreference),
            };
            host.environment = await CoreWebView2Environment.CreateAsync(null, profile, options);
            host.environment.BrowserProcessExited += host.OnBrowserProcessExited;
            cancellationToken.ThrowIfCancellationRequested();

            attachControl(control);
            // WebView2 的初始化不能真正取消；始终等待结束后清理，避免同一目录的初始化重叠。
            await control.EnsureCoreWebView2Async(host.environment);
            host.browserProcessId = (int)control.CoreWebView2.BrowserProcessId;
            cancellationToken.ThrowIfCancellationRequested();
            host.AttachEvents();
            host.ApplyDownloadDirectory(downloadDirectory);
            await host.ApplyThemeAsync(isDarkTheme, syncDom: false);
            Log.I("MuseWebview", $"created id={accountId} proxy={(proxy == null ? "system" : proxy.DisplayAddress)}");
            return host;
        }
        catch
        {
            if (host.browserProcessId == null && control.CoreWebView2 != null)
            {
                try { host.browserProcessId = (int)control.CoreWebView2.BrowserProcessId; } catch { }
            }
            await host.DisposeAsync();
            throw;
        }
    }

    private void OnBasicAuthenticationRequested(CoreWebView2BasicAuthenticationRequestedEventArgs e)
    {
        if (disposing || proxyBridge == null) return;
        // 只给本机桥接完整 origin 的固定 realm 提供随机本地凭证，绝不向 WebView2 提交上游密码。
        if (!Uri.TryCreate(e.Uri, UriKind.Absolute, out var challenge)
            || challenge.Scheme != proxyBridge.Address.Scheme
            || !string.Equals(challenge.Host, proxyBridge.Address.Host, StringComparison.OrdinalIgnoreCase)
            || challenge.Port != proxyBridge.Address.Port
            || !string.Equals(e.Challenge.Trim(),
                "Basic realm=\"" + LoopbackProxyBridge.AuthenticationRealm + "\"", StringComparison.OrdinalIgnoreCase))
            return;

        e.Response.UserName = proxyBridge.Username;
        e.Response.Password = proxyBridge.Password;
    }

    /// <summary>
    /// 新窗口请求：连接器 / OAuth 授权弹窗必须返回一个真实的新窗口，
    /// 否则网页 window.open 拿到 null，muse.ai 提示「无法打开」且授权回调断裂
    /// （旧实现把授权页导航进主窗口或扔给外部浏览器，正是此 bug）。
    /// 弹窗与账号共用同一 WebView2 环境，Cookie / 代理一致，授权完自动关窗。
    /// 普通外部链接仍用系统默认浏览器打开，避免离开对话回不来。
    /// </summary>
    private async void OnNewWindowRequested(object? sender, CoreWebView2NewWindowRequestedEventArgs e)
    {
        e.Handled = true;
        // 连接器授权常见写法是先 window.open('about:blank') 占位、拿到窗口句柄后
        // 再把 location 设到授权地址。about:blank 必须同样返回真实弹窗，
        // 否则网页拿到 null 直接报「无法打开连接页面」。
        var isBlank = string.IsNullOrWhiteSpace(e.Uri)
            || e.Uri.Equals("about:blank", StringComparison.OrdinalIgnoreCase);
        Log.I("MuseWebview", $"new window requested id={AccountId} host={(isBlank ? "about:blank" : MuseUrlHelper.DisplayHost(e.Uri))} userInitiated={e.IsUserInitiated}");
        if (disposing) return;
        if (!isBlank && !IsWebUri(e.Uri)) return;
        if (!isBlank && !MuseUrlHelper.IsPopupAuthUrl(e.Uri))
        {
            App.TryOpenUrl(e.Uri);
            return;
        }
        if (environment == null) return;

        var deferral = e.GetDeferral();
        PopupAuthWindow? popup = null;
        try
        {
            popup = new PopupAuthWindow(environment, OnBasicAuthenticationRequested,
                AvatarScanScript, EmailScanScript,
                (emailRaw, avatarRaw, scanElapsedMs) =>
                {
                    if (!disposing)
                        ProfileCandidatesFound?.Invoke(this, emailRaw, avatarRaw, scanElapsedMs);
                });
            var owner = Window.GetWindow(Control);
            if (owner != null) popup.Owner = owner;
            // 先显示窗口再初始化 WebView2：未进入可视树的控件
            // EnsureCoreWebView2Async 可能不完成，弹窗就永远出不来。
            popup.Show();
            e.NewWindow = await popup.InitializeAsync();
            Log.I("MuseWebview", $"auth popup opened id={AccountId} host={(isBlank ? "about:blank" : MuseUrlHelper.DisplayHost(e.Uri))}");
        }
        catch (Exception ex)
        {
            Log.I("MuseWebview", $"auth popup failed id={AccountId} {ex.GetType().Name}: {ex.Message}");
            try { popup?.Close(); } catch { }
            if (!isBlank)
                App.TryOpenUrl(e.Uri);
        }
        finally
        {
            deferral.Complete();
        }
    }

    private void AttachEvents()
    {
        var core = Core;
        core.BasicAuthenticationRequested += (_, e) => OnBasicAuthenticationRequested(e);
        core.NewWindowRequested += OnNewWindowRequested;
        core.NavigationStarting += (_, e) =>
        {
            if (disposing) { e.Cancel = true; return; }
            if (!MuseUrlHelper.IsAllowedNavigationUri(e.Uri)) { e.Cancel = true; return; }
            HasNavigated = true;
            IsNavigating = true;
            Errored = false;
            ErrorMessage = null;
            LoadStartAt = Environment.TickCount64;
            NavigationStarting?.Invoke(this);
        };
        core.SourceChanged += (_, _) =>
        {
            if (disposing) return;
            var url = core.Source ?? "";
            if (!string.Equals(CurrentUrl, url, StringComparison.Ordinal))
            {
                CurrentUrl = url;
                CurrentUrlChanged?.Invoke(this, url);
            }
        };
        core.NavigationCompleted += (_, e) =>
        {
            if (disposing || e.WebErrorStatus == CoreWebView2WebErrorStatus.OperationCanceled) return;
            IsNavigating = false;
            var url = core.Source ?? "";
            if (!string.Equals(CurrentUrl, url, StringComparison.Ordinal))
            {
                CurrentUrl = url;
                CurrentUrlChanged?.Invoke(this, url);
            }
            var success = e.IsSuccess && e.HttpStatusCode < 400;
            Errored = !success;
            Loaded |= success;
            ErrorMessage = success ? null : e.IsSuccess
                ? "HTTP " + e.HttpStatusCode + Strings.WebErrAuthHint
                : DescribeError(e.WebErrorStatus);
            if (LoadStartAt is long started)
            {
                Log.I("MusePerf", $"load end id={AccountId} cost={Environment.TickCount64 - started}ms errored={!success}");
                LoadStartAt = null;
            }
            if (success && MuseUrlHelper.IsMusePage(url))
            {
                _ = syncedThemeCookieDark == isDarkTheme
                    ? SyncThemeDomOnlyAsync(isDarkTheme)
                    : ApplyThemeAsync(isDarkTheme, syncDom: true);
            }
            NavigationCompleted?.Invoke(this, success, ErrorMessage);
        };
        core.PermissionRequested += (_, e) =>
        {
            if (disposing) return;
            // 注意括号：无括号时 && 只约束最后一个 or 分支，
            // 麦克风/摄像头会对任意来源自动放行。
            if ((e.PermissionKind is CoreWebView2PermissionKind.Microphone
                or CoreWebView2PermissionKind.Camera
                or CoreWebView2PermissionKind.ClipboardRead)
                && MuseUrlHelper.IsTrustedWebPermissionOrigin(e.Uri))
            {
                e.State = CoreWebView2PermissionState.Allow;
            }
        };
        core.DownloadStarting += (_, e) =>
        {
            if (disposing || e.DownloadOperation == null) return;
            Interlocked.Increment(ref activeDownloads);
            var op = e.DownloadOperation;
            void OnStateChanged(object? s, object args)
            {
                if (op.State != CoreWebView2DownloadState.InProgress)
                {
                    op.StateChanged -= OnStateChanged;
                    Interlocked.Decrement(ref activeDownloads);
                    if (!disposing && op.State == CoreWebView2DownloadState.Completed)
                    {
                        var resultPath = op.ResultFilePath;
                        if (!string.IsNullOrWhiteSpace(resultPath))
                        {
                            Control.Dispatcher.BeginInvoke(new Action(() =>
                            {
                                if (!disposing) DownloadCompleted?.Invoke(this, resultPath);
                            }));
                        }
                    }
                }
            }
            op.StateChanged += OnStateChanged;
        };
        core.ProcessFailed += (_, e) =>
        {
            if (e.ProcessFailedKind is CoreWebView2ProcessFailedKind.BrowserProcessExited
                or CoreWebView2ProcessFailedKind.RenderProcessExited
                or CoreWebView2ProcessFailedKind.RenderProcessUnresponsive
                or CoreWebView2ProcessFailedKind.FrameRenderProcessExited)
            {
                Log.I("MuseWebview", $"process failed id={AccountId} kind={e.ProcessFailedKind}");
                ReportFailure();
            }
        };
        core.Settings.AreDefaultContextMenusEnabled = true;
    }

    private void ReportFailure()
    {
        if (disposing || failureReported) return;
        failureReported = true;
        // 不在 WebView2 的同步回调中销毁控件或创建新窗口。
        Control.Dispatcher.BeginInvoke(new Action(() =>
        {
            if (!disposing) RendererFailed?.Invoke(this);
        }));
    }

    private void OnBrowserProcessExited(object? sender, CoreWebView2BrowserProcessExitedEventArgs e)
    {
        if (browserProcessId is int expected && e.BrowserProcessId != expected) return;
        browserExited.TrySetResult(true);
        if (environment != null) environment.BrowserProcessExited -= OnBrowserProcessExited;
        if (!disposing) ReportFailure();
    }

    private static bool IsWebUri(string value)
        => Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https";

    private static string DescribeError(CoreWebView2WebErrorStatus status) => status switch
    {
        CoreWebView2WebErrorStatus.CertificateCommonNameIsIncorrect => Strings.WebErrCertMismatch,
        CoreWebView2WebErrorStatus.CertificateExpired => Strings.WebErrCertExpired,
        CoreWebView2WebErrorStatus.CertificateIsInvalid => Strings.WebErrCertInvalid,
        CoreWebView2WebErrorStatus.ServerUnreachable => Strings.WebErrHostUnreachable,
        CoreWebView2WebErrorStatus.Timeout => Strings.WebErrTimeout,
        CoreWebView2WebErrorStatus.ConnectionAborted => Strings.WebErrAborted,
        CoreWebView2WebErrorStatus.ConnectionReset => Strings.WebErrReset,
        CoreWebView2WebErrorStatus.CannotConnect => Strings.WebErrCannotConnect,
        CoreWebView2WebErrorStatus.HostNameNotResolved => Strings.WebErrDnsFailed,
        CoreWebView2WebErrorStatus.ValidProxyAuthenticationRequired => Strings.WebErrProxyAuth,
        CoreWebView2WebErrorStatus.ValidAuthenticationCredentialsRequired => Strings.WebErrSiteAuth,
        _ => status.ToString(),
    };

    public void SetVisible(bool visible)
    {
        if (disposing) return;
        if (visible)
        {
            ResumeIfSuspended();
            SetMemoryTargetNormal();
            KeepAliveTier = IdleSuspendPolicy.KeepAliveTier.Active;
            LastActiveAt = Environment.TickCount64;
        }
        else if (isVisible)
        {
            // 只在真正切走的那一刻记闲置起点；RefreshVisibleState 会反复对后台
            // 账号调 SetVisible(false)，每次都刷新会让闲置计时永远归零、永不挂起。
            LastActiveAt = Environment.TickCount64;
        }
        isVisible = visible;
        Control.Visibility = visible ? Visibility.Visible : Visibility.Hidden;
    }

    private void SetMemoryTargetNormal()
    {
        if (disposing || Control.CoreWebView2 == null) return;
        try { Control.CoreWebView2.MemoryUsageTargetLevel = CoreWebView2MemoryUsageTargetLevel.Normal; }
        catch (Exception ex) { Log.I("MusePerf", $"memory target failed id={AccountId} type={ex.GetType().Name}"); }
    }

    private void SetMemoryTargetLow()
    {
        if (disposing || Control.CoreWebView2 == null) return;
        try { Control.CoreWebView2.MemoryUsageTargetLevel = CoreWebView2MemoryUsageTargetLevel.Low; }
        catch (Exception ex) { Log.I("MusePerf", $"memory target failed id={AccountId} type={ex.GetType().Name}"); }
    }

    /// <summary>
    /// 按保活档位调整内存：活跃=Normal 不挂起；闲置=Low 不挂起（脚本仍可执行，
    /// 额度/头像探针不受影响）；深度挂起=Low + TrySuspend（忙碌时不挂起，
    /// 停在闲置档下一轮重试）。档位未变时不重复调用 WebView2。
    /// </summary>
    public async Task ApplyKeepAliveTierAsync(IdleSuspendPolicy.KeepAliveTier tier)
    {
        if (disposing || Control.CoreWebView2 == null) return;
        switch (tier)
        {
            case IdleSuspendPolicy.KeepAliveTier.Active:
                ResumeIfSuspended();
                if (KeepAliveTier != tier) SetMemoryTargetNormal();
                KeepAliveTier = tier;
                break;
            case IdleSuspendPolicy.KeepAliveTier.Idle:
                // 从深度挂起回到闲置（如探针忙碌）先恢复，脚本才能继续跑。
                ResumeIfSuspended();
                if (KeepAliveTier != tier)
                {
                    SetMemoryTargetLow();
                    Log.I("MusePerf", $"idle tier (low memory) id={AccountId}");
                }
                KeepAliveTier = tier;
                break;
            case IdleSuspendPolicy.KeepAliveTier.DeepSuspended:
                if (IsSuspended) { KeepAliveTier = tier; break; }
                if (await TrySuspendAsync()) KeepAliveTier = tier;
                else KeepAliveTier = IdleSuspendPolicy.KeepAliveTier.Idle;
                break;
        }
    }

    public void TouchActivity() => LastActiveAt = Environment.TickCount64;

    public void ApplyDownloadDirectory(string? directory)
    {
        if (disposing || Control.CoreWebView2 == null) return;
        try
        {
            if (!string.IsNullOrWhiteSpace(directory) && Directory.Exists(directory))
                Control.CoreWebView2.Profile.DefaultDownloadFolderPath = directory;
        }
        catch (Exception ex)
        {
            Log.I("MuseWebview", $"set download dir failed id={AccountId} type={ex.GetType().Name}");
        }
    }

    public async Task ApplyThemeAsync(bool dark, bool syncDom = true)
    {
        isDarkTheme = dark;
        if (disposing || Control.CoreWebView2 == null) return;
        try
        {
            Control.DefaultBackgroundColor = ThemePalette.For(dark).WebViewBgColor;
            var core = Control.CoreWebView2;
            core.Profile.PreferredColorScheme = dark
                ? CoreWebView2PreferredColorScheme.Dark
                : CoreWebView2PreferredColorScheme.Light;

            var existing = await core.CookieManager.GetCookiesAsync("https://muse.ai/");
            string? currentVal = null;
            foreach (var c in existing)
            {
                if (string.Equals(c.Name, ThemeHelper.ThemeCookieName, StringComparison.Ordinal))
                {
                    currentVal = c.Value;
                    if (!string.Equals(c.Domain, ThemeHelper.ThemeCookieDomain, StringComparison.OrdinalIgnoreCase))
                        core.CookieManager.DeleteCookie(c);
                }
            }
            var newVal = ThemeHelper.BuildUpdatedThemeCookieValue(currentVal, dark);
            var cookie = core.CookieManager.CreateCookie(ThemeHelper.ThemeCookieName, newVal, ThemeHelper.ThemeCookieDomain, "/");
            cookie.IsSecure = true;
            cookie.SameSite = CoreWebView2CookieSameSiteKind.Lax;
            cookie.Expires = DateTime.UtcNow.AddYears(1);
            core.CookieManager.AddOrUpdateCookie(cookie);
            syncedThemeCookieDark = dark;

            if (syncDom && !IsSuspended && MuseUrlHelper.IsMusePage(core.Source))
                await core.ExecuteScriptAsync(ThemeHelper.BuildDomThemeSyncScript(dark));
        }
        catch (Exception ex)
        {
            Log.I("MuseTheme", $"sync failed id={AccountId} type={ex.GetType().Name}");
        }
    }

    private async Task SyncThemeDomOnlyAsync(bool dark)
    {
        if (disposing || IsSuspended || Control.CoreWebView2 == null) return;
        var core = Control.CoreWebView2;
        if (!MuseUrlHelper.IsMusePage(core.Source)) return;
        try
        {
            await core.ExecuteScriptAsync(ThemeHelper.BuildDomThemeSyncScript(dark));
        }
        catch (Exception ex)
        {
            Log.I("MuseTheme", $"dom sync failed id={AccountId} type={ex.GetType().Name}");
        }
    }

    public async Task<bool> TrySuspendAsync()
    {
        if (disposing || IsSuspended || IsBusyInBackground || Control.CoreWebView2 == null) return false;
        try
        {
            Control.CoreWebView2.MemoryUsageTargetLevel = CoreWebView2MemoryUsageTargetLevel.Low;
            var ok = await Control.CoreWebView2.TrySuspendAsync();
            if (ok)
            {
                IsSuspended = true;
                KeepAliveTier = IdleSuspendPolicy.KeepAliveTier.DeepSuspended;
                Log.I("MusePerf", $"suspended background id={AccountId}");
            }
            return ok;
        }
        catch (Exception ex)
        {
            Log.I("MusePerf", $"suspend failed id={AccountId} type={ex.GetType().Name}");
            return false;
        }
    }

    public void ResumeIfSuspended()
    {
        if (disposing || !IsSuspended || Control.CoreWebView2 == null) return;
        try
        {
            Control.CoreWebView2.Resume();
            IsSuspended = false;
            // 恢复后停在闲置档（Low）：切回前台时 SetVisible 再升活跃档；
            // 后台探针临时恢复时不把内存目标拉回 Normal，下一轮按闲置时长重新分档。
            KeepAliveTier = IdleSuspendPolicy.KeepAliveTier.Idle;
            SetMemoryTargetLow();
            Log.I("MusePerf", $"resumed id={AccountId}");
        }
        catch (Exception ex)
        {
            Log.I("MusePerf", $"resume failed id={AccountId} type={ex.GetType().Name}");
        }
    }

    public void Reload()
    {
        ResumeIfSuspended();
        Core.Reload();
    }

    public void Navigate(string url)
    {
        ResumeIfSuspended();
        Core.Navigate(url);
    }

    public bool CanGoBack => !disposing && Control.CoreWebView2?.CanGoBack == true;
    public void GoBack()
    {
        ResumeIfSuspended();
        Core.GoBack();
    }

    /// <summary>导出整个 profile 中尚有效的 muse.ai Cookie；不导航，也不记录 Cookie 内容。</summary>
    public async Task<List<CredentialCookie>> ExportMuseCookiesAsync()
    {
        try
        {
            var cookies = await Core.CookieManager.GetCookiesAsync(null);
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000d;
            return cookies
                .Where(cookie => IsMuseCookieDomain(cookie.Domain))
                .Select(ToCredentialCookie)
                .Where(cookie => cookie.IsSession || cookie.ExpiresUnixSeconds > now)
                .ToList();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
        {
            throw new InvalidDataException("Cookie 导出失败");
        }
    }

    /// <summary>
    /// 使用归档的同一套规则校验后写入 Cookie，并从整个 profile 回读核对；不触发导航。
    /// 新建 Cookie 默认为 session；仅持久 Cookie 设置 Expires，保留浏览器报告的域表示。
    /// </summary>
    public async Task<bool> RestoreMuseCookiesAsync(IReadOnlyList<CredentialCookie> cookies)
    {
        try
        {
            ArgumentNullException.ThrowIfNull(cookies);
            var sources = cookies.ToList();
            CredentialArchive.Validate(new CredentialBundle
            {
                Accounts = new() { new CredentialAccount { CookiesCaptured = true, Cookies = sources } },
            });

            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000d;
            sources = sources.Where(cookie => cookie.IsSession || cookie.ExpiresUnixSeconds > now).ToList();
            if (!sources.Any(cookie => string.Equals(cookie.Name, AuthCookieName, StringComparison.Ordinal)))
                return false;

            var manager = Core.CookieManager;
            var validated = new List<(CredentialCookie Source, CoreWebView2Cookie Cookie)>();
            foreach (var source in sources)
            {
                var cookie = manager.CreateCookie(source.Name, source.Value, source.Domain, source.Path);
                cookie.IsSecure = source.IsSecure;
                cookie.IsHttpOnly = source.IsHttpOnly;
                cookie.SameSite = ParseSameSite(source.SameSite);
                if (!source.IsSession)
                    cookie.Expires = DateTimeOffset.FromUnixTimeMilliseconds(
                        (long)Math.Round(source.ExpiresUnixSeconds!.Value * 1000d)).UtcDateTime;
                validated.Add((source, cookie));
            }

            foreach (var item in validated) manager.AddOrUpdateCookie(item.Cookie);
            var stored = await manager.GetCookiesAsync(null);
            foreach (var item in validated)
            {
                var actual = stored.FirstOrDefault(cookie => CookieIdentityEquals(cookie, item.Source));
                if (actual == null)
                {
                    // Cookie may expire between validation and the asynchronous readback.
                    if (!item.Source.IsSession && item.Source.ExpiresUnixSeconds
                        <= DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000d) continue;
                    if (item.Source.Name == AuthCookieName) continue;
                    throw new InvalidDataException("Cookie 恢复校验失败");
                }
                if (!CookieAttributesEqual(actual, item.Source))
                    throw new InvalidDataException("Cookie 恢复校验失败");
            }

            now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000d;
            return sources.Where(source => source.Name == AuthCookieName)
                .Any(source => stored.Any(cookie => CookieIdentityEquals(cookie, source)
                    && CookieAttributesEqual(cookie, source)
                    && (cookie.IsSession || ToCredentialCookie(cookie).ExpiresUnixSeconds > now)));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
        {
            // COM and validation exceptions can contain Cookie values; never retain an inner exception.
            throw new InvalidDataException("Cookie 恢复失败");
        }
    }

    public async Task<List<string>> GetMuseCookieNamesAsync()
    {
        var cookies = await Core.CookieManager.GetCookiesAsync("https://muse.ai/");
        return cookies.Select(c => c.Name).ToList();
    }

    private static CredentialCookie ToCredentialCookie(CoreWebView2Cookie cookie)
    {
        var session = cookie.IsSession;
        double? expiry = session
            ? null
            : new DateTimeOffset(DateTime.SpecifyKind(cookie.Expires, DateTimeKind.Utc))
                .ToUnixTimeMilliseconds() / 1000d;
        return new CredentialCookie
        {
            Name = cookie.Name,
            Value = cookie.Value,
            Domain = cookie.Domain,
            Path = cookie.Path,
            IsSecure = cookie.IsSecure,
            IsHttpOnly = cookie.IsHttpOnly,
            IsSession = session,
            SameSite = cookie.SameSite.ToString(),
            ExpiresUnixSeconds = expiry,
        };
    }

    private static CoreWebView2CookieSameSiteKind ParseSameSite(string sameSite)
    {
        if (!Enum.TryParse<CoreWebView2CookieSameSiteKind>(sameSite, ignoreCase: false, out var parsed)
            || !Enum.IsDefined(parsed) || parsed.ToString() != sameSite)
            throw new InvalidDataException("Cookie 数据无效");
        return parsed;
    }

    private static bool CookieIdentityEquals(CoreWebView2Cookie actual, CredentialCookie expected)
        => string.Equals(actual.Name, expected.Name, StringComparison.Ordinal)
        && string.Equals(actual.Domain, expected.Domain, StringComparison.OrdinalIgnoreCase)
        && string.Equals(actual.Path, expected.Path, StringComparison.Ordinal);

    private static bool CookieAttributesEqual(CoreWebView2Cookie actual, CredentialCookie expected)
    {
        var actualExpiry = actual.IsSession
            ? (double?)null
            : new DateTimeOffset(DateTime.SpecifyKind(actual.Expires, DateTimeKind.Utc))
                .ToUnixTimeMilliseconds() / 1000d;
        return actual.Value == expected.Value
            && actual.IsSecure == expected.IsSecure
            && actual.IsHttpOnly == expected.IsHttpOnly
            && actual.IsSession == expected.IsSession
            && actual.SameSite.ToString() == expected.SameSite
            && ((actualExpiry is null && expected.ExpiresUnixSeconds is null)
                || (actualExpiry is double actualSeconds && expected.ExpiresUnixSeconds is double expectedSeconds
                    && Math.Abs(actualSeconds - expectedSeconds) < 0.001));
    }

    private static bool IsMuseCookieDomain(string? domain)
    {
        if (string.IsNullOrWhiteSpace(domain)) return false;
        var value = domain.StartsWith('.') ? domain[1..] : domain;
        return value.Equals("muse.ai", StringComparison.OrdinalIgnoreCase)
            || value.EndsWith(".muse.ai", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 只读扫描页面可见文本中的邮箱候选（本人名字/资料区强锚定，不扫 storage），
    /// 返回 JSON 数组字符串；合理性过滤在调用方 EmailHelper 完成，不外传。
    /// </summary>
    public Task<string> EvalEmailCandidatesAsync()
    {
        ResumeIfSuspended();
        return Core.ExecuteScriptAsync(EmailScanScript());
    }

    /// <summary>只读扫描页面头像候选（本人名字/邮箱强锚定），返回 JSON 数组字符串。</summary>
    public Task<string> EvalAvatarCandidatesAsync()
    {
        ResumeIfSuspended();
        return Core.ExecuteScriptAsync(AvatarScanScript());
    }

    /// <summary>
    /// 在页面上下文 fetch 头像图片（带会话、限大小/类型，失败退 canvas），
    /// 返回 JSON 字符串 {t,b}；失败静默返回空串。日志不记 URL。
    /// </summary>
    public async Task<string> FetchAvatarImageAsync(string url)
    {
        if (!AvatarHelper.IsAcceptableUrl(url)) return "";
        return await EvalAsyncExpressionAsync(AvatarHelper.BuildFetchScript(url));
    }

    /// <summary>CDP Runtime.evaluate awaitPromise 执行异步表达式，取字符串返回值；失败返回空串。</summary>
    private async Task<string> EvalAsyncExpressionAsync(string expression)
    {
        // 额度抓取与头像取图都走这里：深度挂起时脚本不会执行，先恢复再跑，
        // 保证保活分档不破坏抓取；不刷新闲置计时，后台账号下一轮仍可再挂起。
        ResumeIfSuspended();
        try
        {
            var parameters = JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["expression"] = expression,
                ["awaitPromise"] = true,
                ["returnByValue"] = true,
            });
            var raw = await Core.CallDevToolsProtocolMethodAsync("Runtime.evaluate", parameters);
            using var doc = JsonDocument.Parse(raw);
            if (doc.RootElement.TryGetProperty("result", out var result)
                && result.TryGetProperty("value", out var value)
                && value.ValueKind == JsonValueKind.String)
                return value.GetString() ?? "";
        }
        catch { }
        return "";
    }

    /// <summary>
    /// 隐藏 WebView（同环境、同 Cookie/代理，不显示、不点击设置）加载 Meta 账号中心
    /// 页面并扫描登录邮箱与头像候选。仅在主页面识别不到且邮箱/头像为空时由调用方触发；
    /// 头像扫两轮（间隔 2.5 秒），候选变化说明真实头像刚换上，再等 3 秒扫第三轮取最新，
    /// 避免把先渲染的默认头像当结果。超时/跳转登录页/失败静默返回 ("[]","[]")。
    /// 头像图片字节随后由调用方在主页面上下文取回。
    /// </summary>
    public async Task<(string EmailRaw, string AvatarRaw)> EvalAccountsCenterProfileCandidatesAsync(
        CancellationToken cancellationToken)
    {
        if (disposing || environment == null) return ("[]", "[]");
        ResumeIfSuspended();
        if (Control.Parent is not System.Windows.Controls.Panel parent) return ("[]", "[]");
        var hidden = new WebView2
        {
            Visibility = Visibility.Collapsed,
            Width = 1,
            Height = 1,
        };
        parent.Children.Add(hidden);
        try
        {
            await hidden.EnsureCoreWebView2Async(environment);
            var core = hidden.CoreWebView2;
            var loaded = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            core.NavigationCompleted += (_, e) => loaded.TrySetResult(e.IsSuccess);
            core.Navigate("https://accountscenter.meta.com/");
            var finished = await Task.WhenAny(loaded.Task,
                Task.Delay(TimeSpan.FromSeconds(15), cancellationToken));
            if (finished != loaded.Task || !loaded.Task.Result) return ("[]", "[]");
            // 账号中心 SPA 渲染账号行需要时间。
            await Task.Delay(2000, cancellationToken);
            var url = core.Source ?? "";
            if (!MuseUrlHelper.IsMetaAccountsCenterPage(url)
                && !MuseUrlHelper.IsMetaPage(url)) return ("[]", "[]");
            var emailRaw = await core.ExecuteScriptAsync(EmailScanScript());
            var avatarRaw = await core.ExecuteScriptAsync(AvatarScanScript());
            var firstBest = AvatarHelper.PickBest(AvatarHelper.ParseCandidates(avatarRaw));
            await Task.Delay(2500, cancellationToken);
            emailRaw = await core.ExecuteScriptAsync(EmailScanScript());
            avatarRaw = await core.ExecuteScriptAsync(AvatarScanScript());
            var secondBest = AvatarHelper.PickBest(AvatarHelper.ParseCandidates(avatarRaw));
            if (!AvatarHelper.SameAvatarCandidateUrl(firstBest?.Url, secondBest?.Url)
                && secondBest != null)
            {
                await Task.Delay(3000, cancellationToken);
                emailRaw = await core.ExecuteScriptAsync(EmailScanScript());
                avatarRaw = await core.ExecuteScriptAsync(AvatarScanScript());
            }
            return (emailRaw, avatarRaw);
        }
        catch { return ("[]", "[]"); }
        finally
        {
            parent.Children.Remove(hidden);
            try { hidden.Dispose(); } catch { }
        }
    }

    /// <summary>页面内同源抓取周额度，返回 JSON 字符串；失败静默返回空串。</summary>
    public Task<string> EvalQuotaAsync(string? cachedActionId) =>
        EvalAsyncExpressionAsync(QuotaHelper.BuildFetchScript(cachedActionId));

    /// <summary>诊断只输出 localStorage 键和 cookie 名，不记录 cookie 值。</summary>
    public Task<string> EvalAuthStateAsync() => Core.ExecuteScriptAsync(
        "(function(){try{return JSON.stringify({storageKeys:Object.keys(localStorage),"
        + "cookieNames:document.cookie.split(';').filter(Boolean).map(x=>x.trim().split('=')[0])})}"
        + "catch(e){return 'unavailable'}})()");

    public ValueTask DisposeAsync()
    {
        Control.Dispatcher.VerifyAccess();
        disposeTask ??= DisposeCoreAsync();
        return new ValueTask(disposeTask);
    }

    private async Task DisposeCoreAsync()
    {
        disposing = true;
        NavigationStarting = null;
        NavigationCompleted = null;
        RendererFailed = null;
        CurrentUrlChanged = null;
        DownloadCompleted = null;
        ProfileCandidatesFound = null;
        if (browserProcessId != null)
            PendingProfileExits[profileDirectory] = browserExited.Task;

        Exception? failure = null;
        try
        {
            if (Control.Parent is System.Windows.Controls.Panel panel) panel.Children.Remove(Control);
            Control.Dispose();
        }
        catch (Exception ex) { failure = ex; }
        try
        {
            if (proxyBridge != null) await proxyBridge.DisposeAsync();
        }
        catch (Exception ex) { failure ??= ex; }

        if (browserProcessId != null)
        {
            try
            {
                await browserExited.Task.WaitAsync(ExitTimeout);
                PendingProfileExits.TryRemove(profileDirectory, out _);
            }
            catch (TimeoutException)
            {
                failure ??= new IOException("等待旧浏览器退出超时。账号数据未删除，请关闭其他使用此目录的窗口后重试。");
            }
        }
        else if (environment != null)
        {
            environment.BrowserProcessExited -= OnBrowserProcessExited;
        }
        if (failure != null) throw failure;
    }
}
