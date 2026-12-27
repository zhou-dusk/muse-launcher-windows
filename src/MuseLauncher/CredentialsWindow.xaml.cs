using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;
using MuseLauncher.Core;

namespace MuseLauncher;

internal sealed record ExportRequest(
    string Path, string Passphrase, IReadOnlyList<long> AccountIds,
    bool IncludeSettings, bool ConfigOnly, bool IncludeAvatars = false);

internal sealed record ImportPreviewItem(
    int Index, string Name, string Role, bool HasLogin, bool HasConflict);

internal sealed record ImportPreview(
    string FileName, IReadOnlyList<ImportPreviewItem> Items, bool IsConfig);

internal sealed record ImportRequest(
    IReadOnlyList<int> Indexes, ImportConflictMode Mode, bool BackupBefore);

public partial class CredentialsWindow : Window
{
    private readonly Func<ExportRequest, IProgress<string>, Task<string>>? export;
    private readonly Func<string, string, Task<ImportPreview>>? loadPreview;
    private readonly Func<ImportRequest, IProgress<string>, Task<string>>? import;
    private readonly Func<string, string, IProgress<string>, Task<string>>? legacyExport;
    private readonly Func<string, string, IProgress<string>, Task<string>>? legacyImport;
    private readonly List<(long Id, CheckBox Box)> exportChecks = new();
    private readonly List<(int Index, CheckBox Box)> previewChecks = new();
    private string? importPath;
    private ImportPreview? preview;
    private bool busy;
    private readonly ThemePalette palette;

    internal CredentialsWindow(
        Func<ExportRequest, IProgress<string>, Task<string>> export,
        Func<string, string, Task<ImportPreview>> loadPreview,
        Func<ImportRequest, IProgress<string>, Task<string>> import,
        IReadOnlyList<Account> accounts, ThemePalette? palette = null)
    {
        this.palette = palette ?? ThemePalette.Light;
        this.export = export;
        this.loadPreview = loadPreview;
        this.import = import;
        InitializeComponent();
        BuildExportChecks(accounts);
        ApplyLanguage();
        ApplyTheme();
        if (accounts.Count == 0) ImportMode.IsChecked = true;
        Closing += OnClosing;
    }

    /// <summary>兼容旧调用（冒烟测试）：全账号加密导出 / 追加导入。</summary>
    internal CredentialsWindow(
        Func<string, string, IProgress<string>, Task<string>> export,
        Func<string, string, IProgress<string>, Task<string>> import,
        bool canExport)
    {
        palette = ThemePalette.Light;
        legacyExport = export;
        legacyImport = import;
        InitializeComponent();
        ApplyLanguage();
        ApplyTheme();
        ExportMode.IsEnabled = canExport;
        if (!canExport) ImportMode.IsChecked = true;
        Closing += OnClosing;
    }

    private void ApplyTheme()
    {
        // 白底（深色为 #2C2C2E）+ 主文字；输入框 #F5F5F7 底（深色 #1C1C1E）。
        // 必须走逻辑树：构造期视觉树尚未生成，VisualTreeHelper 遍历会漏掉
        // ScrollViewer 内的单选/勾选/密码框，导致白字白底与黑输入框。
        Background = palette.CardBg;
        Foreground = palette.Foreground;
        foreach (var el in Descendants(this))
        {
            switch (el)
            {
                case TextBlock tb: tb.Foreground = palette.Foreground; break;
                case CheckBox cb: cb.Foreground = palette.Foreground; break;
                case RadioButton rb: rb.Foreground = palette.Foreground; break;
                case PasswordBox pb:
                    pb.Background = palette.WindowBg; pb.Foreground = palette.Foreground;
                    pb.CaretBrush = palette.Foreground; pb.BorderBrush = palette.BorderBrush; break;
                case Button btn:
                    btn.Background = palette.ButtonBg; btn.Foreground = palette.Foreground;
                    btn.BorderBrush = palette.BorderBrush; break;
                case Border bd when bd.BorderBrush != null:
                    bd.BorderBrush = palette.BorderBrush;
                    bd.Background = palette.WindowBg; break;
            }
        }
        DescText.Foreground = palette.SecondaryText;
        NoteText.Foreground = palette.SecondaryText;
        TypeFullSub.Foreground = palette.MutedText;
        TypeConfigSub.Foreground = palette.MutedText;
        IncludeSettingsSub.Foreground = palette.MutedText;
        IncludeAvatarsSub.Foreground = palette.MutedText;
        DropSubText.Foreground = palette.MutedText;
        BackupSubText.Foreground = palette.MutedText;
        PreviewEmptyText.Foreground = palette.MutedText;
        ImportFileText.Foreground = palette.SecondaryText;
        Status.Foreground = palette.Foreground;
        Progress.Foreground = palette.Accent;
        Progress.Background = palette.BorderBrush;
        RunButton.Background = palette.Accent;
        RunButton.Foreground = Brushes.White;
        RunButton.BorderBrush = palette.Accent;
        CloseButton.Background = palette.ButtonBg;
        CloseButton.Foreground = palette.Foreground;
        CloseButton.BorderBrush = palette.BorderBrush;
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
        {
            yield return child;
            foreach (var d in Descendants(child)) yield return d;
        }
    }

