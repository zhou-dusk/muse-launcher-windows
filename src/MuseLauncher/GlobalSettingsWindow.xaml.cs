using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using MuseLauncher.Core;

namespace MuseLauncher;

/// <summary>全局设置弹窗：统一收敛外观主题、界面语言、下载目录、凭证迁移、诊断导出与在线更新。</summary>
public partial class GlobalSettingsWindow : Window
{
    private readonly Func<bool> toggleTheme;
    private readonly Func<string, string> setLanguage;
    private readonly Func<string> pickDownloadDir;
    private readonly Func<string> resetDownloadDir;
    private readonly Action openCredentials;
    private readonly Action exportDiagnostics;
    private readonly Action checkUpdate;
    private readonly Func<string, string> setSidebarBackground;
    private readonly Func<string> pickSidebarBackgroundImage;
    private readonly Func<bool> toggleAnimatedAvatar;
    private bool animatedAvatar;
    private readonly Func<string, string> setAvatarRailSize;
    private string avatarRailSize;
    private string sidebarBackgroundId;
    private readonly bool hasUpdate;
    private readonly string currentVersion;
    private bool isDarkTheme;
    private string currentLanguagePref;
    private string currentDownloadDir;
    private ThemePalette palette;

    public GlobalSettingsWindow(
        bool isDarkTheme,
        string languagePref,
        string downloadDir,
        string currentVersion,
        bool hasUpdate,
        Func<bool> toggleTheme,
        Func<string, string> setLanguage,
        Func<string> pickDownloadDir,
        Func<string> resetDownloadDir,
        Action openCredentials,
        Action exportDiagnostics,
        Action checkUpdate,
        string sidebarBackground = "gradient-e",
        Func<string, string>? setSidebarBackground = null,
        Func<string>? pickSidebarBackgroundImage = null,
        bool animatedAvatar = true,
        Func<bool>? toggleAnimatedAvatar = null,
        string avatarRailSize = "small",
        Func<string, string>? setAvatarRailSize = null)
    {
        this.isDarkTheme = isDarkTheme;
        currentLanguagePref = LanguageHelper.Normalize(languagePref);
        currentDownloadDir = downloadDir ?? "";
        this.toggleTheme = toggleTheme;
        this.setLanguage = setLanguage;
        this.pickDownloadDir = pickDownloadDir;
        this.resetDownloadDir = resetDownloadDir;
        this.openCredentials = openCredentials;
        this.exportDiagnostics = exportDiagnostics;
        this.checkUpdate = checkUpdate;
        this.hasUpdate = hasUpdate;
        sidebarBackgroundId = sidebarBackground;
        this.setSidebarBackground = setSidebarBackground ?? (id => id);
        this.pickSidebarBackgroundImage = pickSidebarBackgroundImage ?? (() => sidebarBackgroundId);
        this.currentVersion = currentVersion;
        this.animatedAvatar = animatedAvatar;
        this.toggleAnimatedAvatar = toggleAnimatedAvatar ?? (() => this.animatedAvatar);
        this.avatarRailSize = avatarRailSize is "medium" or "large" ? avatarRailSize : "small";
        this.setAvatarRailSize = setAvatarRailSize ?? (size => size);
        palette = ThemePalette.For(isDarkTheme);

        InitializeComponent();
        BuildBackgroundSwatches();
        ApplyLanguage();
        RefreshDynamicText();
        ApplyTheme();
    }

    private void ApplyLanguage()
    {
        Title = Strings.GsTitle;
        LblTheme.Text = Strings.GsThemeTitle;
        LblAnimated.Text = Strings.GsAnimatedTitle;
        LblAvatarSize.Text = Strings.GsAvatarSizeTitle;
        SubAvatarSize.Text = Strings.GsAvatarSizeSub;
        BtnAvatarSmall.Content = Strings.GsAvatarSizeSmall;
        BtnAvatarMedium.Content = Strings.GsAvatarSizeMedium;
        BtnAvatarLarge.Content = Strings.GsAvatarSizeLarge;
        LblBackground.Text = Strings.GsBackgroundTitle;
        SubBackground.Text = Strings.GsBackgroundSub;
        BtnPickBackgroundImage.Content = Strings.GsBackgroundPickImage;
        BtnResetBackground.Content = Strings.GsBackgroundReset;
        LblLanguage.Text = Strings.GsLangTitle;
        BtnLangSystem.Content = Strings.GsLangSystem;
        BtnLangZh.Content = Strings.GsLangZh;
        BtnLangEn.Content = Strings.GsLangEn;

        LblDownload.Text = Strings.GsDownloadTitle;
        BtnResetDir.Content = Strings.GsDownloadReset;
        BtnPickDir.Content = Strings.GsDownloadPick;

        LblDiagnostics.Text = Strings.GsDiagnosticsTitle;
        SubDiagnostics.Text = Strings.GsDiagnosticsSub;
        BtnExportDiagnostics.Content = Strings.GsDiagnosticsBtn;

        LblCredentials.Text = Strings.GsCredentialsTitle;
        SubCredentials.Text = Strings.GsCredentialsSub;
        BtnCredentials.Content = Strings.GsCredentialsBtn;

        LblUpdate.Text = Strings.GsUpdateTitle;
        BtnClose.Content = Strings.GsDone;
    }

