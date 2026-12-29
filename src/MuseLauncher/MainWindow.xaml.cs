using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using MuseLauncher.Core;

namespace MuseLauncher;

/// <summary>窗口管理展示状态；协调器统一拥有创建中和常驻会话，实际释放淘汰资源。</summary>
public partial class MainWindow : Window
{
    private const int MaxAliveWebviews = 4;
    private const int MinSplashMs = 500;
    private const int SplashTimeoutMs = 8000;
    private readonly AccountsStore store;
    private readonly SessionCoordinator<AccountWebHost, BrowserSessionConfiguration> sessions;
    private readonly BrowserViewState viewState = new();
    private readonly CancellationTokenSource lifetime = new();
    private readonly HashSet<long> changingAccounts = new();
    private readonly Dictionary<long, int> recoveryAttempts = new();
    // 邮箱识别进行中标记，避免同账号并发扫描。
    private readonly HashSet<long> emailProbeInFlight = new();
    // 识别进行中又收到加载完成/手动重读请求时排队，当前轮结束后再补扫一轮，
    // 避免页面刚加载完的那次触发被进行中标记吞掉。
    private readonly HashSet<long> profileProbePending = new();
    // 头像回填进行中标记（弹窗路径与进入识别共用，避免并发取图）。
    private readonly HashSet<long> avatarApplyInFlight = new();
    // 弹窗路径上一轮头像候选（按账号），与本轮相同且等满确认时间才落盘，
    // 避免把页面先渲染的默认头像存成账号头像。
    private readonly Dictionary<long, string> popupAvatarCandidate = new();
    // 额度抓取进行中标记与上次抓取时间（10 秒防重复，点进账号刷新）。
    private readonly HashSet<long> quotaProbeInFlight = new();
    private readonly Dictionary<long, long> quotaProbeAt = new();
    private readonly string profilesRoot;
    private readonly string avatarDirectory;
    private readonly string appDataDir;
    private readonly string startUrl;
    private readonly DispatcherTimer toastTimer;
    private readonly DispatcherTimer idleSuspendTimer;
    private CancellationTokenSource? transition;
    private AppUpdateHelper.ReleaseInfo? latestRelease;
    private bool checkingUpdate;
    private bool isDarkTheme;
    private ThemePalette palette = ThemePalette.Light;
    private string sidebarBackgroundId = Appearance.DefaultBackgroundId;
    private string avatarRailSize = "small";

    /// <summary>头像栏档位规格：栏宽、头像边长、单项高度、是否显示名字与名字字号。小档为原尺寸。</summary>
    private (double RailWidth, double Tile, double ItemHeight, bool ShowName, double NameFont) AvatarRailSpec
        => avatarRailSize switch
        {
            "medium" => (76, 48, 74, true, 11),
            "large" => (96, 64, 94, true, 12),
            _ => (56, 36, 46, false, 11),
        };
    // 侧栏专用配色：随背景深浅切换（浅渐变深字、深背景白字），与主区主题独立。
    private Brush sbForeground = Appearance.Solid("#1D1D1F");
    private Brush sbSecondary = Appearance.Solid("#424245");
    private Brush sbMuted = Appearance.Solid("#6E6E73");
    private Brush sbRowBg = Appearance.Solid("#FFFFFF", 0x99);
    private Brush sbRowActiveBg = Brushes.White;
    private Brush sbButtonBg = Appearance.Solid("#FFFFFF", 0xB3);
    private Brush sbBorder = Appearance.Solid("#1D1D1F", 0x1F);
    private Brush sbAccent = Appearance.Solid("#0066CC");
    private long splashShownAt;
    private long editId = -1;
    private long confirmDelId = -1;
    private bool fullscreen;
    private WindowState preFullscreenState = WindowState.Normal;
    private bool probingDisk;
    private bool probeDiskDirty;
    private bool closing;
    private bool closed;
    private bool drawerManuallyExpanded;
    private bool sidebarHidden;
    private bool drawerAutoCollapsed;
    private TextBox? renameInput;

    public MainWindow() : this(null, null, AccountWebHost.StartUrl) { }

    internal MainWindow(string? dataDirectory, string? profilesDirectory, string initialUrl)
    {
        profilesRoot = Path.GetFullPath(profilesDirectory ?? AccountWebHost.ProfilesRoot);
        startUrl = initialUrl;
        InitializeComponent();
        var appDir = dataDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MuseLauncher");
        appDataDir = appDir;
        avatarDirectory = Path.Combine(appDir, "Avatars");
        store = new AccountsStore(new FileKeyValueStore(Path.Combine(appDir, "accounts.json")),
            id => Directory.Exists(ProfilePath(id)));
        Strings.SetLanguage(store.GetLanguage());
        isDarkTheme = store.IsDarkTheme();
        AvatarStore.AnimationEnabled = store.IsAnimatedAvatarEnabled();
        avatarRailSize = store.GetAvatarRailSize();
        Rail.Width = AvatarRailSpec.RailWidth;
        sidebarBackgroundId = store.GetSidebarBackground();
        if (!Appearance.IsKnownBackground(sidebarBackgroundId))
            sidebarBackgroundId = Appearance.DefaultBackgroundId;
        drawerManuallyExpanded = store.IsSidebarExpanded();
        palette = ThemePalette.For(isDarkTheme);
        ApplyLanguage();
        ApplyThemeVisuals();
        UpdateSidebarLayout(animate: false);
        VersionBadgeText.Text = "v" + UpdateService.CurrentVersion;

        sessions = new SessionCoordinator<AccountWebHost, BrowserSessionConfiguration>(MaxAliveWebviews,
            CreateWebViewAsync, host => host.DisposeAsync().AsTask());
        toastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.2) };
        toastTimer.Tick += (_, _) => { toastTimer.Stop(); ToastPopup.IsOpen = false; };
        idleSuspendTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(60) };
        idleSuspendTimer.Tick += async (_, _) => await ApplyKeepAliveTiersAsync();
        idleSuspendTimer.Start();

        Closing += OnClosing;
        Activated += (_, _) => ProbeNonAliveSoon();
        Deactivated += (_, _) => { toastTimer.Stop(); ToastPopup.IsOpen = false; };
        Loaded += async (_, _) =>
        {
            CheckStoreNotice();
            RenderAccounts();
            if (store.IsFullscreen()) ApplyFullscreen(true);
            var current = store.GetCurrentId();
            if (current > 0 && viewState.AccountId == null) await SwitchTo(current, animate: true);
            ProbeNonAliveSoon();
            _ = AutoCheckUpdateSoonAsync();
        };
    }

    internal AccountsStore Accounts => store;
    internal IReadOnlyDictionary<long, AccountWebHost> HostedSessions => sessions.Snapshot();
    internal int HostedControlCount => WebContainer.Children.Count;
    internal BrowserViewState DisplayState => viewState;
    internal Task ActivateAccountAsync(long id) => SwitchTo(id, animate: true);

    private string ProfilePath(long id)
    {
        if (id <= 0) throw new ArgumentOutOfRangeException(nameof(id));
        return Path.Combine(profilesRoot, "acct_" + id);
    }

    private void CheckStoreNotice()
    {
        var notice = store.TakeLoadNotice();
        if (notice == "recovered") Toast(Strings.ToastStoreRecoveredFull);
        else if (notice == "corrupt") Toast(Strings.ToastStoreCorruptFull);
    }

    public async void HandleLaunchCommands(string[] args)
    {
        if (closing || credentialTransferBusy || args == null || args.Length == 0) return;
        try
        {
#if DEBUG
            var command = LaunchCommands.Parse(args);
            if (command.StartAccount > 0) await SwitchTo(command.StartAccount, animate: true);
            if (command.HasFullscreen) SetFullscreen(command.Fullscreen);
            if (command.ShowDrawer) OpenDrawer();
            if (command.SearchQuery != null) OpenDrawer(); // 搜索框已去掉，旧参数仅展开侧栏
            if (command.HasOpenConfig)
            {
                var id = command.OpenConfigId > 0 ? command.OpenConfigId : store.GetCurrentId();
                await OpenConfigAsync(id);
            }
            if (command.AddAccount) await AddAccountAsync();
            if (command.HasDelAccount && command.DelAccountId > 0) await DeleteAccountAsync(command.DelAccountId);
            if (command.DumpAuth) await DumpAuthStateAsync();
#else
            var command = LaunchCommands.ParseSafeNavigation(args);
            if (command.StartAccount > 0) await SwitchTo(command.StartAccount, animate: true);
            if (command.HasFullscreen) SetFullscreen(command.Fullscreen);
#endif
        }
        catch (Exception ex) { ReportOperationFailure(Strings.ToastLaunchArgFailed, ex); }
    }

#if DEBUG
    private async Task DumpAuthStateAsync()
    {
        foreach (var account in store.All())
        {
            if (!sessions.Snapshot().TryGetValue(account.Id, out var host)) continue;
            try
            {
                var names = await host.GetMuseCookieNamesAsync();
                var keys = await host.EvalAuthStateAsync();
                Log.I("MuseAuth", $"acct={account.Id} cookieNames=[{string.Join(' ', names)}] keys={keys}");
            }
            catch (Exception ex) { Log.I("MuseAuth", $"acct={account.Id} unavailable={ex.GetType().Name}"); }
        }
        Toast(Strings.F(nameof(Strings.ToastCookieDumpFmt), Log.FilePath));
    }