    private void BuildExportChecks(IReadOnlyList<Account> accounts)
    {
        foreach (var account in accounts)
        {
            var label = string.IsNullOrWhiteSpace(account.Role)
                ? account.Name : $"{account.Name}（{account.Role}）";
            var box = new CheckBox { Content = label, IsChecked = true, Foreground = palette.Foreground };
            box.Checked += (_, _) => UpdateSelectLabel();
            box.Unchecked += (_, _) => UpdateSelectLabel();
            exportChecks.Add((account.Id, box));
            ExportAccountList.Children.Add(box);
        }
    }

    private void UpdateSelectLabel()
    {
        var selected = exportChecks.Count(c => c.Box.IsChecked == true);
        SelectAccountsLabel.Text = Strings.F(
            nameof(Strings.CredSelectAccountsFmt), selected, exportChecks.Count);
    }

    private void ApplyLanguage()
    {
        Title = Strings.CredTitle;
        HeadingText.Text = Strings.CredHeading;
        DescText.Text = Strings.CredDesc;
        ExportMode.Content = Strings.CredModeExport2;
        ImportMode.Content = Strings.CredModeImport2;
        ExportTypeLabel.Text = Strings.CredExportType;
        TypeFull.Content = Strings.CredTypeFull;
        TypeFullSub.Text = Strings.CredTypeFullSub;
        TypeConfig.Content = Strings.CredTypeConfig;
        TypeConfigSub.Text = Strings.CredTypeConfigSub;
        IncludeAvatarsCheck.Content = Strings.CredIncludeAvatars;
        IncludeAvatarsSub.Text = Strings.CredIncludeAvatarsSub;
        IncludeSettingsCheck.Content = Strings.CredIncludeSettings;
        IncludeSettingsSub.Text = Strings.CredIncludeSettingsSub;
        DropHintText.Text = Strings.CredDropHint;
        DropSubText.Text = Strings.CredDropSub;
        PreviewEmptyText.Text = Strings.CredPreviewEmpty;
        ConflictLabel.Text = Strings.CredConflictMode;
        ConflictAppend.Content = Strings.CredConflictAppend;
        ConflictOverwrite.Content = Strings.CredConflictOverwrite;
        ConflictSkip.Content = Strings.CredConflictSkip;
        BackupCheck.Content = Strings.CredBackupBefore;
        BackupSubText.Text = Strings.CredBackupBeforeSub;
        ConfirmLabel.Text = Strings.CredPwdConfirm;
        NoteText.Text = Strings.CredNote;
        CloseButton.Content = Strings.BtnClose;
        UpdateSelectLabel();
        RefreshModeUi();
    }

    private bool Exporting => ExportMode.IsChecked == true;
    private bool ConfigOnly => TypeConfig.IsChecked == true;
    private bool ImportNeedsPassword =>
        importPath != null && importPath.EndsWith(".musecred", StringComparison.OrdinalIgnoreCase);

