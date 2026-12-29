using System.Windows;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using MuseLauncher.Core;

namespace MuseLauncher;

/// <summary>
/// 连接器 / OAuth 授权弹窗。与账号主窗口共用同一 WebView2 环境（同一 profile、
/// 同一代理），并作为 NewWindowRequested 的真实新窗口返回给网页，
/// 这样 window.open 不再返回 null，window.opener / postMessage 回调链保持完整，
/// 授权页调用 window.close() 时本窗口随之关闭。
/// </summary>
public sealed class PopupAuthWindow : Window
{
    private readonly WebView2 webView = new();
    private readonly CoreWebView2Environment environment;
    private readonly Action<CoreWebView2BasicAuthenticationRequestedEventArgs>? onBasicAuth;
    private readonly Func<string>? avatarScanScriptProvider;
    private readonly Func<string>? emailScanScriptProvider;
    private readonly Action<string, string, int>? onProfileCandidates;
    private bool closed;
    // 资料扫描代次：新导航开始新一轮，旧轮次自动失效，避免多轮交错回填。
    private int profileScanGeneration;

    public PopupAuthWindow(
        CoreWebView2Environment environment,
        Action<CoreWebView2BasicAuthenticationRequestedEventArgs>? onBasicAuth = null,
        Func<string>? avatarScanScriptProvider = null,
        Func<string>? emailScanScriptProvider = null,
        Action<string, string, int>? onProfileCandidates = null)
    {
        this.environment = environment;
        this.onBasicAuth = onBasicAuth;
        this.avatarScanScriptProvider = avatarScanScriptProvider;
        this.emailScanScriptProvider = emailScanScriptProvider;
        this.onProfileCandidates = onProfileCandidates;
        Title = "Muse";
        Width = 1024;
        Height = 768;
        MinWidth = 480;
        MinHeight = 420;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Content = webView;
        Closed += (_, _) =>
        {
            closed = true;
            try { webView.Dispose(); } catch { }
        };
    }

    /// <summary>初始化弹窗的 CoreWebView2 并返回，供 NewWindowRequested 赋给 e.NewWindow。</summary>
    public async Task<CoreWebView2> InitializeAsync()
    {
        await webView.EnsureCoreWebView2Async(environment);
        var core = webView.CoreWebView2;
        core.Settings.AreDefaultContextMenusEnabled = true;
        core.Settings.IsStatusBarEnabled = true;

        if (onBasicAuth != null)
            core.BasicAuthenticationRequested += (_, e) => onBasicAuth(e);

        // 授权流程里再弹的窗口（例如第三方登录再跳转）在弹窗内导航，
        // 不再吞掉请求，避免二次弹窗同样报「无法打开」。
        core.NewWindowRequested += async (_, e) =>
        {
            e.Handled = true;
            if (closed) return;
            var isBlank = string.IsNullOrWhiteSpace(e.Uri)
                || e.Uri.Equals("about:blank", StringComparison.OrdinalIgnoreCase);
            if (isBlank)
            {
                // 弹窗内再 window.open('about:blank') 占位：同样给真实子弹窗。
                var deferral = e.GetDeferral();
                try
                {
                    var child = new PopupAuthWindow(environment, onBasicAuth, avatarScanScriptProvider, emailScanScriptProvider, onProfileCandidates) { Owner = this };
                    child.Show();
                    e.NewWindow = await child.InitializeAsync();
                }
                catch { }
                finally { deferral.Complete(); }
                return;
            }
            if (MuseUrlHelper.IsPopupAuthUrl(e.Uri) || MuseUrlHelper.IsMusePage(e.Uri))
                core.Navigate(e.Uri);
            else
                App.TryOpenUrl(e.Uri);
        };
        core.NavigationStarting += (_, e) =>
        {
            if (closed || !MuseUrlHelper.IsAllowedNavigationUri(e.Uri))
                e.Cancel = true;
        };
        core.WindowCloseRequested += (_, _) =>
        {
            if (!closed) Close();
        };
        // Meta 账号中心 / muse.ai 弹窗加载完成时扫描登录邮箱与头像并回填当前账号；
        // 连接器等第三方授权页不扫，避免误认他人邮箱/头像。页面先渲染默认头像、
        // 真实头像随后换上，故延迟扫三轮，由回填方等候选稳定后才保存头像。
        core.NavigationCompleted += (_, e) =>
        {
            if (closed || !e.IsSuccess || onProfileCandidates == null) return;
            var url = core.Source ?? "";
            if (!MuseUrlHelper.IsMetaAccountsCenterPage(url) && !MuseUrlHelper.IsMusePage(url)) return;
            _ = ScanProfileCandidatesAsync(core, ++profileScanGeneration);
        };
        core.DocumentTitleChanged += (_, _) =>
        {
            if (!closed && !string.IsNullOrWhiteSpace(core.DocumentTitle))
                Title = core.DocumentTitle;
        };
        return core;
    }

    private async Task ScanProfileCandidatesAsync(CoreWebView2 core, int generation)
    {
        var elapsedMs = 0;
        foreach (var delayMs in new[] { 1200, 3500, 4000 })
        {
            try
            {
                await Task.Delay(delayMs);
                elapsedMs += delayMs;
                if (closed || generation != profileScanGeneration) return;
                var emailRaw = await core.ExecuteScriptAsync(
                    emailScanScriptProvider?.Invoke() ?? EmailHelper.BuildScanScript(""));
                var avatarRaw = await core.ExecuteScriptAsync(
                    avatarScanScriptProvider?.Invoke() ?? AvatarHelper.BuildScanScript("", ""));
                if (!closed && generation == profileScanGeneration)
                    onProfileCandidates?.Invoke(emailRaw, avatarRaw, elapsedMs);
            }
            catch { return; }
        }
    }
}