#endif

    // ---------- 语言切换 ----------

    private string SetLanguage(string languagePref)
    {
        var normalized = LanguageHelper.Normalize(languagePref);
        if (closing) return store.GetLanguage();
        try { store.SetLanguage(normalized); }
        catch (Exception ex) { ReportOperationFailure(Strings.ToastLanguageSaveFailed, ex); return store.GetLanguage(); }

        Strings.SetLanguage(normalized);
        ApplyLanguage();
        RenderAccounts();
        Toast(Strings.ToastLanguageChanged);
        return normalized;
    }

    private void ApplyLanguage()
    {
        Title = Strings.AppName;
        SidebarEdgeTrigger.ToolTip = Strings.CdShowSidebar;
        BtnRailExpand.ToolTip = Strings.CdExpand;
        BtnRailTheme.ToolTip = Strings.CdToggleTheme;
        BtnFullscreen.ToolTip = Strings.CdFullscreen;
        BtnRailAdd.ToolTip = Strings.CdAdd;
        BtnRailSettings.ToolTip = Strings.CdGlobalSettings;

        DrawerTitleText.Text = Strings.DrawerTitle;
        BtnHideSidebar.ToolTip = Strings.CdHideSidebar;
        BtnCollapse.ToolTip = Strings.CdCollapse;
        BtnDrawerTheme.ToolTip = Strings.CdToggleTheme;

        BtnAddAccount.ToolTip = Strings.AddAccountSub;
        AddCardTitle.Text = Strings.AddAccount;
        BtnGlobalSettings.ToolTip = Strings.CdGlobalSettingsTooltip;
        GlobalSettingsLabel.Text = Strings.GsTitle;
        DrawerFootnoteText.Text = Strings.DrawerFootnoteShort;

        BtnReturnMuse.Content = Strings.NavReturnMuse;
        BtnNavBack.Content = Strings.NavBack;
        BtnOpenExternal.Content = Strings.NavOpenExternal;

        EmptyTitleText.Text = Strings.EmptyTitle;
        EmptySubText.Text = Strings.EmptySub;
        BtnEmptyAdd.Content = Strings.EmptyAdd;
        BtnEmptyImport.Content = Strings.EmptyImport;
        SplashSubText.Text = Strings.SplashSub;
        ErrorTitleText.Text = Strings.ErrorTitle;
        ErrorHintText.Text = Strings.ErrorHint;
        BtnRetry.Content = Strings.ErrorRetry;
    }

    // ---------- 主题切换 ----------

    private void OnToggleThemeClick(object sender, RoutedEventArgs e)
    {
        if (closing) return;
        var next = !isDarkTheme;
        try { store.SetDarkTheme(next); }
        catch (Exception ex) { ReportOperationFailure(Strings.ToastThemeSaveFailed, ex); return; }

        isDarkTheme = next;
        palette = ThemePalette.For(isDarkTheme);
        ApplyThemeVisuals();
        RenderAccounts();
        foreach (var host in sessions.Snapshot().Values)
            _ = host.ApplyThemeAsync(isDarkTheme, syncDom: true);
        Toast(isDarkTheme ? Strings.ToastThemeDark : Strings.ToastThemeLight);
    }

    private static SolidColorBrush FrozenBrush(uint argb)
    {
        var brush = new SolidColorBrush(Color.FromArgb(
            (byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb));
        brush.Freeze();
        return brush;
    }

    private void ApplyThemeVisuals()
    {
        Background = palette.WindowBg;
        ApplySidebarBackground();
        DrawerContent.Background = Brushes.Transparent;
        MainAreaGrid.Background = palette.SurfaceBg;
        WebContainer.Background = palette.SurfaceBg;
        EmptyState.Background = palette.SurfaceBg;
        Splash.Background = palette.SplashOverlayBg;
        ErrorOverlay.Background = palette.SurfaceBg;

        // Lucide 矢量图标（不依赖图标字体）；夜间显示太阳(切日间)，日间显示月亮(切夜间)
        var themeIcon = isDarkTheme ? "sun" : "moon";
        BtnRailExpand.Content = LucideIcons.Create("menu", 19, sbSecondary);
        BtnRailTheme.Content = LucideIcons.Create(themeIcon, 19, sbSecondary);
        BtnFullscreen.Content = LucideIcons.Create("maximize", 18, sbSecondary);
        BtnRailSettings.Content = LucideIcons.Create("settings", 19, sbSecondary);
        BtnRailAdd.Content = LucideIcons.Create("plus", 19, sbAccent);
        BtnHideSidebar.Content = LucideIcons.Create("panel-left-close", 17, sbSecondary);
        BtnCollapse.Content = LucideIcons.Create("chevron-left", 17, sbSecondary);
        BtnDrawerTheme.Content = LucideIcons.Create(themeIcon, 17, sbSecondary);
        AddCardPlusHost.Content = LucideIcons.Create("plus", 13, sbAccent);
        SortIconHost.Content = LucideIcons.Create("arrow-up-down", 14, sbSecondary);
        SortLabel.Text = Strings.SortAccounts;
        GlobalSettingsIconHost.Content = LucideIcons.Create("settings", 16, sbSecondary);
        IconLockHost.Content = LucideIcons.Create("lock", 13, sbMuted);

        // 全局菜单配色随主题（App.xaml 的 DynamicResource）
        var res = Application.Current.Resources;
        res["MenuBg"] = palette.DrawerBg;
        res["MenuBorder"] = palette.BorderBrush;
        res["MenuFg"] = palette.Foreground;
        res["MenuHoverBg"] = palette.RowActiveBg;
        res["MenuSeparator"] = palette.BorderBrush;

        // 全局滚动条滑块随主题：浅色半透明黑、深色半透明白（悬停/拖动加深）
        res["ScrollThumb"] = FrozenBrush(isDarkTheme ? 0x4DFFFFFFu : 0x38000000u);
        res["ScrollThumbHover"] = FrozenBrush(isDarkTheme ? 0x73FFFFFFu : 0x66000000u);
        res["ScrollThumbPressed"] = FrozenBrush(isDarkTheme ? 0x99FFFFFFu : 0x80000000u);

        DrawerTitleText.Foreground = sbForeground;
        AccCount.Foreground = sbMuted;
        BtnHideSidebar.Background = sbButtonBg;
        BtnCollapse.Background = sbButtonBg;
        BtnDrawerTheme.Background = sbButtonBg;

        DrawerBottomDock.BorderBrush = sbBorder;
        BtnAddAccount.Background = sbButtonBg;
        BtnSortAccounts.Background = sbButtonBg;
        SortLabel.Foreground = sbForeground;
        AddCardIconBg.Background = sbRowBg;
        AddCardTitle.Foreground = sbAccent;
        AddCardSub.Foreground = sbMuted;

        BtnEmptyAdd.Background = palette.Accent;
        BtnEmptyAdd.Foreground = Brushes.White;
        BtnRetry.Background = palette.Accent;
        BtnRetry.Foreground = Brushes.White;
        BtnEmptyImport.Background = palette.ButtonBg;
        BtnEmptyImport.Foreground = palette.Foreground;
        BtnGlobalSettings.Background = sbButtonBg;
        BtnGlobalSettings.Foreground = sbForeground;
        GlobalSettingsBadge.Foreground = sbAccent;
        DrawerFootnoteText.Foreground = sbMuted;
        VersionBadgeText.Foreground = sbMuted;

        ExternalNavBar.Background = palette.ExternalBarBg;
        ExternalNavBar.BorderBrush = palette.BorderBrush;
        BtnReturnMuse.Background = palette.Accent;
        BtnReturnMuse.Foreground = Brushes.White;
        BtnNavBack.Background = palette.ButtonBg;
        BtnNavBack.Foreground = palette.Foreground;
        BtnOpenExternal.Background = palette.ButtonBg;
        BtnOpenExternal.Foreground = palette.Foreground;
        ExternalHostText.Foreground = palette.MutedText;
        PageProgressBar.Foreground = palette.Accent;

        EmptyLogoBorder.Background = palette.Accent;
        EmptyLogoText.Foreground = Brushes.White;
        EmptyLogoText.Opacity = 1;
        EmptyTitleText.Foreground = palette.Foreground;
        EmptySubText.Foreground = palette.MutedText;

        SplashName.Foreground = palette.Foreground;
        SplashSubText.Foreground = palette.MutedText;
        SplashProgress.Foreground = palette.Accent;
        SplashProgress.Background = palette.BorderBrush;

        ErrorBadge.Background = palette.ErrorBadgeBg;
        ErrorBadgeText.Foreground = palette.ErrorBadgeFg;
        ErrorTitleText.Foreground = palette.Foreground;
        ErrorMsg.Foreground = palette.MutedText;
        ErrorHintText.Foreground = palette.MutedText;

        ToastBorder.Background = palette.ToastBg;
        ToastBorder.BorderBrush = palette.ToastBorder;
    }

    /// <summary>应用侧栏背景（渐变/纯色/图片）并按背景深浅切换侧栏文字色；图片失效回退默认渐变。</summary>
    private void ApplySidebarBackground()
    {
        Brush brush;
        bool dark;
        if (sidebarBackgroundId == Appearance.ImageBackgroundId)
        {
            var file = store.GetSidebarBackgroundImage();
            var path = file.Length == 0 ? "" : Path.Combine(appDataDir, "backgrounds", Path.GetFileName(file));
            var image = Appearance.ImageBrush(path);
            if (image != null)
            {
                brush = image;
                dark = isDarkTheme;
                SidebarOverlay.Background = Appearance.Solid(dark ? "#000000" : "#FFFFFF", 0x59);
            }
            else
            {
                var preset = Appearance.FindPreset(Appearance.DefaultBackgroundId)!;
                brush = preset.CreateBrush();
                dark = preset.Dark;
                SidebarOverlay.Background = Brushes.Transparent;
            }
        }
        else
        {
            var preset = Appearance.FindPreset(sidebarBackgroundId)
                ?? Appearance.FindPreset(Appearance.DefaultBackgroundId)!;
            brush = preset.CreateBrush();
            dark = preset.Dark;
            SidebarOverlay.Background = Brushes.Transparent;
        }
        SidebarBorder.Background = brush;
        if (dark)
        {
            sbForeground = Brushes.White;
            sbSecondary = Appearance.Solid("#E5E7EB");
            sbMuted = Appearance.Solid("#C7C7CC");
            sbRowBg = Appearance.Solid("#FFFFFF", 0x26);
            sbRowActiveBg = Brushes.White;
            sbButtonBg = Appearance.Solid("#FFFFFF", 0x33);
            sbBorder = Appearance.Solid("#FFFFFF", 0x33);
            sbAccent = Appearance.Solid("#0A84FF");
        }
        else
        {
            sbForeground = Appearance.Solid("#1D1D1F");
            sbSecondary = Appearance.Solid("#424245");
            sbMuted = Appearance.Solid("#6E6E73");
            sbRowBg = Appearance.Solid("#FFFFFF", 0x99);
            sbRowActiveBg = Brushes.White;
            sbButtonBg = Appearance.Solid("#FFFFFF", 0xB3);
            sbBorder = Appearance.Solid("#1D1D1F", 0x1F);
            sbAccent = Appearance.Solid("#0066CC");
        }
        SidebarBorder.BorderBrush = sbBorder;
        SidebarEdgeTrigger.Background = sbAccent;
    }

    private string SetSidebarBackground(string id)
    {
        if (!Appearance.IsKnownBackground(id)) id = Appearance.DefaultBackgroundId;
        try { store.SetSidebarBackground(id); }
        catch (Exception ex) { ReportOperationFailure(Strings.GsBackgroundTitle, ex); return sidebarBackgroundId; }
        sidebarBackgroundId = id;
        ApplyThemeVisuals();
        RenderAccounts();
        return sidebarBackgroundId;
    }

    /// <summary>选择背景图片：复制到数据目录 backgrounds，持久化后立即应用。取消/失败返回当前 id。</summary>
    private string PickSidebarBackgroundImage()
    {
        var dialog = new OpenFileDialog
        {
            Title = Strings.GsBackgroundPickImage,
            Filter = Strings.ConfigAvatarDialogFilter,
            CheckFileExists = true,
            Multiselect = false,
        };
        if (dialog.ShowDialog(this) != true) return sidebarBackgroundId;
        try
        {
            var extension = AccountConfigTransfer.NormalizeAvatarExtension(Path.GetExtension(dialog.FileName));
            if (extension.Length == 0)
                throw new InvalidDataException(Strings.ConfigAvatarInvalidType);
            if (new FileInfo(dialog.FileName).Length > 10 * 1024 * 1024)
                throw new InvalidDataException(Strings.ConfigAvatarTooLarge);
            var dir = Path.Combine(appDataDir, "backgrounds");
            Directory.CreateDirectory(dir);
            var name = "bg-" + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + extension;
            File.Copy(dialog.FileName,
                AccountConfigTransfer.ResolvePathWithinDirectory(dir, name), overwrite: true);
            store.SetSidebarBackgroundImage(name);
            return SetSidebarBackground(Appearance.ImageBackgroundId);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            Toast(Strings.F(nameof(Strings.ConfigAvatarReadFailedFmt), ex.Message));
            return sidebarBackgroundId;
        }
    }

    /// <summary>一键导出诊断包：脱敏日志 + 版本/环境信息打包 zip（不含账号、代理与 Cookie）。</summary>
    private void ExportDiagnostics()
    {
        try
        {
            var dialog = new SaveFileDialog
            {
                Title = Strings.GsDiagnosticsTitle,
                Filter = "Zip (*.zip)|*.zip",
                FileName = $"MuseLauncher-diagnostics-{DateTime.Now:yyyyMMdd-HHmmss}.zip",
            };
            if (dialog.ShowDialog(this) != true) return;
            using var archive = ZipFile.Open(dialog.FileName, ZipArchiveMode.Create);
            var info = new StringBuilder()
                .AppendLine($"version={UpdateService.CurrentVersion}")
                .AppendLine($"assembly={Assembly.GetExecutingAssembly().GetName().Version}")
                .AppendLine($"os={Environment.OSVersion}")
                .AppendLine($"runtime={Environment.Version}")
                .AppendLine($"accounts={store.All().Count}")
                .AppendLine($"exportedAt={DateTimeOffset.Now:O}")
                .ToString();
            var infoEntry = archive.CreateEntry("info.txt");
            using (var writer = new StreamWriter(infoEntry.Open())) writer.Write(info);
            if (File.Exists(Log.FilePath))
            {
                // 导出前再脱敏一遍，覆盖旧版本写入的未脱敏行。
                var redacted = Log.Redact(File.ReadAllText(Log.FilePath));
                var logEntry = archive.CreateEntry("log.txt");
                using var writer = new StreamWriter(logEntry.Open());
                writer.Write(redacted);
            }
            Toast(Strings.F(nameof(Strings.GsDiagnosticsDoneFmt), dialog.FileName));
        }
        catch (Exception ex)
        {
            Log.I("App", "diagnostics export failed: " + ex.GetType().Name);
            Toast(Strings.GsDiagnosticsFailed);
        }
    }

    private void OnOpenGlobalSettingsClick(object sender, RoutedEventArgs e)
    {
        if (closing) return;
        var hasUpdate = latestRelease != null
            && AppUpdateHelper.IsNewerVersion(latestRelease.VersionName, UpdateService.CurrentVersion);
        var dialog = new GlobalSettingsWindow(
            isDarkTheme,
            store.GetLanguage(),
            store.GetDownloadDirectory(),
            UpdateService.CurrentVersion,
            hasUpdate,
            toggleTheme: () => { OnToggleThemeClick(this, new RoutedEventArgs()); return isDarkTheme; },
            setLanguage: SetLanguage,
            pickDownloadDir: PickDownloadDirectory,
            resetDownloadDir: ResetDownloadDirectory,
            openCredentials: () => OnCredentialsClick(this, new RoutedEventArgs()),
            exportDiagnostics: ExportDiagnostics,
            checkUpdate: () => OnCheckUpdateClick(this, new RoutedEventArgs()),
            sidebarBackground: sidebarBackgroundId,
            setSidebarBackground: SetSidebarBackground,
            pickSidebarBackgroundImage: PickSidebarBackgroundImage,
            animatedAvatar: store.IsAnimatedAvatarEnabled(),
            toggleAnimatedAvatar: () =>
            {
                var enabled = !store.IsAnimatedAvatarEnabled();
                try { store.SetAnimatedAvatarEnabled(enabled); } catch (Exception) { }
                AvatarStore.AnimationEnabled = enabled;
                RenderAccounts();
                return enabled;
            },
            avatarRailSize: avatarRailSize,
            setAvatarRailSize: size =>
            {
                avatarRailSize = size is "medium" or "large" ? size : "small";
                try { store.SetAvatarRailSize(avatarRailSize); } catch (Exception) { }
                UpdateSidebarLayout();
                RenderAccounts();
                return avatarRailSize;
            })
        { Owner = this };
        dialog.ShowDialog();
    }

    // ---------- 下载目录 & 在线更新 ----------

    private string PickDownloadDirectory()
    {
        var dialog = new OpenFolderDialog
        {
            Title = Strings.DialogPickDownloadTitle,
        };
        var current = store.GetDownloadDirectory();
        if (!string.IsNullOrEmpty(current) && Directory.Exists(current))
            dialog.InitialDirectory = current;
        if (dialog.ShowDialog(this) != true || string.IsNullOrWhiteSpace(dialog.FolderName))
            return current;
        try
        {
            store.SetDownloadDirectory(dialog.FolderName);
            foreach (var host in sessions.Snapshot().Values)
                host.ApplyDownloadDirectory(dialog.FolderName);
            Toast(Strings.F(nameof(Strings.ToastDownloadDirSetFmt), dialog.FolderName));
            return dialog.FolderName;
        }
        catch (Exception ex)
        {
            ReportOperationFailure(Strings.ToastDownloadDirSaveFailed, ex);
            return current;
        }
    }

    private string ResetDownloadDirectory()
    {
        if (string.IsNullOrEmpty(store.GetDownloadDirectory())) return "";
        try
        {
            store.SetDownloadDirectory("");
            Toast(Strings.ToastDownloadDirReset);
            return "";
        }
        catch (Exception ex)
        {
            ReportOperationFailure(Strings.ToastDownloadDirResetFailed, ex);
            return store.GetDownloadDirectory();
        }
    }

    /// <summary>更新检查/下载借用的代理及其 ForceProxy 标记（强制代理时不回退直连）。</summary>
    private (string? Proxy, bool ForceProxy) GetActiveAccountProxySettings()
    {
        var current = store.FindById(store.GetCurrentId());
        if (!string.IsNullOrWhiteSpace(current?.Proxy)) return (current.Proxy, current.ForceProxy);
        var fallback = store.All().FirstOrDefault(a => !string.IsNullOrWhiteSpace(a.Proxy));
        return (fallback?.Proxy, fallback?.ForceProxy == true);
    }

    private async Task AutoCheckUpdateSoonAsync()
    {
        try
        {
            _ = Task.Run(UpdateService.CleanupOldUpdateArtifacts);
            await Task.Delay(TimeSpan.FromSeconds(3), lifetime.Token);
            if (closing) return;
            var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (!AppUpdateHelper.ShouldAutoCheck(store.GetLastUpdateCheckAt(), nowMs)) return;

            var proxySettings = GetActiveAccountProxySettings();
            var release = await UpdateService.FetchLatestReleaseAsync(
                proxySettings.Proxy, lifetime.Token, proxySettings.ForceProxy);
            if (closing) return;
            try { store.SetLastUpdateCheckAt(nowMs); } catch { }
            if (release != null && AppUpdateHelper.IsNewerVersion(release.VersionName, UpdateService.CurrentVersion))
            {
                latestRelease = release;
                RailUpdateDot.Visibility = Visibility.Visible;
                DrawerUpdateDot.Visibility = Visibility.Visible;
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Log.I("Update", "auto check skipped: " + ex.GetType().Name); }
    }

    private async void OnCheckUpdateClick(object sender, RoutedEventArgs e)
    {
        if (closing || checkingUpdate) return;
        if (latestRelease != null && AppUpdateHelper.IsNewerVersion(latestRelease.VersionName, UpdateService.CurrentVersion))
        {
            ShowUpdateDialog(latestRelease);
            return;
        }
        checkingUpdate = true;
        Toast(Strings.ToastUpdateChecking);
        try
        {
            var proxySettings = GetActiveAccountProxySettings();
            var release = await UpdateService.FetchLatestReleaseAsync(
                proxySettings.Proxy, lifetime.Token, proxySettings.ForceProxy);
            if (closing) return;
            try { store.SetLastUpdateCheckAt(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()); } catch { }
            if (release == null)
            {
                Toast(Strings.ToastUpdateFetchFailed);
                return;
            }
            if (AppUpdateHelper.IsNewerVersion(release.VersionName, UpdateService.CurrentVersion))
            {
                latestRelease = release;
                RailUpdateDot.Visibility = Visibility.Visible;
                DrawerUpdateDot.Visibility = Visibility.Visible;
                ShowUpdateDialog(release);
            }
            else
            {
                RailUpdateDot.Visibility = Visibility.Collapsed;
                DrawerUpdateDot.Visibility = Visibility.Collapsed;
                Toast(Strings.F(nameof(Strings.ToastUpdateLatestFmt), UpdateService.CurrentVersion));
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Log.I("Update", "manual check failed: " + ex.GetType().Name);
            Toast(Strings.ToastUpdateCheckFailed);
        }
        finally { checkingUpdate = false; }
    }

    private void ShowUpdateDialog(AppUpdateHelper.ReleaseInfo release)
    {
        var proxySettings = GetActiveAccountProxySettings();
        var dialog = new UpdateDialogWindow(
            release, UpdateService.CurrentVersion, proxySettings.Proxy,
            store.GetDownloadDirectory(), palette, proxySettings.ForceProxy)
        { Owner = this };
        dialog.ShowDialog();
        if (dialog.UpgradeLaunched)
        {
            Close();
        }
    }

    // ---------- 后台内存保活分档（活跃/闲置低内存/深度挂起） ----------

    private async Task ApplyKeepAliveTiersAsync()
    {
        if (closing) return;
        var current = sessions.Current;
        var snapshot = sessions.Snapshot();
        var now = Environment.TickCount64;
        foreach (var (id, host) in snapshot)
        {
            if (closing) return;
            var isCurrent = ReferenceEquals(current, host);
            // 额度/头像/邮箱探针进行中视为忙碌：只降闲置档，绝不深度挂起，
            // 否则挂起期间脚本不执行，抓取会悬空或失败。
            var busy = host.IsBusyInBackground
                || quotaProbeInFlight.Contains(id)
                || emailProbeInFlight.Contains(id)
                || avatarApplyInFlight.Contains(id);
            var tier = IdleSuspendPolicy.DecideTier(
                new IdleSuspendPolicy.SessionActivity(
                    id, isCurrent, host.IsSuspended, busy, host.LastActiveAt), now);
            if (!isCurrent && tier == IdleSuspendPolicy.KeepAliveTier.Active
                && host.KeepAliveTier == IdleSuspendPolicy.KeepAliveTier.Active)
                continue; // 保活窗口内的后台账号不动，避免每分钟空转调用
            if (!isCurrent || tier != host.KeepAliveTier)
                await host.ApplyKeepAliveTierAsync(tier);
        }
    }

    // ---------- 全屏 ----------

    private void SetFullscreen(bool value)
    {
        if (fullscreen == value || closing) return;
        try { store.SetFullscreen(value); ApplyFullscreen(value); }
        catch (Exception ex) { ReportOperationFailure(Strings.ToastFullscreenSaveFailed, ex); }
    }

    private void ApplyFullscreen(bool value)
    {
        fullscreen = value;
        if (value)
        {
            preFullscreenState = WindowState;
            WindowStyle = WindowStyle.None;
            WindowState = WindowState.Maximized;
        }
        else
        {
            WindowStyle = WindowStyle.SingleBorderWindow;
            WindowState = preFullscreenState;
        }
        UpdateSidebarLayout();
    }

    private void UpdateSidebarLayout(bool animate = true)
    {
        double target;
        if (fullscreen)
        {
            target = 0;
            Rail.Visibility = Visibility.Collapsed;
            DrawerContent.Visibility = Visibility.Collapsed;
            SidebarEdgeTrigger.Visibility = Visibility.Collapsed;
        }
        else if (sidebarHidden)
        {
            target = 4;
            Rail.Visibility = Visibility.Collapsed;
            DrawerContent.Visibility = Visibility.Collapsed;
            SidebarEdgeTrigger.Visibility = Visibility.Visible;
        }
        else if (drawerManuallyExpanded && !drawerAutoCollapsed)
        {
            // 同一侧栏加宽显示账号列表，不再与头像栏并排。
            target = 274;
            Rail.Visibility = Visibility.Collapsed;
            DrawerContent.Visibility = Visibility.Visible;
            SidebarEdgeTrigger.Visibility = Visibility.Collapsed;
        }
        else
        {
            target = AvatarRailSpec.RailWidth;
            Rail.Width = AvatarRailSpec.RailWidth;
            Rail.Visibility = Visibility.Visible;
            DrawerContent.Visibility = Visibility.Collapsed;
            SidebarEdgeTrigger.Visibility = Visibility.Collapsed;
        }
        if (!animate || !IsLoaded || Math.Abs(SidebarBorder.Width - target) < 0.5)
        {
            SidebarBorder.BeginAnimation(WidthProperty, null);
            SidebarBorder.Width = target;
            return;
        }
        var animation = new DoubleAnimation(target, TimeSpan.FromMilliseconds(180))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        SidebarBorder.BeginAnimation(WidthProperty, animation);
    }

    // ---------- WebView2 生命周期与外链栏 ----------

    private async Task<AccountWebHost> CreateWebViewAsync(
        long id, BrowserSessionConfiguration configuration, CancellationToken cancellationToken)
    {
        var host = await AccountWebHost.CreateAsync(id, configuration,
            control => WebContainer.Children.Add(control), cancellationToken,
            isDarkTheme: isDarkTheme, downloadDirectory: store.GetDownloadDirectory());
        try
        {
            if (PendingCredentials.Exists(configuration.ProfileDirectory!))
            {
                try
                {
                    var imported = PendingCredentials.Read(configuration.ProfileDirectory!);
                    var restored = await host.RestoreMuseCookiesAsync(imported.Cookies);
                    if (!restored) Toast(Strings.ToastImportedCookieExpired);
                }
                catch (Exception)
                {
                    Toast(Strings.ToastImportedCookieFailed);
                }
            }
            // 被取消的 host 会销毁；保留 pending，供下次激活恢复 session Cookie。
            cancellationToken.ThrowIfCancellationRequested();
            host.NavigationStarting += OnNavigationStarting;
            host.NavigationCompleted += OnNavigationCompleted;
            host.RendererFailed += OnRendererFailed;
            host.CurrentUrlChanged += OnCurrentUrlChanged;
            host.DownloadCompleted += OnAccountDownloadCompleted;
            host.ProfileCandidatesFound += OnPopupProfileCandidates;
            host.ProfileIdentityProvider = () =>
            {
                var a = store.FindById(id);
                return (a?.Name ?? "", a?.Email ?? "");
            };
            return host;
        }
        catch
        {
            await host.DisposeAsync();
            throw;
        }
    }

    private void RefreshVisibleState()
    {
        var current = sessions.Current;
        foreach (var entry in sessions.Snapshot())
        {
            var show = !credentialTransferBusy && viewState.CanShowWebView && viewState.AccountId == entry.Key
                && ReferenceEquals(current, entry.Value) && sessions.IsCurrent(entry.Key, entry.Value);
            entry.Value.SetVisible(show);
        }
        Splash.Visibility = viewState.SplashVisible ? Visibility.Visible : Visibility.Collapsed;
        ErrorOverlay.Visibility = viewState.Error != null ? Visibility.Visible : Visibility.Collapsed;
        ErrorMsg.Text = viewState.Error ?? "";
        RefreshNavigationChrome();
    }

    private void RefreshNavigationChrome()
    {
        var current = sessions.Current;
        var canShow = viewState.CanShowWebView && current != null && !current.IsDisposed;
        PageProgressBar.Visibility = canShow && current!.IsNavigating && !viewState.SplashVisible
            ? Visibility.Visible : Visibility.Collapsed;

        if (canShow && MuseUrlHelper.IsExternalPage(current!.CurrentUrl))
        {
            ExternalNavBar.Visibility = Visibility.Visible;
            ExternalHostText.Text = MuseUrlHelper.DisplayHost(current.CurrentUrl);
            BtnNavBack.IsEnabled = current.CanGoBack;
        }
        else
        {
            ExternalNavBar.Visibility = Visibility.Collapsed;
        }
    }

    private void OnAccountDownloadCompleted(AccountWebHost host, string resultPath)
    {
        if (closing) return;
        Log.I("MuseWebview", $"download completed id={host.AccountId} file={Path.GetFileName(resultPath)}");
    }

    private void OnCurrentUrlChanged(AccountWebHost host, string url)
    {
        if (closing) return;
        if (!sessions.IsCurrent(host.AccountId, host)) return;
        RefreshNavigationChrome();
    }

    private void OnReturnMuseClick(object sender, RoutedEventArgs e)
    {
        if (sessions.Current is not { IsDisposed: false } host) return;
        try { host.Navigate(startUrl); }
        catch (Exception ex) { ReportOperationFailure(Strings.ToastReturnMuseFailed, ex); }
    }

    private void OnNavBackClick(object sender, RoutedEventArgs e)
    {
        if (sessions.Current is not { CanGoBack: true } host) return;
        try { host.GoBack(); }
        catch (Exception ex) { ReportOperationFailure(Strings.ToastNavBackFailed, ex); }
    }

    private void OnOpenExternalClick(object sender, RoutedEventArgs e)
    {
        if (sessions.Current is { IsDisposed: false } host && !string.IsNullOrEmpty(host.CurrentUrl))
            App.TryOpenUrl(host.CurrentUrl);
    }

    private void OnNavigationStarting(AccountWebHost host)
    {
        if (!sessions.IsCurrent(host.AccountId, host) || closing) return;
        viewState.SetError(host.AccountId, viewState.Version, null);
        RefreshVisibleState();
    }

    private void OnNavigationCompleted(AccountWebHost host, bool success, string? error)
    {
        if (!sessions.IsRegistered(host.AccountId, host) || closing || credentialTransferBusy) return;
        if (success) recoveryAttempts.Remove(host.AccountId);
        if (sessions.IsCurrent(host.AccountId, host))
        {
            var version = viewState.Version;
            viewState.SetError(host.AccountId, version, success ? null : error ?? Strings.ErrorGeneric);
            if (success) _ = HideSplashAfterDelayAsync(host.AccountId, version,
                Math.Max(0, MinSplashMs - (Environment.TickCount64 - splashShownAt)));
            RefreshVisibleState();
        }
        _ = ProbeAliveAsync(host, emailProbe: success);
    }

    private async void OnRendererFailed(AccountWebHost host)
    {
        if (closing || !sessions.IsRegistered(host.AccountId, host)) return;
        if (credentialTransferBusy)
        {
            credentialTransferFailures.Add(host);
            return;
        }
        var wasCurrent = sessions.IsCurrent(host.AccountId, host);
        var version = viewState.Version;
        try
        {
            if (!await sessions.InvalidateAsync(host.AccountId, host)) return;
            if (!wasCurrent || !viewState.Matches(host.AccountId, version) || closing) return;
            var attempts = recoveryAttempts.GetValueOrDefault(host.AccountId) + 1;
            recoveryAttempts[host.AccountId] = attempts;
            if (attempts > 2)
            {
                viewState.SetError(host.AccountId, version, Strings.ToastBrowserExitLoop);
                RefreshVisibleState();
                return;
            }
            Toast(Strings.ToastBrowserRebuilding);
            await SwitchTo(host.AccountId, animate: true);
        }
        catch (Exception ex)
        {
            if (viewState.Matches(host.AccountId, version))
            {
                viewState.SetError(host.AccountId, version, Strings.ToastBrowserReleaseFailed);
                RefreshVisibleState();
            }
            ReportOperationFailure(Strings.ToastBrowserRecoverFailed, ex);
        }
    }

    private async Task SwitchTo(long id, bool animate, bool reload = false)
    {
        if (closing || credentialTransferBusy || changingAccounts.Contains(id)) return;
        var account = store.FindById(id);
        if (account == null) return;
        try { store.SetCurrent(id); }
        catch (Exception ex) { ReportOperationFailure(Strings.ToastCurrentSaveFailed, ex); return; }

        transition?.Cancel();
        transition?.Dispose();
        transition = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        var hasWarmHost = sessions.Snapshot().TryGetValue(id, out var warmHost)
            && !warmHost.IsDisposed && warmHost.HasNavigated && !warmHost.Errored;
        var version = viewState.Begin(id, showSplash: animate || !hasWarmHost);
        splashShownAt = Environment.TickCount64;
        SplashName.Text = account.Name;
        var splashIndex = store.All().ToList().FindIndex(a => a.Id == account.Id);
        SplashTileHost.Child = AvatarStore.MakeAvatarTile(54, account.Avatar, account.AvatarImage, palette,
            account.Color, Math.Max(0, splashIndex));
        RenderAccounts();
        RefreshVisibleState();
        _ = HideSplashAfterDelayAsync(id, version, SplashTimeoutMs);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(transition.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(45));
            var host = await sessions.ActivateAsync(id,
                new BrowserSessionConfiguration(account.Proxy, account.ForceProxy, ProfilePath(id)), timeout.Token);
            if (!viewState.Matches(id, version) || closing || credentialTransferBusy) return;
            if (host == null)
            {
                viewState.SetError(id, version, Strings.ToastHostCreateTimeout);
                RefreshVisibleState();
                return;
            }
            // 只有协调器确认激活成功后才消费 pending；删除失败时禁止导航，避免重放旧凭证。
            try { PendingCredentials.Delete(ProfilePath(id)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                viewState.SetError(id, version, Strings.ToastPendingCredCleanupFailed);
                RefreshVisibleState();
                return;
            }
            host.ResumeIfSuspended();
            host.TouchActivity();
                viewState.BindHost(id, version);
            viewState.SetError(id, version, null);
            RefreshVisibleState();
            if (!host.HasNavigated) host.Navigate(startUrl);
            else if (host.Errored || reload) host.Reload();
            else _ = HideSplashAfterDelayAsync(id, version,
                animate ? Math.Max(0, MinSplashMs - (Environment.TickCount64 - splashShownAt)) : 0);
            _ = ProbeAliveAsync(host, emailProbe: true);
        }
        catch (Exception ex)
        {
            if (viewState.Matches(id, version))
            {
                viewState.SetError(id, version, ex is FormatException ? ex.Message
                    : Strings.ToastHostCreateFailed);
                RefreshVisibleState();
            }
            Log.I("MuseWebview", $"creation failed id={id} type={ex.GetType().Name}");
        }
    }

    private async Task HideSplashAfterDelayAsync(long id, long version, long milliseconds)
    {
        var token = transition?.Token ?? lifetime.Token;
        try
        {
            await Task.Delay(TimeSpan.FromMilliseconds(milliseconds), token);
            if (!viewState.Matches(id, version)) return;
            if (!viewState.HasHost)
                viewState.SetError(id, version, Strings.ToastHostInitWaiting);
            else viewState.HideSplash(id, version);
            RefreshVisibleState();
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>点添加账号先弹出新增窗口，保存才创建并切换，取消不创建。</summary>
    private async Task AddAccountAsync()
    {
        if (closing || credentialTransferBusy) return;
        try
        {
            var previous = store.FindById(store.GetCurrentId());
            var draft = new Account(0, "")
            {
                Proxy = previous?.Proxy ?? "",
                UndecryptableProxySecret = previous?.UndecryptableProxySecret ?? "",
                ForceProxy = previous?.ForceProxy == true,
            };
            Account? created = null;
            var window = new AccountConfigWindow(draft, updated =>
            {
                created = store.AddNew(updated);
            }, avatarDirectory, palette, isNew: true, accountIndex: store.All().Count) { Owner = this };
            window.ShowDialog();
            RenderAccounts();
            if (!window.Saved || created == null) return;
            editId = confirmDelId = -1;
            await SwitchTo(created.Id, animate: true);
            Toast(string.Format(Strings.ToastCreatedFmt, created.Name));
        }
        catch (Exception ex) { ReportOperationFailure(Strings.ToastAccountCreateFailed, ex); }
    }

    private void CommitRename(long id, TextBox input)
    {
        if (credentialTransferBusy) return;
        var name = input.Text.Trim();
        editId = -1;
        if (string.IsNullOrEmpty(name)) { RenderAccounts(); return; }
        try { store.Rename(id, LimitText(name, 16)); }
        catch (Exception ex) { ReportOperationFailure(Strings.ToastRenameFailed, ex); }
        RenderAccounts();
    }

    private static string LimitText(string value, int count)
    {
        var elements = StringInfo.GetTextElementEnumerator(value);
        var text = new System.Text.StringBuilder();
        for (var index = 0; index < count && elements.MoveNext(); index++) text.Append(elements.GetTextElement());
        return text.ToString();
    }

    private async Task DeleteAccountAsync(long id)
    {
        var existing = store.FindById(id);
        if (closing || credentialTransferBusy || existing == null || !changingAccounts.Add(id)) return;
        try
        {
            if (viewState.AccountId == id)
            {
                transition?.Cancel();
                viewState.Clear();
                RefreshVisibleState();
            }
            await sessions.InvalidateAsync(id);
            // 落盘成功后才删目录，保存失败不会留下“账号仍在、登录数据已删”的状态。
            store.Remove(id);
            AvatarStore.DeleteImage(existing.AvatarImage);
            recoveryAttempts.Remove(id);
            editId = confirmDelId = -1;
            RenderAccounts();
                var removed = await DeleteProfileDirectoryAsync(ProfilePath(id));
            Toast(removed ? Strings.ToastDeleted : Strings.ToastDeleteDirBusy);
        }
        catch (Exception ex) { ReportOperationFailure(Strings.ToastDeleteIncomplete, ex); }
        finally { changingAccounts.Remove(id); }
        if (!closing && store.GetCurrentId() > 0) await SwitchTo(store.GetCurrentId(), animate: true);
        else if (!closing) { viewState.Clear(); RefreshVisibleState(); }
    }

    private static async Task<bool> DeleteProfileDirectoryAsync(string directory)
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                await Task.Run(() => { if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true); });
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt == 4) return false;
                await Task.Delay(300);
            }
        }
        return false;
    }

    private async Task ProbeAliveAsync(AccountWebHost host, bool emailProbe = false)
    {
        try
        {
            var names = await host.GetMuseCookieNamesAsync();
            if (!closing && sessions.IsRegistered(host.AccountId, host))
            {
                var logged = CookieProbe.IsLogged(names);
                UpdateLogged(host.AccountId, logged);
                if (logged)
                {
                    // 每次点进账号（切换/页面加载完成）重新读取登录邮箱并更新显示。
                    if (emailProbe)
                    {
                        _ = TryAutoDetectProfileAsync(host);
                        _ = TryFetchQuotaAsync(host);
                    }
                }
                else ClearEmailWhenLoggedOut(host.AccountId);
            }
        }
        catch (Exception ex) { Log.I("MuseAuth", $"probe unavailable id={host.AccountId} type={ex.GetType().Name}"); }
    }

    /// <summary>检测为未登录：自动邮箱置空，手动值保留，列表显示「未登录」。</summary>
    private void ClearEmailWhenLoggedOut(long id)
    {
        try
        {
            if (store.ClearEmail(id) && editId < 0 && confirmDelId < 0) RenderAccounts();
        }
        catch (Exception ex) { Log.I("MuseAuth", $"email clear failed id={id} type={ex.GetType().Name}"); }
    }

    /// <summary>
    /// 周额度抓取：点进已登录账号时刷新（10 秒防重复），同源接口见 QuotaHelper。
    /// 失败静默保留旧缓存；未登录不抓取、界面不显示额度。
    /// </summary>
    private async Task TryFetchQuotaAsync(AccountWebHost host)
    {
        var id = host.AccountId;
        if (closing || host.IsDisposed) return;
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (quotaProbeAt.TryGetValue(id, out var last) && now - last < 10_000) return;
        if (!quotaProbeInFlight.Add(id)) return;
        quotaProbeAt[id] = now;
        try
        {
            await Task.Delay(1500, lifetime.Token);
            if (closing || host.IsDisposed || !sessions.IsRegistered(id, host)) return;
            if (!MuseUrlHelper.IsMusePage(host.CurrentUrl)) return;
            var raw = await host.EvalQuotaAsync(store.GetQuotaActionId());
            var result = QuotaHelper.Parse(raw);
            if (result == null)
            {
                Log.I("MuseAuth", $"quota fetch failed id={id}");
                return;
            }
            if (result.ActionId.Length > 0) store.SetQuotaActionId(result.ActionId);
            var changed = store.TrySetQuota(id, result);
            Log.I("MuseAuth",
                $"quota fetched id={id} remaining={100 - result.PercentUsed:0}% changed={changed}");
            if (changed && editId < 0 && confirmDelId < 0) RenderAccounts();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Log.I("MuseAuth", $"quota probe unavailable id={id} type={ex.GetType().Name}"); }
        finally { quotaProbeInFlight.Remove(id); }
    }

    /// <summary>
    /// 邮箱与头像自动获取：每次点进账号（切换/页面加载完成）且已登录时重新读取。
    /// 路径顺序：1) 主页面扫描邮箱，头像多轮延迟扫描、候选稳定后才落盘
    /// （页面先渲染默认头像、真实头像随后换上，早期单次扫描会存错默认图）；
    /// 2) 邮箱或头像仍为空（或已存邮箱明显是假片段/@muse.ai）时隐藏 WebView 加载账号中心页面扫描，
    /// 全路径读不到真邮箱则清除假邮箱；
    /// （不显示、不自动点设置）。邮箱手动填写优先不覆盖，非手动每次进入更新；头像手动选择
    /// 不覆盖。全都识别不到保留现值，不打扰用户。弹窗路径见 OnPopupProfileCandidates。
    /// </summary>
    private async Task TryAutoDetectProfileAsync(AccountWebHost host)
    {
        var id = host.AccountId;
        if (closing || credentialTransferBusy || host.IsDisposed) return;
        if (!sessions.IsCurrent(id, host) || !MuseUrlHelper.IsMusePage(host.CurrentUrl)) return;
        if (store.FindById(id) == null) return;
        if (!emailProbeInFlight.Add(id)) { profileProbePending.Add(id); return; }
        try
        {
            // SPA 账号信息可能晚于导航完成渲染，稍等再扫。
            await Task.Delay(1200, lifetime.Token);
            if (closing || host.IsDisposed || !sessions.IsRegistered(id, host)) return;
            var account = store.FindById(id);
            if (account == null) return;
            var needAvatar = !account.AvatarManual;
            var needEmail = !account.EmailManual;
            var email = needEmail
                ? EmailHelper.ExtractDetected(
                    ParseEmailCandidates(await host.EvalEmailCandidatesAsync()))
                : account.Email;
            if (needEmail && email.Length > 0) ApplyDetectedEmail(id, email, "main");
            var avatarDone = !needAvatar;
            if (needAvatar)
                avatarDone = await TryApplySettledAvatarAsync(host);
            if (email.Length > 0 && avatarDone) return;

            // 隐藏页加载成本较高：仅邮箱为空，或头像为空且非手动时走这条。
            account = store.FindById(id);
            if (account == null) return;
            var avatarMissing = !account.AvatarManual && account.AvatarImage.Length == 0;
            if ((account.EmailManual || (account.Email.Length != 0 && !EmailHelper.IsObviouslyFake(account.Email))) && !avatarMissing) return;
            if (closing || host.IsDisposed || !sessions.IsRegistered(id, host)) return;
            var (emailRaw, avatarRaw) =
                await host.EvalAccountsCenterProfileCandidatesAsync(lifetime.Token);
            email = EmailHelper.ExtractDetected(ParseEmailCandidates(emailRaw));
            if (!account.EmailManual && email.Length > 0)
                ApplyDetectedEmail(id, email, "accountscenter");
            else if (!account.EmailManual && store.ClearObviouslyFakeEmail(id))
            {
                Log.I("MuseAuth", $"email fake cleared id={id} source=accountscenter");
                if (editId < 0 && confirmDelId < 0) RenderAccounts();
            }
            if (avatarMissing)
                await TryApplyDetectedAvatarAsync(host, avatarRaw, "accountscenter");
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Log.I("MuseAuth", $"profile probe unavailable id={id} type={ex.GetType().Name}"); }
        finally
        {
            emailProbeInFlight.Remove(id);
            if (profileProbePending.Remove(id) && !closing && !host.IsDisposed)
                _ = TryAutoDetectProfileAsync(host);
        }
    }

    /// <summary>
    /// 主页面头像多轮确认扫描：进入后约 1.2/3.2/6.2/10.2/14.2/18.2/22.2/26.2 秒各扫一轮
    /// （候选稳定后提前结束，后几轮只在一直没扫到/候选一直变化时才走），
    /// 候选与上一轮相同且等满确认时间才落盘（见 AvatarHelper.ShouldApplyCandidate），
    /// 最后一轮取最新候选。已存错的默认头像会在真实头像换上后被覆盖；
    /// 手动头像不进入本路径。返回是否已处理完（无需再走隐藏页）。
    /// </summary>
    private async Task<bool> TryApplySettledAvatarAsync(AccountWebHost host)
    {
        var id = host.AccountId;
        var delaysMs = new[] { 0, 2000, 3000, 4000, 4000, 4000, 4000, 4000 };
        var elapsedMs = 1200; // 调用方进入后已等 1.2 秒
        string? previousUrl = null;
        for (var i = 0; i < delaysMs.Length; i++)
        {
            if (delaysMs[i] > 0)
            {
                await Task.Delay(delaysMs[i], lifetime.Token);
                elapsedMs += delaysMs[i];
            }
            if (closing || host.IsDisposed || !sessions.IsRegistered(id, host)) return false;
            var account = store.FindById(id);
            if (account == null || account.AvatarManual) return true;
            var avatarRaw = await host.EvalAvatarCandidatesAsync();
            var candidates = AvatarHelper.ParseCandidates(avatarRaw);
            var best = AvatarHelper.PickBest(candidates);
            Log.I("MuseAuth", candidates.Count == 0
                ? $"avatar scan id={id} elapsed={elapsedMs}ms candidate=none"
                : $"avatar scan id={id} elapsed={elapsedMs}ms top="
                    + string.Join(",", candidates.Take(3).Select(c => $"{c.Score}@{AvatarHelper.DomainOf(c.Url)}")));
            var isFinal = i == delaysMs.Length - 1;
            if (AvatarHelper.ShouldApplyCandidate(previousUrl, best?.Url, elapsedMs, isFinal)
                && await TryApplyDetectedAvatarAsync(host, avatarRaw, "main"))
                return true;
            previousUrl = best?.Url;
        }
        return false;
    }

    /// <summary>
    /// 弹窗（Meta 账号中心/muse.ai）扫描回填邮箱与头像；未登录账号不回填。
    /// 头像与主页面同一规则：与上一轮候选相同且等满确认时间才落盘，
    /// 早期扫到的默认头像只登记、不保存。
    /// </summary>
    private void OnPopupProfileCandidates(
        AccountWebHost host, string emailRaw, string avatarRaw, int scanElapsedMs)
    {
        if (closing || credentialTransferBusy) return;
        var account = store.FindById(host.AccountId);
        if (account == null || !account.Logged) return;
        var email = EmailHelper.ExtractDetected(ParseEmailCandidates(emailRaw));
        if (email.Length > 0) ApplyDetectedEmail(host.AccountId, email, "popup");
        if (account.AvatarManual) return;
        var best = AvatarHelper.PickBest(AvatarHelper.ParseCandidates(avatarRaw));
        popupAvatarCandidate.TryGetValue(host.AccountId, out var previousUrl);
        if (best != null) popupAvatarCandidate[host.AccountId] = best.Url;
        if (AvatarHelper.ShouldApplyCandidate(previousUrl, best?.Url, scanElapsedMs, false))
            _ = TryApplyDetectedAvatarAsync(host, avatarRaw, "popup");
    }

    /// <summary>
    /// 头像候选回填：取最高分候选，在页面上下文取图（带会话、限大小/类型），
    /// 裁方存为账号头像。手动头像不覆盖；识别/取图失败静默保留色块缩写。
    /// 返回是否已处理完（无需再走隐藏页）：无候选或取图失败返回 false。
    /// </summary>
    private async Task<bool> TryApplyDetectedAvatarAsync(
        AccountWebHost host, string? avatarRaw, string source)
    {
        var id = host.AccountId;
        var candidate = AvatarHelper.PickBest(AvatarHelper.ParseCandidates(avatarRaw));
        if (candidate == null) return false;
        if (!avatarApplyInFlight.Add(id)) return true;
        try
        {
            var account = store.FindById(id);
            if (account == null || account.AvatarManual) return true;
            var raw = await host.FetchAvatarImageAsync(candidate.Url);
            var bytes = ParseAvatarImageBytes(raw);
            if (!AvatarHelper.IsAcceptableImage(bytes))
            {
                Log.I("MuseAuth",
                    $"avatar fetch failed id={id} source={source} domain={AvatarHelper.DomainOf(candidate.Url)} bytes={bytes?.Length ?? 0}");
                return false;
            }
            var path = AvatarStore.ImportBytes(avatarDirectory, id, bytes!);
            if (store.TrySetDetectedAvatar(id, path, out var previous))
            {
                Log.I("MuseAuth",
                    $"avatar auto-detected id={id} source={source} domain={AvatarHelper.DomainOf(candidate.Url)}");
                DeleteOldAutoAvatar(previous, path);
                if (editId < 0 && confirmDelId < 0) RenderAccounts();
            }
            return true;
        }
        catch (Exception ex)
        {
            Log.I("MuseAuth", $"avatar apply failed id={id} type={ex.GetType().Name}");
            return false;
        }
        finally { avatarApplyInFlight.Remove(id); }
    }

    /// <summary>
    /// 解析取图脚本返回的 JSON 为图片字节：{t,b} 单图，或 {t:'frames',delay,frames}
    /// 视频/canvas 序列帧（拼成 APNG 保存，侧栏循环播放）；无效返回 null。
    /// </summary>
    private static byte[]? ParseAvatarImageBytes(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(raw);
            if (doc.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object) return null;
            if (doc.RootElement.TryGetProperty("frames", out var frames)
                && frames.ValueKind == System.Text.Json.JsonValueKind.Array)
            {
                var delay = doc.RootElement.TryGetProperty("delay", out var d)
                    && d.TryGetInt32(out var delayValue) ? delayValue : 150;
                var pngFrames = new List<byte[]>();
                foreach (var item in frames.EnumerateArray())
                {
                    if (item.ValueKind != System.Text.Json.JsonValueKind.String) return null;
                    var frameBase64 = item.GetString() ?? "";
                    if (frameBase64.Length == 0
                        || frameBase64.Length > (AvatarHelper.MaxImageBytes + 2) / 3 * 4 + 4)
                        return null;
                    pngFrames.Add(Convert.FromBase64String(frameBase64));
                    if (pngFrames.Count > 32) return null;
                }
                var apng = AnimatedPng.Encode(pngFrames, delay);
                return apng is { Length: <= AvatarHelper.MaxImageBytes } ? apng : null;
            }
            if (!doc.RootElement.TryGetProperty("b", out var b)
                || b.ValueKind != System.Text.Json.JsonValueKind.String) return null;
            var base64 = b.GetString() ?? "";
            if (base64.Length == 0 || base64.Length > (AvatarHelper.MaxImageBytes + 2) / 3 * 4 + 4)
                return null;
            return Convert.FromBase64String(base64);
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or FormatException)
        {
            return null;
        }
    }

    /// <summary>只清理本应用生成的旧自动头像文件（头像目录内 -auto- 命名），不动手动/外部文件。</summary>
    private void DeleteOldAutoAvatar(string previous, string current)
    {
        try
        {
            if (previous.Length == 0
                || string.Equals(previous, current, StringComparison.OrdinalIgnoreCase)) return;
            var full = Path.GetFullPath(previous);
            var dir = Path.GetFullPath(avatarDirectory);
            if (!full.StartsWith(dir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                || !Path.GetFileName(full).Contains("-auto-", StringComparison.Ordinal)) return;
            if (File.Exists(full)) File.Delete(full);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private void ApplyDetectedEmail(long id, string email, string source)
    {
        try
        {
            if (store.TrySetDetectedEmail(id, email))
            {
                Log.I("MuseAuth",
                    $"email auto-detected id={id} source={source} domain={EmailHelper.DomainOf(email)}");
                if (editId < 0 && confirmDelId < 0) RenderAccounts();
            }
        }
        catch (Exception ex) { Log.I("MuseAuth", $"email apply failed id={id} type={ex.GetType().Name}"); }
    }

    /// <summary>ExecuteScript 返回 JSON 编码结果：先解外层字符串，再解析候选数组。</summary>
    private static List<string> ParseEmailCandidates(string? raw)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(raw)) return result;
        try
        {
            using var outer = System.Text.Json.JsonDocument.Parse(raw);
            var json = outer.RootElement.ValueKind == System.Text.Json.JsonValueKind.String
                ? outer.RootElement.GetString() ?? "[]" : raw;
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != System.Text.Json.JsonValueKind.Array) return result;
            foreach (var item in doc.RootElement.EnumerateArray())
                if (item.ValueKind == System.Text.Json.JsonValueKind.String)
                    result.Add(item.GetString() ?? "");
        }
        catch (System.Text.Json.JsonException) { }
        return result;
    }

    private void UpdateLogged(long id, bool? logged)
    {
        if (logged == null || closing) return;
        var account = store.FindById(id);
        if (account == null || account.Logged == logged) return;
        store.SetLogged(id, logged.Value);
        if (editId < 0 && confirmDelId < 0) RenderAccounts();
    }

    private async void ProbeNonAliveSoon()
    {
        if (closing || credentialTransferBusy || sessions == null) return;
        if (probingDisk) { probeDiskDirty = true; return; }
        probingDisk = true;
        try
        {
            do
            {
                probeDiskDirty = false;
                var hosts = sessions.Snapshot();
                foreach (var account in store.All())
                {
                    if (closing || credentialTransferBusy) return;
                    if (hosts.TryGetValue(account.Id, out var host)) { await ProbeAliveAsync(host); continue; }
                    var names = await Task.Run(() => CookieProbe.ProbeCookieNamesOnDisk(ProfilePath(account.Id)));
                    if (!sessions.Snapshot().ContainsKey(account.Id) && names != null)
                    {
                        var logged = CookieProbe.IsLogged(names);
                        UpdateLogged(account.Id, logged);
                        if (!logged) ClearEmailWhenLoggedOut(account.Id);
                    }
                }
            } while (probeDiskDirty && !closing);
        }
        catch (Exception ex) { Log.I("MuseAuth", "disk probe failed: " + ex.GetType().Name); }
        finally { probingDisk = false; }
    }

    private async void OnClosing(object? sender, CancelEventArgs e)
    {
        if (closed) return;
        e.Cancel = true;
        if (credentialTransferBusy) return;
        if (closing) return;
        closing = true;
        idleSuspendTimer.Stop();
        lifetime.Cancel();
        transition?.Cancel();
        viewState.Close();
        toastTimer.Stop();
        ToastPopup.IsOpen = false;
        RefreshVisibleState();
        try { await sessions.CloseAsync(); }
        catch (Exception ex)
        {
            Log.I("MuseWebview", "close failed: " + ex.GetType().Name);
            MessageBox.Show(Strings.ToastShutdownDirBusy, Strings.AppName);
        }
        finally
        {
            closed = true;
            // 空会话可能同步完成清理；等当前 Closing 事件返回后再关闭。
            _ = Dispatcher.BeginInvoke(new Action(Close));
        }
    }

    private void ReportOperationFailure(string operation, Exception exception)
    {
        Log.I("App", operation + ": " + exception.GetType().Name);
        if (!closing) Toast(operation + Strings.ToastDiskHintSuffix);
    }

    // ---------- 账号列表 ----------

    private void RenderAccounts()
    {
        if (store == null || closing || draggingAccountId != null) return;
        RailAvatars.Children.Clear();
        AccountList.Children.Clear();
        var accounts = AccountOrdering.DisplayOrder(store.All(), store.GetAccountSortMode());
        for (var index = 0; index < accounts.Count; index++)
        {
            RailAvatars.Children.Add(MakeRailAvatar(accounts[index], index));
            AccountList.Children.Add(MakeDrawerRow(accounts[index], index));
        }
        AccCount.Text = string.Format(Strings.AccountsCountFmt, accounts.Count);
        EmptyState.Visibility = accounts.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private FrameworkElement MakeRailAvatar(Account account, int index)
    {
        var active = account.Id == store.GetCurrentId();
        var spec = AvatarRailSpec;
        var container = new Grid
        {
            Width = spec.RailWidth, Height = spec.ItemHeight, Margin = new Thickness(0, 2, 0, 2),
            Cursor = Cursors.Hand,
            ToolTip = account.Name,
        };

        // 左侧当前会话高亮指示条（日夜模式均清晰可见）
        if (active)
        {
            container.Children.Add(new Border
            {
                Width = 3.5,
                Height = spec.Tile * 0.66,
                CornerRadius = new CornerRadius(2),
                Background = sbAccent,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(1.5, 0, 0, 0),
            });
        }

        var hostSize = spec.Tile + 6;
        var avatarHost = new Grid
        {
            Width = hostSize,
            Height = hostSize,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = spec.ShowName ? VerticalAlignment.Top : VerticalAlignment.Center,
            Margin = spec.ShowName ? new Thickness(0, 3, 0, 0) : new Thickness(0),
        };
        avatarHost.Children.Add(new Border
        {
            Width = hostSize,
            Height = hostSize,
            CornerRadius = new CornerRadius(hostSize * 0.31),
            BorderBrush = active ? sbAccent : Brushes.Transparent,
            BorderThickness = new Thickness(active ? 2 : 0),
            Padding = new Thickness(active ? 1.5 : 2),
            Background = active ? sbRowActiveBg : Brushes.Transparent,
            Child = AvatarStore.MakeAvatarTile(spec.Tile, account.Avatar, account.AvatarImage, palette, account.Color, index),
        });
        // 登录状态点在右上角（A1 定版），右下角留给额度圆圈徽标。
        avatarHost.Children.Add(new Border
        {
            Width = 11,
            Height = 11,
            CornerRadius = new CornerRadius(5.5),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Background = account.Logged ? palette.StatusLogged : palette.StatusOffline,
            BorderBrush = Brushes.White,
            BorderThickness = new Thickness(1.8),
        });
        // 未登录不显示额度徽标。
        if (account.Logged)
        {
            var badge = MakeQuotaBadge(account, spec.Tile switch { >= 64 => 26, >= 48 => 22, _ => 19 });
            badge.HorizontalAlignment = HorizontalAlignment.Right;
            badge.VerticalAlignment = VerticalAlignment.Bottom;
            badge.Margin = new Thickness(0, 0, -4, -4);
            avatarHost.Children.Add(badge);
        }
        container.Children.Add(avatarHost);
        if (spec.ShowName)
        {
            container.Children.Add(new TextBlock
            {
                Text = account.Name,
                FontSize = spec.NameFont,
                FontWeight = active ? FontWeights.Bold : FontWeights.Normal,
                Foreground = sbForeground,
                TextAlignment = TextAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxWidth = spec.RailWidth - 8,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(4, 0, 4, 3),
            });
        }
        container.MouseLeftButtonUp += async (_, e) => { e.Handled = true; await SwitchTo(account.Id, animate: true); };
        container.ContextMenu = MakeAccountContextMenu(account);
        return container;
    }

    /// <summary>额度极细圈徽标（A1+22px 中圈定版）：无轨道无描边，灰弧、剩 ≤10% 砖红、无缓存 --。</summary>
    private static Grid MakeQuotaBadge(Account account, double size)
    {
        var remaining = account.QuotaRemainingPercent;
        var color = remaining is <= 10
            ? Appearance.Solid("#BE6E64") : Appearance.Solid("#A8A29E");
        var grid = new Grid { Width = size, Height = size };
        // 极细圈定版（2026-12-24 选版）：白底无描边、无轨道，只剩细弧+数字。
        grid.Children.Add(new System.Windows.Shapes.Ellipse { Fill = Brushes.White });
        var inset = 1.5;
        if (remaining is > 0)
        {
            var radius = (size - inset * 2) / 2;
            var center = size / 2;
            var sweep = Math.Min(remaining.Value, 100) / 100.0 * 360;
            var start = new Point(center, center - radius);
            var endAngle = (-90 + sweep) * Math.PI / 180;
            var end = new Point(
                center + radius * Math.Cos(endAngle),
                center + radius * Math.Sin(endAngle));
            var figure = new PathFigure { StartPoint = start, IsClosed = false };
            if (sweep >= 359.9)
            {
                figure.Segments.Add(new ArcSegment(
                    new Point(center, center + radius), new Size(radius, radius),
                    0, false, SweepDirection.Clockwise, true));
                figure.Segments.Add(new ArcSegment(
                    start, new Size(radius, radius),
                    0, false, SweepDirection.Clockwise, true));
            }
            else
            {
                figure.Segments.Add(new ArcSegment(
                    end, new Size(radius, radius),
                    0, sweep > 180, SweepDirection.Clockwise, true));
            }
            var geometry = new PathGeometry();
            geometry.Figures.Add(figure);
            grid.Children.Add(new System.Windows.Shapes.Path
            {
                Data = geometry,
                Stroke = color,
                StrokeThickness = 1.6,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
            });
        }
        grid.Children.Add(new TextBlock
        {
            Text = QuotaHelper.RemainingText(account),
            FontSize = size >= 22 ? 9.5 : 8.5,
            FontWeight = FontWeights.Bold,
            Foreground = color,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        });
        return grid;
    }

    /// <summary>额度行（2026-12-28 定版）：进度条与重置时间同一行，条按已用额度填充并加长，
    /// 重置时间带时分靠右；本行挂在整卡宽容器下，右对齐锚点为卡片内右边缘（⋮ 列下方）。</summary>
    private static Grid MakeQuotaBarRow(Account account, Brush muted)
    {
        var remaining = account.QuotaRemainingPercent;
        var used = account.QuotaPercentUsed is double u ? Math.Clamp(u, 0, 100) : 0;
        var color = remaining is <= 10
            ? Appearance.Solid("#BE6E64") : Appearance.Solid("#0066CC");
        var grid = new Grid { Margin = new Thickness(48, 6, 0, 0) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var track = new Border
        {
            Height = 6,
            CornerRadius = new CornerRadius(3),
            Background = Appearance.Solid("#E7E5E4"),
            VerticalAlignment = VerticalAlignment.Center,
        };
        if (used > 0)
        {
            var fillGrid = new Grid();
            fillGrid.ColumnDefinitions.Add(new ColumnDefinition
            {
                Width = new GridLength(used, GridUnitType.Star),
            });
            fillGrid.ColumnDefinitions.Add(new ColumnDefinition
            {
                Width = new GridLength(100 - used, GridUnitType.Star),
            });
            var fill = new Border
            {
                CornerRadius = new CornerRadius(3),
                Background = color,
                MinWidth = 6,
            };
            Grid.SetColumn(fill, 0);
            fillGrid.Children.Add(fill);
            track.Child = fillGrid;
        }
        grid.Children.Add(track);
        if (account.QuotaResetsAt > 0)
        {
            var reset = DateTimeOffset.FromUnixTimeSeconds(account.QuotaResetsAt).ToLocalTime();
            var label = new TextBlock
            {
                Text = $"{reset:MM-dd HH:mm}重置",
                FontSize = 11,
                Foreground = muted,
                TextAlignment = TextAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(10, 0, 0, 0),
            };
            Grid.SetColumn(label, 1);
            grid.Children.Add(label);
        }
        return grid;
    }

    /// <summary>展开列表右侧额度列：只剩 X%（重置时间已移入额度行靠右）。</summary>
    private static StackPanel MakeQuotaSideColumn(Account account, Brush muted)
    {
        var remaining = account.QuotaRemainingPercent;
        var color = remaining is <= 10
            ? Appearance.Solid("#BE6E64") : Appearance.Solid("#A8A29E");
        var panel = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 0, 0),
        };
        panel.Children.Add(new TextBlock
        {
            Text = remaining is int value ? $"剩{value}%" : "剩--%",
            FontSize = 13,
            FontWeight = FontWeights.Bold,
            Foreground = remaining == null ? muted : color,
            TextAlignment = TextAlignment.Right,
        });
        return panel;
    }

    private FrameworkElement MakeDrawerRow(Account account, int index = -1)
    {
        var active = account.Id == store.GetCurrentId();
        // 当前行白底+蓝描边，行内文字深色；非当前行半透明白，文字随侧栏背景深浅。
        var rowFg = active ? Appearance.Solid("#1D1D1F") : sbForeground;
        var rowMuted = active ? Appearance.Solid("#6E6E73") : sbMuted;
        var row = new Border
        {
            Background = active ? sbRowActiveBg : sbRowBg,
            BorderBrush = active ? sbAccent : Brushes.Transparent,
            BorderThickness = new Thickness(active ? 1.5 : 1),
            CornerRadius = new CornerRadius(16),
            Padding = new Thickness(10, 9, 10, 9),
            Margin = new Thickness(0, 0, 0, 5),
            Cursor = Cursors.Hand,
        };
        row.ContextMenu = MakeAccountContextMenu(account);
        var dock = new DockPanel { LastChildFill = true };
        row.Child = dock;
        if (confirmDelId == account.Id)
        {
            dock.Children.Add(MakeTextBtn(Strings.BtnCancel, false, () => { confirmDelId = -1; RenderAccounts(); }));
            dock.Children.Add(MakeTextBtn(Strings.BtnDelete, true, () => _ = DeleteAccountAsync(account.Id)));
            dock.Children.Add(new TextBlock
            {
                Text = string.Format(Strings.ConfirmDeleteFmt, account.Name),
                Foreground = rowFg,
                FontSize = 12.5,
                LineHeight = 20,
                TextWrapping = TextWrapping.Wrap,
                VerticalAlignment = VerticalAlignment.Center,
            });
            return row;
        }
        if (editId == account.Id)
        {
            dock.Children.Add(MakeIconBtn("x", Strings.BtnCancel, () => { editId = -1; RenderAccounts(); }));
            dock.Children.Add(MakeIconBtn("check", Strings.CdRename, () =>
            {
                if (renameInput != null) CommitRename(account.Id, renameInput);
            }));
            dock.Children.Add(AvatarStore.MakeAvatarTile(40, account.Avatar, account.AvatarImage, palette, account.Color, index));
            var input = new TextBox
            {
                Text = account.Name,
                Foreground = rowFg,
                CaretBrush = rowFg,
                FontSize = 13.5,
                Background = active ? Appearance.Solid("#F5F5F7") : sbButtonBg,
                BorderBrush = sbAccent,
                Padding = new Thickness(8, 6, 8, 6),
                Margin = new Thickness(8, 0, 0, 0),
                VerticalContentAlignment = VerticalAlignment.Center,
            };
            renameInput = input;
            dock.Children.Add(input);
            input.KeyDown += (_, e) =>
            {
                if (e.Key == Key.Enter) { e.Handled = true; CommitRename(account.Id, input); }
                else if (e.Key == Key.Escape) { e.Handled = true; editId = -1; RenderAccounts(); }
            };
            input.Loaded += (_, _) => { input.Focus(); input.SelectAll(); };
            return row;
        }
        Button? btnMore = null;
        btnMore = MakeIconBtn("ellipsis-vertical", "", () => OpenContextMenuAt(btnMore!, MakeAccountContextMenu(account)));
        btnMore.Background = Brushes.Transparent;
        btnMore.Width = 26;
        dock.Children.Add(btnMore);
        if (account.Logged)
        {
            var side = MakeQuotaSideColumn(account, rowMuted);
            DockPanel.SetDock(side, Dock.Right);
            dock.Children.Add(side);
        }
        dock.Children.Add(AvatarStore.MakeAvatarTile(40, account.Avatar, account.AvatarImage, palette, account.Color, index));
        var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
        var nameLine = new TextBlock
        {
            Foreground = rowFg,
            FontSize = 14,
            FontWeight = FontWeights.Bold,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        nameLine.Inlines.Add(account.Name);
        if (account.Pinned)
        {
            nameLine.Inlines.Add(new System.Windows.Documents.Run("  " + Strings.PinnedLabel)
            {
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                Foreground = sbAccent,
            });
        }
        if (!string.IsNullOrWhiteSpace(account.Role))
        {
            nameLine.Inlines.Add(new System.Windows.Documents.Run("  " + account.Role)
            {
                FontSize = 11.5,
                FontWeight = FontWeights.Normal,
                Foreground = rowMuted,
            });
        }
        info.Children.Add(nameLine);
        var status = new TextBlock
        {
            Foreground = rowMuted,
            FontSize = 11.5,
            Margin = new Thickness(0, 3, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        status.Inlines.Add(new System.Windows.Documents.Run("● ") { Foreground = account.Logged ? palette.StatusLogged : palette.StatusOffline });
        status.Inlines.Add(!account.Logged ? Strings.StatusNotLogged
            : account.Email.Length > 0 ? account.Email : Strings.StatusEmailMissing);
        info.Children.Add(status);
        dock.Children.Add(info);
        // 未登录不显示额度行；额度行挂整卡宽容器，重置时间贴卡片右边缘。
        if (account.Logged)
        {
            var wrap = new StackPanel();
            row.Child = wrap;
            wrap.Children.Add(dock);
            wrap.Children.Add(MakeQuotaBarRow(account, rowMuted));
        }
        AttachAccountOrderHandlers(row, account);
        row.MouseLeftButtonUp += async (_, e) =>
        {
            accountDragStart = null;
            if (suppressAccountClick)
            {
                suppressAccountClick = false;
                e.Handled = true;
                return;
            }
            if (IsButtonSource(e.OriginalSource as DependencyObject)) return;
            e.Handled = true;
            await SwitchTo(account.Id, animate: true);
        };
        return row;
    }

    private static void OpenContextMenuAt(FrameworkElement anchor, ContextMenu menu)
    {
        menu.PlacementTarget = anchor;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private ContextMenu MakeAccountContextMenu(Account account)
    {
        var menu = new ContextMenu();
        var pin = new MenuItem
        {
            Header = account.Pinned ? Strings.CdUnpin : Strings.CdPin,
            Icon = LucideIcons.Create("pin", 16, palette.SecondaryText),
        };
        pin.Click += (_, _) =>
        {
            try { store.SetPinned(account.Id, !account.Pinned); }
            catch (Exception ex) { ReportOperationFailure(Strings.OrderSaveFailed, ex); return; }
            RenderAccounts();
        };
        menu.Items.Add(pin);
        var cfg = new MenuItem { Header = Strings.CdConfig, Icon = LucideIcons.Create("settings", 16, palette.SecondaryText) };
        cfg.Click += (_, _) => _ = OpenConfigAsync(account.Id);
        menu.Items.Add(cfg);

        var refreshAvatar = new MenuItem { Header = Strings.CdRefreshAvatar, Icon = LucideIcons.Create("search", 16, palette.SecondaryText) };
        refreshAvatar.Click += async (_, _) =>
        {
            Toast(Strings.ToastRefreshingAvatar);
            // 用户明确要求重读：清除手动标记，自动读取可覆盖现头像。
            try
            {
                if (store.ClearAvatarManual(account.Id))
                    Log.I("MuseAuth", $"avatar manual cleared by re-read id={account.Id}");
            }
            catch (Exception ex) { Log.I("MuseAuth", $"avatar manual clear failed id={account.Id} type={ex.GetType().Name}"); }
            if (store.GetCurrentId() != account.Id)
                await SwitchTo(account.Id, animate: true);
            else if (sessions.Snapshot().TryGetValue(account.Id, out var host) && !host.IsDisposed)
                _ = TryAutoDetectProfileAsync(host);
        };
        menu.Items.Add(refreshAvatar);

        var rename = new MenuItem { Header = Strings.CdRename, Icon = LucideIcons.Create("pencil", 16, palette.SecondaryText) };
        rename.Click += (_, _) =>
        {
            OpenDrawer();
            editId = account.Id;
            confirmDelId = -1;
            RenderAccounts();
        };
        menu.Items.Add(rename);

        menu.Items.Add(new Separator());

        var danger = Appearance.Solid("#FF3B30");
        var delete = new MenuItem
        {
            Header = Strings.CdDelete,
            Foreground = danger,
            Icon = LucideIcons.Create("trash-2", 16, danger),
        };
        delete.Click += (_, _) =>
        {
            OpenDrawer();
            confirmDelId = account.Id;
            editId = -1;
            RenderAccounts();
        };
        menu.Items.Add(delete);
        return menu;
    }

    private static bool IsButtonSource(DependencyObject? source)
    {
        while (source != null)
        {
            if (source is ButtonBase) return true;
            source = source is Visual ? VisualTreeHelper.GetParent(source) : LogicalTreeHelper.GetParent(source);
        }
        return false;
    }

    private Brush AccentBrush => palette.Accent;
    private Button MakeIconBtn(string icon, string tooltip, Action onClick)
    {
        var button = new Button
        {
            Style = (Style)Resources["IconButtonSm"],
            Background = sbButtonBg,
            ToolTip = tooltip.Length > 0 ? tooltip : null,
            Content = LucideIcons.Create(icon, 16, sbSecondary),
            Margin = new Thickness(5, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        DockPanel.SetDock(button, Dock.Right);
        button.Click += (_, e) => { e.Handled = true; onClick(); };
        return button;
    }

    private Button MakeTextBtn(string text, bool danger, Action onClick)
    {
        var button = new Button
        {
            Content = text,
            FontSize = 12,
            Foreground = danger ? Brushes.White : sbForeground,
            Padding = new Thickness(10, 6, 10, 6),
            Margin = new Thickness(6, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Background = danger ? Appearance.Solid("#FF3B30") : sbButtonBg,
            Template = (ControlTemplate)Resources["PillTemplate"],
        };
        DockPanel.SetDock(button, Dock.Right);
        button.Click += (_, e) => { e.Handled = true; onClick(); };
        return button;
    }

    private async Task OpenConfigAsync(long id)
    {
        if (closing || credentialTransferBusy || changingAccounts.Contains(id)) return;
        var account = store.FindById(id);
        if (account == null) return;
        try
        {
            var index = store.All().ToList().FindIndex(a => a.Id == account.Id);
            var window = new AccountConfigWindow(account, updated => store.Update(updated), avatarDirectory, palette,
                accountIndex: Math.Max(0, index)) { Owner = this };
            window.ShowDialog();
            RenderAccounts();
            if (!window.Saved || !window.ProxyChanged) return;
            await ApplySavedConfigurationAsync(id);
        }
        catch (Exception ex) { ReportOperationFailure(Strings.ToastConfigRebuildFailed, ex); }
    }

    internal async Task ApplySavedConfigurationAsync(long id)
    {
        if (credentialTransferBusy || !changingAccounts.Add(id)) return;
        var wasCurrent = store.GetCurrentId() == id;
        if (wasCurrent) { transition?.Cancel(); viewState.Clear(); RefreshVisibleState(); }
        try { await sessions.InvalidateAsync(id); }
        finally { changingAccounts.Remove(id); }
        if (wasCurrent && !closing && store.GetCurrentId() == id) await SwitchTo(id, animate: true);
    }

    private void OpenDrawer(bool manual = true)
    {
        if (fullscreen || closing) return;
        sidebarHidden = false;
        drawerAutoCollapsed = false;
        if (manual)
        {
            drawerManuallyExpanded = true;
            try { store.SetSidebarExpanded(true); } catch (Exception) { }
        }
        UpdateSidebarLayout();
    }

    private void CloseDrawer(bool manual = true)
    {
        if (fullscreen || sidebarHidden) return;
        if (manual)
        {
            drawerManuallyExpanded = false;
            try { store.SetSidebarExpanded(false); } catch (Exception) { }
        }
        drawerAutoCollapsed = !manual;
        UpdateSidebarLayout();
    }

    private void HideSidebar()
    {
        if (fullscreen || closing) return;
        sidebarHidden = true;
        drawerManuallyExpanded = false;
        try { store.SetSidebarExpanded(false); } catch (Exception) { }
        UpdateSidebarLayout();
    }

    private void OnSidebarEdgeMouseEnter(object sender, MouseEventArgs e) => OpenDrawer();

    private void OnWindowSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!e.WidthChanged || fullscreen || closing || sidebarHidden) return;
        if (ActualWidth < 980 && drawerManuallyExpanded)
            drawerAutoCollapsed = true;
        else if (ActualWidth >= 1120)
            drawerAutoCollapsed = false;
        UpdateSidebarLayout();
    }

    private void Toast(string message)
    {
        if (closing) return;
        ToastText.Text = message;
        ToastPopup.IsOpen = true;
        toastTimer.Stop();
        toastTimer.Start();
    }

    private void OnRailExpandClick(object sender, RoutedEventArgs e) => OpenDrawer();
    private void OnCollapseClick(object sender, RoutedEventArgs e) => CloseDrawer();
    private void OnHideSidebarClick(object sender, RoutedEventArgs e) => HideSidebar();
    private async void OnAddAccountClick(object sender, RoutedEventArgs e) => await AddAccountAsync();

    /// <summary>排序钮悬浮菜单：重置＋额度（默认）/ 自定义拖动，选择持久化。</summary>
    private void OnSortAccountsClick(object sender, RoutedEventArgs e)
    {
        var mode = store.GetAccountSortMode();
        var menu = new ContextMenu();
        foreach (var (value, label) in new[]
        {
            (AccountOrdering.ModeResetQuota, Strings.SortResetQuota),
            (AccountOrdering.ModeCustom, Strings.SortCustom),
        })
        {
            var item = new MenuItem
            {
                Header = label,
                IsCheckable = true,
                IsChecked = mode == value,
                Icon = mode == value ? LucideIcons.Create("check", 15, palette.Accent) : null,
            };
            var captured = value;
            item.Click += (_, _) =>
            {
                try { store.SetAccountSortMode(captured); }
                catch (Exception ex) { ReportOperationFailure(Strings.OrderSaveFailed, ex); return; }
                RenderAccounts();
            };
            menu.Items.Add(item);
        }
        OpenContextMenuAt(BtnSortAccounts, menu);
    }
    private void OnFullscreenClick(object sender, RoutedEventArgs e) => SetFullscreen(!fullscreen);
    private async void OnRetryClick(object sender, RoutedEventArgs e)
    {
        var id = store.GetCurrentId();
        recoveryAttempts.Remove(id);
        if (id > 0) await SwitchTo(id, animate: true, reload: true);
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key == Key.B && e.KeyboardDevice.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift) && !fullscreen)
        {
            if (sidebarHidden) OpenDrawer();
            else HideSidebar();
            e.Handled = true;
        }
        else if (key == Key.F11) { SetFullscreen(!fullscreen); e.Handled = true; }
        else if (e.KeyboardDevice.Modifiers == ModifierKeys.Control
            && key is >= Key.D1 and <= Key.D6)
        {
            var accounts = store.All();
            var index = key - Key.D1;
            if (index < accounts.Count)
            {
                e.Handled = true;
                _ = SwitchTo(accounts[index].Id, animate: true);
            }
        }
        else if (key == Key.Escape)
        {
            if (editId > 0) { editId = -1; RenderAccounts(); e.Handled = true; }
            else if (fullscreen) { SetFullscreen(false); e.Handled = true; }
            else if (DrawerContent.Visibility == Visibility.Visible) { CloseDrawer(); e.Handled = true; }
        }
        else if (e.KeyboardDevice.Modifiers == ModifierKeys.Alt && key == Key.Left
            && sessions.Current is { CanGoBack: true } host)
        {
            try { host.GoBack(); e.Handled = true; }
            catch (Exception ex) { ReportOperationFailure(Strings.ToastNavBackFailed, ex); }
        }
    }
}