    private void RefreshModeUi()
    {
        if (RunButton == null || ExportPanel == null || ImportPanel == null
            || PasswordPanel == null || ConfirmPanel == null || PasswordLabel == null
            || PreviewLabel == null || PreviewEmptyText == null) return;
        ExportPanel.Visibility = Exporting ? Visibility.Visible : Visibility.Collapsed;
        ImportPanel.Visibility = Exporting ? Visibility.Collapsed : Visibility.Visible;
        var showPassword = Exporting ? !ConfigOnly : ImportNeedsPassword && preview == null;
        PasswordPanel.Visibility = showPassword ? Visibility.Visible : Visibility.Collapsed;
        ConfirmPanel.Visibility = Exporting && !ConfigOnly ? Visibility.Visible : Visibility.Collapsed;
        PasswordLabel.Text = Exporting ? Strings.CredPwdSet : Strings.CredPwdEnter;
        RunButton.Content = Exporting
            ? Strings.CredRunExport
            : preview == null ? Strings.CredLoadPreview : Strings.CredStartImport;
        PreviewLabel.Text = preview == null
            ? Strings.CredPreviewEmpty
            : Strings.F(nameof(Strings.CredPreviewFmt), preview.FileName);
        PreviewEmptyText.Visibility = preview == null ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnModeChanged(object sender, RoutedEventArgs e)
    {
        // XAML 解析期 IsChecked=True 会先触发 Checked，此时 Status 等控件尚未创建。
        if (Status == null) return;
        Status.Text = "";
        RefreshModeUi();
    }

    private void OnExportTypeChanged(object sender, RoutedEventArgs e) => RefreshModeUi();

    private void OnDragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop)
            ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnDrop(object sender, DragEventArgs e)
    {
        if (busy) return;
        if (e.Data.GetData(DataFormats.FileDrop) is string[] { Length: > 0 } files)
            _ = AcceptImportFileAsync(files[0]);
    }