    private void RefreshDynamicText()
    {
        SubTheme.Text = isDarkTheme ? Strings.GsThemeSubDark : Strings.GsThemeSubLight;
        SubAnimated.Text = animatedAvatar ? Strings.GsAnimatedSubOn : Strings.GsAnimatedSubOff;
        BtnAnimatedToggle.Content = animatedAvatar ? Strings.GsAnimatedBtnOff : Strings.GsAnimatedBtnOn;
        RefreshAvatarSizeButtonsVisual();
        BtnThemeToggle.Content = isDarkTheme ? Strings.GsThemeBtnToLight : Strings.GsThemeBtnToDark;

        SubLanguage.Text = currentLanguagePref switch
        {
            LanguageHelper.Zh => Strings.GsLangSubZh,
            LanguageHelper.En => Strings.GsLangSubEn,
            _ => Strings.GsLangSubSystem,
        };
        RefreshLanguageButtonsVisual();

        SubDownload.Text = string.IsNullOrWhiteSpace(currentDownloadDir) ? Strings.GsDownloadDefault : currentDownloadDir;
        BtnResetDir.Visibility = string.IsNullOrWhiteSpace(currentDownloadDir) ? Visibility.Collapsed : Visibility.Visible;

        SubUpdate.Text = hasUpdate
            ? Strings.F(nameof(Strings.GsUpdateSubHasUpdateFmt), currentVersion)
            : Strings.F(nameof(Strings.GsUpdateSubCurrentFmt), currentVersion);
        BtnCheckUpdate.Content = hasUpdate ? Strings.GsUpdateBtnView : Strings.GsUpdateBtnCheck;
    }

    private void RefreshLanguageButtonsVisual()
    {
        StyleLangButton(BtnLangSystem, currentLanguagePref == LanguageHelper.System);
        StyleLangButton(BtnLangZh, currentLanguagePref == LanguageHelper.Zh);
        StyleLangButton(BtnLangEn, currentLanguagePref == LanguageHelper.En);
    }

    private void StyleLangButton(Button btn, bool selected)
    {
        btn.Background = selected ? palette.Accent : palette.ButtonBg;
        btn.Foreground = selected ? Brushes.White : palette.Foreground;
    }

    private void ApplyTheme()
    {
        Background = palette.DrawerBg;
        foreach (var card in new[] { CardTheme, CardAnimated, CardAvatarSize, CardBackground, CardLanguage, CardDownload, CardCredentials, CardDiagnostics, CardUpdate })
            card.Background = palette.CardBg;
        foreach (var title in new[] { LblTheme, LblAnimated, LblAvatarSize, LblBackground, LblLanguage, LblDownload, LblCredentials, LblDiagnostics, LblUpdate })
            title.Foreground = palette.Foreground;
        foreach (var sub in new[] { SubTheme, SubAnimated, SubAvatarSize, SubBackground, SubLanguage, SubDownload, SubCredentials, SubDiagnostics, SubUpdate })
            sub.Foreground = palette.MutedText;
        foreach (var btn in new[] { BtnThemeToggle, BtnAnimatedToggle, BtnPickBackgroundImage, BtnResetBackground, BtnResetDir, BtnPickDir, BtnCredentials, BtnExportDiagnostics, BtnCheckUpdate })
        {
            btn.Background = palette.ButtonBg;
            btn.Foreground = palette.Foreground;
            btn.BorderBrush = palette.BorderBrush;
        }
        RefreshLanguageButtonsVisual();
        if (hasUpdate)
        {
            BtnCheckUpdate.Background = palette.Accent;
            BtnCheckUpdate.Foreground = Brushes.White;
        }
        BtnClose.Background = palette.Accent;
        BtnClose.Foreground = Brushes.White;
        BtnClose.BorderBrush = palette.Accent;
        BuildBackgroundSwatches();
    }

