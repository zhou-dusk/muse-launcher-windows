using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using MuseLauncher.Core;

namespace MuseLauncher;

/// <summary>配置采用独立草稿，保存失败不会修改正在运行的账号。</summary>
public partial class AccountConfigWindow : Window
{
    private static readonly Uri TestUri = new("https://www.gstatic.com/generate_204");
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(10);
    private readonly Account? original;
    private readonly long accountId;
    private readonly string avatarDirectory;
    private readonly Action<Account>? save;
    private readonly ThemePalette palette;
    private readonly bool isNew;
    private readonly CancellationTokenSource lifetime = new();
    private readonly int accountIndex;
    private string selectedColor = "";
    private bool testing;
    private bool detecting;
    private string avatarImagePath = "";

    public bool Saved { get; private set; }
    public bool ProxyChanged { get; private set; }

    public AccountConfigWindow(Account account, Action<Account> save, string? avatarDirectory = null, ThemePalette? palette = null, bool isNew = false, int accountIndex = 0)
    {
        original = account.Clone();
        accountId = account.Id;
        this.avatarDirectory = Path.GetFullPath(avatarDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MuseLauncher", "Avatars"));
        this.save = save;
        this.palette = palette ?? ThemePalette.Light;
        this.isNew = isNew;
        this.accountIndex = accountIndex;
        selectedColor = Appearance.NormalizeHex(account.Color);
        InitializeComponent();
        BuildColorSwatches();
        ApplyLanguage();
        ApplyTheme();

        AvatarInput.Text = account.Avatar;
        LoadAvatarImage(account.AvatarImage);
        NameInput.Text = account.Name;
        ProxyInput.Text = account.Proxy;
        ForceProxyCheck.IsChecked = account.ForceProxy;
        RoleInput.Text = account.Role;
        EmailInput.Text = account.Email;
        TagsInput.Text = string.Join(", ", account.Tags);
        UpdateTile();
        UpdatePreview();
        if (isNew) ShortcutBtn.Visibility = Visibility.Collapsed;
        Loaded += (_, _) => NameInput.Focus();
        Closed += (_, _) => lifetime.Cancel();
    }

    private void ApplyLanguage()
    {
        Title = isNew ? Strings.ConfigTitleNew : Strings.ConfigTitle;
        LblAvatar.Text = Strings.ConfigAvatar;
        LblColor.Text = Strings.ConfigColor;
        UploadAvatarBtn.Content = Strings.ConfigAvatarPick;
        ClearAvatarBtn.Content = Strings.ConfigAvatarReset;
        HintAvatar.Text = Strings.ConfigAvatarHint;
        LblName.Text = Strings.ConfigName;
        LblProxy.Text = Strings.ConfigProxy;
        DetectBtn.Content = Strings.ConfigProxyDetect;
        TestBtn.Content = Strings.ConfigProxyTest;
        ForceProxyCheck.Content = Strings.ConfigProxyForceCheck;
        HintProxy1.Text = Strings.ConfigProxyHint;
        HintProxy2.Text = Strings.ConfigProxyHint2;
        LblRole.Text = Strings.ConfigRole;
        HintRole.Text = Strings.ConfigRoleHint;
        LblEmail.Text = Strings.ConfigEmail;
        ResetEmailBtn.Content = Strings.ConfigEmailAutoRestore;
        HintEmail.Text = Strings.ConfigEmailHint;
        LblTags.Text = Strings.ConfigTags;
        HintTags.Text = Strings.ConfigTagsFullHint;
        ShortcutBtn.Content = Strings.ConfigShortcutBtn;
        ShortcutBtn.ToolTip = Strings.ConfigShortcutTooltip;
        SaveBtn.Content = Strings.ConfigSave;
        CancelBtn.Content = Strings.BtnCancel;
    }

    private void ApplyTheme()
    {
        Background = palette.WindowBg;
        CardBorder.Background = palette.CardBg;
        UpdateTileColors();
        PreviewName.Foreground = palette.Foreground;
        PreviewRole.Foreground = palette.MutedText;
        foreach (var label in new[] { LblAvatar, LblColor, LblName, LblProxy, LblRole, LblEmail, LblTags })
            label.Foreground = palette.SecondaryText;
        foreach (var hint in new[] { HintAvatar, HintProxy1, HintProxy2, HintRole, HintEmail, HintTags, TestStatus })
            hint.Foreground = palette.MutedText;
        ForceProxyCheck.Foreground = palette.Foreground;

        foreach (var input in new[] { AvatarInput, NameInput, ProxyInput, RoleInput, EmailInput, TagsInput })
        {
            input.Foreground = palette.Foreground;
            input.CaretBrush = palette.Foreground;
            input.Background = palette.WindowBg;
            input.BorderBrush = palette.BorderBrush;
        }
        foreach (var btn in new[] { UploadAvatarBtn, ClearAvatarBtn, DetectBtn, TestBtn, ShortcutBtn, ResetEmailBtn })
        {
            btn.Background = palette.ButtonBg;
            btn.Foreground = palette.Foreground;
            btn.BorderBrush = palette.BorderBrush;
        }
        CancelBtn.Background = Brushes.Transparent;
        CancelBtn.Foreground = palette.SecondaryText;
        CancelBtn.BorderBrush = palette.BorderBrush;
        SaveBtn.Background = palette.Accent;
        SaveBtn.Foreground = Brushes.White;
        BuildColorSwatches();
    }

    private void UpdatePreview()
    {
        if (PreviewName == null || NameInput == null) return;
        var name = NameInput.Text.Trim();
        PreviewName.Text = name.Length > 0 ? name : Strings.ConfigTitleNew;
        var role = RoleInput.Text.Trim();
        PreviewRole.Text = role.Length > 0 ? role : Strings.ConfigRoleHint;
    }

    private void OnPreviewChanged(object sender, System.Windows.Controls.TextChangedEventArgs e) => UpdatePreview();

    private static string LimitText(string text, int length)
    {
        var enumerator = StringInfo.GetTextElementEnumerator(text);
        var elements = new List<string>();
        while (elements.Count < length && enumerator.MoveNext()) elements.Add(enumerator.GetTextElement());
        return string.Concat(elements);
    }

    private void LoadAvatarImage(string path)
    {
        avatarImagePath = path ?? "";
        AvatarImagePreview.Source = null;
        if (avatarImagePath.Length > 0)
        {
            try
            {
                var image = new BitmapImage();
                image.BeginInit();
                image.CacheOption = BitmapCacheOption.OnLoad;
                image.DecodePixelWidth = 128;
                using var stream = File.OpenRead(avatarImagePath);
                image.StreamSource = stream;
                image.EndInit();
                image.Freeze();
                AvatarImagePreview.Source = image;
            }
            catch (Exception ex) when (ex is IOException or FileFormatException or UnauthorizedAccessException or NotSupportedException
                or InvalidOperationException or ArgumentException or FormatException or OutOfMemoryException)
            {
                // 暂时不可读时保留路径，避免仅编辑名称就清掉原头像配置。
            }
        }
        AvatarImagePreview.Visibility = AvatarImagePreview.Source == null
            ? Visibility.Collapsed : Visibility.Visible;
        TileText.Visibility = AvatarImagePreview.Source == null ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateTile()
    {
        if (TileText == null) return;
        var avatar = LimitText(AvatarInput.Text.Trim(), 2);
        var display = string.IsNullOrEmpty(avatar) ? "m" : avatar;
        TileText.Text = display;
        var count = new StringInfo(display).LengthInTextElements;
        var hasWide = display.Any(ch => ch > 0x2E7F || char.IsSurrogate(ch));
        TileText.FontSize = display == "m" ? 24 : count <= 1 ? (hasWide ? 20 : 22) : (hasWide ? 15 : 18);
    }

    /// <summary>预览色块底色 = 自选色或按序机身色；浅底深字。</summary>
    private void UpdateTileColors()
    {
        if (TilePreview == null || TileText == null) return;
        var color = Appearance.AccountColor(selectedColor, accountIndex);
        TilePreview.Background = new SolidColorBrush(color);
        var luminance = 0.299 * color.R + 0.587 * color.G + 0.114 * color.B;
        TileText.Foreground = luminance > 150 ? Appearance.Solid("#1D1D1F") : Brushes.White;
    }

    /// <summary>颜色圆点：自动 + 六种机身色，选中蓝描边。</summary>
    private void BuildColorSwatches()
    {
        if (ColorPanel == null) return;
        ColorPanel.Children.Clear();
        ColorPanel.Children.Add(MakeColorDot("", Strings.ConfigColorAuto,
            Appearance.GradientBrush("#435058", "#506EA0")));
        foreach (var hex in Appearance.AccountColors)
            ColorPanel.Children.Add(MakeColorDot(hex, hex, Appearance.Solid(hex)));
    }

    private Border MakeColorDot(string hex, string tooltip, Brush brush)
    {
        var selected = string.Equals(selectedColor, hex, StringComparison.OrdinalIgnoreCase);
        var dot = new Border
        {
            Width = 34,
            Height = 34,
            CornerRadius = new CornerRadius(17),
            Background = brush,
            BorderBrush = selected ? palette.Accent : palette.BorderBrush,
            BorderThickness = new Thickness(selected ? 2.5 : 1),
            Margin = new Thickness(0, 0, 10, 0),
            Cursor = Cursors.Hand,
            ToolTip = tooltip,
        };
        dot.MouseLeftButtonUp += (_, _) =>
        {
            selectedColor = hex;
            UpdateTileColors();
            BuildColorSwatches();
        };
        return dot;
    }

    private void OnAvatarChanged(object sender, System.Windows.Controls.TextChangedEventArgs e) => UpdateTile();

    private void OnChooseAvatarClick(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = Strings.ConfigAvatarDialogTitle,
            Filter = Strings.ConfigAvatarDialogFilter,
            CheckFileExists = true,
            Multiselect = false,
        };
        if (dialog.ShowDialog(this) == true)
        {
            try
            {
                if (!AccountConfigTransfer.IsAllowedAvatarExtension(Path.GetExtension(dialog.FileName)))
                    throw new InvalidDataException(Strings.ConfigAvatarInvalidType);
                if (new FileInfo(dialog.FileName).Length > 5 * 1024 * 1024)
                    throw new InvalidDataException(Strings.ConfigAvatarTooLarge);
                var previous = avatarImagePath;
                LoadAvatarImage(dialog.FileName);
                if (AvatarImagePreview.Source == null && !AvatarStore.IsAnimatedImageFile(dialog.FileName))
                {
                    LoadAvatarImage(previous);
                    TestStatus.Text = Strings.ConfigAvatarReadCorrupt;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                TestStatus.Text = Strings.F(nameof(Strings.ConfigAvatarReadFailedFmt), ex.Message);
            }
        }
    }

    private void OnResetAvatarClick(object sender, RoutedEventArgs e)
    {
        AvatarInput.Text = "m";
        LoadAvatarImage("");
    }

    /// <summary>恢复自动读取：清空邮箱与手动标记，保存后下次进入账号自动识别回填。</summary>
    private void OnResetEmailClick(object sender, RoutedEventArgs e) => EmailInput.Text = "";

    private void OnCreateShortcutClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var avatar = LimitText(AvatarInput.Text.Trim(), 2);
            var preview = original!.Clone();
            preview.Avatar = string.IsNullOrEmpty(avatar) ? "m" : avatar;
            preview.AvatarImage = avatarImagePath;
            preview.Color = selectedColor;
            var name = LimitText(NameInput.Text.Trim(), 16);
            if (!string.IsNullOrEmpty(name)) preview.Name = name;

            var path = DesktopShortcutHelper.CreateAccountShortcut(preview, palette);
            TestStatus.Text = Strings.F(nameof(Strings.ConfigShortcutCreatedFmt), Path.GetFileName(path));
        }
        catch (Exception ex)
        {
            TestStatus.Text = Strings.F(nameof(Strings.ConfigShortcutFailedFmt), ex.Message);
            Log.I("Shortcut", "create failed: " + ex.GetType().Name);
        }
    }