    private void OnDropZoneClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (busy) return;
        var dialog = new OpenFileDialog
        {
            Title = Strings.CredDialogImportTitle,
            Filter = Strings.CredDialogFilterAll,
            CheckFileExists = true,
        };
        if (dialog.ShowDialog(this) == true)
            _ = AcceptImportFileAsync(dialog.FileName);
    }

    private async Task AcceptImportFileAsync(string path)
    {
        if (!path.EndsWith(".musecred", StringComparison.OrdinalIgnoreCase)
            && !path.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        {
            Status.Text = Strings.CredErrUnsupportedFile;
            return;
        }
        ImportMode.IsChecked = true;
        importPath = path;
        preview = null;
        PreviewList.Children.Clear();
        previewChecks.Clear();
        ImportFileText.Text = Path.GetFileName(path);
        Status.Text = "";
        RefreshModeUi();
        // .json 无需密码，直接预览；.musecred 等用户填密码后点「读取预览」。
        if (!ImportNeedsPassword)
            await LoadPreviewAsync();
    }

    private async Task LoadPreviewAsync()
    {
        if (busy || importPath == null || loadPreview == null) return;
        var passphrase = PasswordInput.Password;
        if (ImportNeedsPassword && passphrase.Length == 0)
        {
            Status.Text = Strings.CredErrPwdEmpty;
            return;
        }
        busy = true;
        SetBusyUi(true);
        Status.Text = Strings.CredStatusDecrypting;
        try
        {
            preview = await loadPreview(importPath, passphrase);
            BuildPreviewChecks();
            Status.Text = "";
        }
        catch (Exception ex) when (ex is InvalidDataException or NotSupportedException)
        {
            preview = null;
            Status.Text = Strings.CredErrPrefix + ex.Message;
        }
        catch (Exception)
        {
            preview = null;
            Status.Text = Strings.CredErrGeneric;
        }
        finally
        {
            PasswordInput.Clear();
            busy = false;
            SetBusyUi(false);
            RefreshModeUi();
        }
    }

    private void BuildPreviewChecks()
    {
        PreviewList.Children.Clear();
        previewChecks.Clear();
        if (preview == null) return;
        foreach (var item in preview.Items)
        {
            var parts = new List<string>();
            if (!string.IsNullOrWhiteSpace(item.Role)) parts.Add(item.Role);
            parts.Add(item.HasLogin ? Strings.CredHasLogin : Strings.CredNoLogin);
            parts.Add(item.HasConflict ? Strings.CredConflict : Strings.CredNewAccount);
            var box = new CheckBox
            {
                Content = $"{item.Name}（{string.Join(" · ", parts)}）",
                IsChecked = true,
                Foreground = palette.Foreground,
            };
            previewChecks.Add((item.Index, box));
            PreviewList.Children.Add(box);
        }
    }

    private void SetBusyUi(bool value)
    {
        ModePanel.IsEnabled = RunButton.IsEnabled = CloseButton.IsEnabled = !value;
        PasswordInput.IsEnabled = ConfirmInput.IsEnabled = !value;
        Progress.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void OnRunClick(object sender, RoutedEventArgs e)
    {
        if (busy) return;
        if (Exporting)
        {
            var ids = exportChecks.Where(c => c.Box.IsChecked == true).Select(c => c.Id).ToList();
            if (ids.Count == 0 && legacyExport == null)
            {
                Status.Text = Strings.CredErrNoSelection;
                return;
            }
            var passphrase = PasswordInput.Password;
            if (!ConfigOnly)
            {
                if (passphrase.Length < 8)
                {
                    Status.Text = Strings.CredErrPwdShort;
                    return;
                }
                if (passphrase != ConfirmInput.Password)
                {
                    Status.Text = Strings.CredErrPwdMismatch;
                    return;
                }
            }
            var dialog = new SaveFileDialog
            {
                Title = ConfigOnly ? Strings.CredDialogExportConfigTitle : Strings.CredDialogExportTitle,
                Filter = ConfigOnly ? Strings.CredDialogFilterConfig : Strings.CredDialogFilter,
                DefaultExt = ConfigOnly ? ".json" : ".musecred",
                FileName = "Muse-accounts-" + DateTime.Now.ToString("yyyyMMdd")
                    + (ConfigOnly ? ".json" : ".musecred"),
            };
            if (dialog.ShowDialog(this) != true) return;
            if (legacyExport != null)
            {
                await RunAsync(true, dialog.FileName, passphrase);
                return;
            }
            await RunExportAsync(new ExportRequest(
                dialog.FileName, passphrase, ids,
                IncludeSettingsCheck.IsChecked == true, ConfigOnly,
                IncludeAvatarsCheck.IsChecked == true));
            return;
        }

        if (importPath == null)
        {
            OnDropZoneClick(sender, null!);
            return;
        }
        if (preview == null)
        {
            await LoadPreviewAsync();
            return;
        }
        var indexes = previewChecks.Where(c => c.Box.IsChecked == true).Select(c => c.Index).ToList();
        if (indexes.Count == 0)
        {
            Status.Text = Strings.CredErrNoSelection;
            return;
        }
        var mode = ConflictOverwrite.IsChecked == true ? ImportConflictMode.Overwrite
            : ConflictSkip.IsChecked == true ? ImportConflictMode.Skip
            : ImportConflictMode.Append;
        await RunImportAsync(new ImportRequest(indexes, mode, BackupCheck.IsChecked == true));
    }

    private async Task RunExportAsync(ExportRequest request)
    {
        if (busy || export == null) return;
        await RunCoreAsync(progress => export(request, progress), Strings.CredStatusCollecting);
    }

    private async Task RunImportAsync(ImportRequest request)
    {
        if (busy || import == null) return;
        await RunCoreAsync(progress => import(request, progress), Strings.CredStatusDecrypting);
        preview = null;
        importPath = null;
        ImportFileText.Text = "";
        PreviewList.Children.Clear();
        previewChecks.Clear();
        RefreshModeUi();
    }

    /// <summary>兼容旧调用（冒烟测试）。</summary>
    internal async Task RunAsync(bool exporting, string path, string passphrase)
    {
        if (busy) return;
        var operation = exporting ? legacyExport : legacyImport;
        if (operation == null) return;
        await RunCoreAsync(
            progress => operation(path, passphrase, progress),
            exporting ? Strings.CredStatusCollecting : Strings.CredStatusDecrypting);
    }

    private async Task RunCoreAsync(
        Func<IProgress<string>, Task<string>> operation, string initialStatus)
    {
        busy = true;
        var acceptingProgress = true;
        SetBusyUi(true);
        Status.Text = initialStatus;
        try
        {
            var progress = new Progress<string>(message =>
            {
                if (acceptingProgress) Status.Text = message;
            });
            Status.Text = await operation(progress);
        }
        catch (Exception ex) when (ex is InvalidDataException or NotSupportedException)
        {
            Status.Text = Strings.CredErrPrefix + ex.Message;
        }
        catch (Exception)
        {
            // 文件路径、代理和 Cookie 不进入日志或异常详情。
            Status.Text = Strings.CredErrGeneric;
        }
        finally
        {
            acceptingProgress = false;
            PasswordInput.Clear();
            ConfirmInput.Clear();
            busy = false;
            SetBusyUi(false);
            RefreshModeUi();
        }
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (busy) e.Cancel = true;
        else { PasswordInput.Clear(); ConfirmInput.Clear(); }
    }

    private void OnCloseClick(object sender, RoutedEventArgs e)
    {
        if (!busy) Close();
    }
}