    /// <summary>背景色板：六版渐变 + 纯色 + 当前图片（若已选），选中蓝描边。</summary>
    private void BuildBackgroundSwatches()
    {
        if (BackgroundPanel == null) return;
        BackgroundPanel.Children.Clear();
        foreach (var preset in Appearance.Gradients.Concat(Appearance.Solids))
            BackgroundPanel.Children.Add(MakeSwatch(preset.Id, preset.Name, preset.CreateBrush()));
        if (sidebarBackgroundId == Appearance.ImageBackgroundId)
            BackgroundPanel.Children.Add(MakeSwatch(Appearance.ImageBackgroundId,
                Strings.GsBackgroundImage, Appearance.GradientBrush("#DBEAFE", "#FCE7F3")));
    }

    private Border MakeSwatch(string id, string name, Brush brush)
    {
        var selected = sidebarBackgroundId == id;
        var swatch = new Border
        {
            Width = 62,
            Height = 42,
            CornerRadius = new CornerRadius(12),
            Background = brush,
            BorderBrush = selected ? palette.Accent : palette.BorderBrush,
            BorderThickness = new Thickness(selected ? 2.5 : 1),
            Margin = new Thickness(0, 0, 8, 8),
            Cursor = Cursors.Hand,
            ToolTip = name,
        };
        swatch.MouseLeftButtonUp += (_, _) =>
        {
            if (id == Appearance.ImageBackgroundId) return;
            sidebarBackgroundId = setSidebarBackground(id);
            BuildBackgroundSwatches();
        };
        return swatch;
    }

    private void OnPickBackgroundImageClick(object sender, RoutedEventArgs e)
    {
        sidebarBackgroundId = pickSidebarBackgroundImage();
        BuildBackgroundSwatches();
    }

    private void OnResetBackgroundClick(object sender, RoutedEventArgs e)
    {
        sidebarBackgroundId = setSidebarBackground(Appearance.DefaultBackgroundId);
        BuildBackgroundSwatches();
    }

    private void OnThemeToggleClick(object sender, RoutedEventArgs e)
    {
        isDarkTheme = toggleTheme();
        palette = ThemePalette.For(isDarkTheme);
        ApplyTheme();
        RefreshDynamicText();
    }

    private void OnAnimatedToggleClick(object sender, RoutedEventArgs e)
    {
        animatedAvatar = toggleAnimatedAvatar();
        RefreshDynamicText();
    }

    private void RefreshAvatarSizeButtonsVisual()
    {
        StyleLangButton(BtnAvatarSmall, avatarRailSize == "small");
        StyleLangButton(BtnAvatarMedium, avatarRailSize == "medium");
        StyleLangButton(BtnAvatarLarge, avatarRailSize == "large");
    }

    private void OnAvatarSmallClick(object sender, RoutedEventArgs e) => SwitchAvatarRailSize("small");
    private void OnAvatarMediumClick(object sender, RoutedEventArgs e) => SwitchAvatarRailSize("medium");
    private void OnAvatarLargeClick(object sender, RoutedEventArgs e) => SwitchAvatarRailSize("large");

    private void SwitchAvatarRailSize(string size)
    {
        if (size == avatarRailSize) return;
        avatarRailSize = setAvatarRailSize(size);
        RefreshAvatarSizeButtonsVisual();
    }

    private void OnLangSystemClick(object sender, RoutedEventArgs e) => SwitchLanguage(LanguageHelper.System);
    private void OnLangZhClick(object sender, RoutedEventArgs e) => SwitchLanguage(LanguageHelper.Zh);
    private void OnLangEnClick(object sender, RoutedEventArgs e) => SwitchLanguage(LanguageHelper.En);

    private void SwitchLanguage(string chosen)
    {
        if (chosen == currentLanguagePref) return;
        currentLanguagePref = LanguageHelper.Normalize(setLanguage(chosen));
        ApplyLanguage();
        RefreshDynamicText();
    }

    private void OnPickDirClick(object sender, RoutedEventArgs e)
    {
        currentDownloadDir = pickDownloadDir() ?? "";
        SubDownload.Text = string.IsNullOrWhiteSpace(currentDownloadDir) ? Strings.GsDownloadDefault : currentDownloadDir;
        BtnResetDir.Visibility = string.IsNullOrWhiteSpace(currentDownloadDir) ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OnResetDirClick(object sender, RoutedEventArgs e)
    {
        currentDownloadDir = resetDownloadDir() ?? "";
        SubDownload.Text = string.IsNullOrWhiteSpace(currentDownloadDir) ? Strings.GsDownloadDefault : currentDownloadDir;
        BtnResetDir.Visibility = string.IsNullOrWhiteSpace(currentDownloadDir) ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OnCredentialsClick(object sender, RoutedEventArgs e)
    {
        Close();
        openCredentials();
    }

    private void OnExportDiagnosticsClick(object sender, RoutedEventArgs e) => exportDiagnostics();

    private void OnCheckUpdateClick(object sender, RoutedEventArgs e)
    {
        Close();
        checkUpdate();
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();
}