    private string StoreAvatarImage(string existingImage, string prefix, out string? createdPath)
    {
        createdPath = null;
        if (avatarImagePath.Length == 0) return "";
        if (avatarImagePath == existingImage) return existingImage;
        var source = Path.GetFullPath(avatarImagePath);
        var extension = AccountConfigTransfer.NormalizeAvatarExtension(Path.GetExtension(source));
        if (extension.Length == 0)
            throw new InvalidDataException(Strings.ConfigAvatarInvalidType);
        var info = new FileInfo(source);
        if (!info.Exists || info.Length > 5 * 1024 * 1024)
            throw new InvalidDataException(Strings.ConfigAvatarMissingOrLarge);
        var hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(source)));
        Directory.CreateDirectory(avatarDirectory);
        var destination = AccountConfigTransfer.ResolvePathWithinDirectory(
            avatarDirectory, prefix + "-" + hash + extension);
        if (!File.Exists(destination))
        {
            File.Copy(source, destination);
            createdPath = destination;
        }
        return destination;
    }

    private void OnSaveClick(object sender, RoutedEventArgs e)
    {
        string? createdAvatar = null;
        try
        {
            var avatar = LimitText(AvatarInput.Text.Trim(), 2);
            var proxy = ProxyInput.Text.Trim();
            var forceProxy = ForceProxyCheck.IsChecked == true;
            var configuration = ProxyConfiguration.Parse(proxy);
            if (forceProxy && configuration == null)
                throw new FormatException(Strings.ConfigProxyForceRequiresAddr);
            var tags = TagsInput.Text.Split(',', '，').Select(t => LimitText(t.Trim(), 8))
                .Where(t => t.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

            var draft = original!.Clone();
            draft.Avatar = string.IsNullOrEmpty(avatar) ? "m" : avatar;
            var name = LimitText(NameInput.Text.Trim(), 16);
            if (!string.IsNullOrEmpty(name)) draft.Name = name;
            draft.Proxy = proxy;
            // 用户改动代理地址后，旧的解不开密文不再透传（新密码保存时重新加密）。
            if (!string.Equals(proxy, original.Proxy, StringComparison.Ordinal))
                draft.UndecryptableProxySecret = "";
            draft.ForceProxy = forceProxy;
            draft.Color = selectedColor;
            draft.Role = LimitText(RoleInput.Text.Trim(), 16);
            // 邮箱：手动填/改置 EmailManual（自动识别不再覆盖），清空/恢复自动读取清除标记；格式不对不保存。
            var emailText = EmailInput.Text.Trim();
            if (emailText.Length > 0 && !EmailHelper.IsValid(emailText))
                throw new FormatException(Strings.ConfigEmailInvalid);
            draft.Email = EmailHelper.Normalize(emailText);
            // 自动识别的邮箱原样保存仍保持自动；手动改动才锁定。
            draft.EmailManual = draft.Email.Length > 0
                && (original.EmailManual
                    || !string.Equals(draft.Email, original.Email, StringComparison.OrdinalIgnoreCase));
            draft.Tags = tags;

            // 账密与用户名中的 country/session 同样属于生效配置，不能只比较网关地址。
            ProxyChanged = draft.Proxy != original.Proxy || draft.ForceProxy != original.ForceProxy;
            draft.AvatarImage = StoreAvatarImage(original.AvatarImage, isNew ? "new" : accountId.ToString(), out createdAvatar);
            // 手动选图置 AvatarManual（自动读取不覆盖）；恢复自动头像（清空图片）清除标记；
            // 未动图片保持原标记（自动头像原样保存仍为自动）。
            draft.AvatarManual = draft.AvatarImage.Length > 0
                && (avatarImagePath != original.AvatarImage || original.AvatarManual);
            save!(draft);

            Saved = true;
            // 旧头像仍可能被账号备份引用，保留以支持恢复。
            createdAvatar = null;
            DialogResult = true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException
            or InvalidOperationException or ArgumentException or InvalidDataException)
        {
            TestStatus.Text = Strings.ConfigNotSavedPrefix + ex.Message;
        }
        finally
        {
            if (createdAvatar != null)
            {
                try { File.Delete(createdAvatar); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    TestStatus.Text += Strings.ConfigAvatarCleanupWarn;
                }
            }
        }
    }

    private void OnCancelClick(object sender, RoutedEventArgs e) => DialogResult = false;

    private async void OnTestClick(object sender, RoutedEventArgs e)
    {
        if (testing) return;
        testing = true;
        TestBtn.IsEnabled = false;
        TestStatus.Text = Strings.ConfigProxyTesting;
        var started = System.Diagnostics.Stopwatch.StartNew();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        timeout.CancelAfter(TestTimeout);
        try
        {
            var proxy = ProxyConfiguration.Parse(ProxyInput.Text.Trim())
                ?? throw new FormatException(Strings.ConfigProxyEmpty);
            // 与浏览器走完全相同的桥接/认证路径，SOCKS 测活不再只检查 TCP 端口。
            await using var bridge = await LoopbackProxyBridge.StartAsync(proxy, timeout.Token);
            using var handler = new HttpClientHandler
            {
                UseProxy = true,
                Proxy = new WebProxy(bridge.Address)
                {
                    Credentials = new NetworkCredential(bridge.Username, bridge.Password),
                },
                AllowAutoRedirect = false,
            };
            using var client = new HttpClient(handler) { Timeout = TestTimeout };
            using var response = await client.GetAsync(TestUri, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            TestStatus.Text = response.StatusCode is HttpStatusCode.OK or HttpStatusCode.NoContent
                ? Strings.F(nameof(Strings.ConfigProxyOkMsFmt), started.ElapsedMilliseconds)
                : Strings.F(nameof(Strings.ConfigProxyHttpStatusFmt), (int)response.StatusCode);
        }
        catch (OperationCanceledException)
        {
            if (!lifetime.IsCancellationRequested) TestStatus.Text = Strings.ConfigProxyTimeout;
        }
        catch (Exception ex)
        {
            // 不拼入原始地址，避免将用户输入的账密记入错误或日志。
            TestStatus.Text = ex is FormatException ? ex.Message
                : Strings.ConfigProxyReqFailed;
            Log.I("MuseProxy", "probe failed: " + ex.GetType().Name);
        }
        finally
        {
            testing = false;
            if (!lifetime.IsCancellationRequested) TestBtn.IsEnabled = true;
        }
    }

    private async void OnDetectClick(object sender, RoutedEventArgs e)
    {
        if (detecting) return;
        detecting = true;
        DetectBtn.IsEnabled = false;
        TestStatus.Text = Strings.ConfigProxyDetecting;
        try
        {
            var port = await Task.Run(ProxyUtil.ProbeLocalProxy, lifetime.Token);
            if (lifetime.IsCancellationRequested) return;
            if (port > 0)
            {
                ProxyInput.Text = ProxyUtil.ProxyUrlForPort(port);
                TestStatus.Text = string.Format(Strings.ConfigProxyDetectFound, port);
            }
            else TestStatus.Text = Strings.ConfigProxyDetectNone;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!lifetime.IsCancellationRequested) TestStatus.Text = Strings.ConfigProxyDetectFailed;
            Log.I("MuseProxy", "port probe failed: " + ex.GetType().Name);
        }
        finally
        {
            detecting = false;
            if (!lifetime.IsCancellationRequested) DetectBtn.IsEnabled = true;
        }
    }
}
