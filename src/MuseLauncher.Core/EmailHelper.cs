using System.Text.RegularExpressions;

namespace MuseLauncher.Core;

/// <summary>
/// 登录邮箱的规范化与页面文本提取。只做本机识别，不外传；
/// 提取时排除 example/noreply 等明显占位与图片文件名误报。
/// </summary>
public static partial class EmailHelper
{
    public const int MaxLength = 320;

    [GeneratedRegex(@"[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,24}",
        RegexOptions.CultureInvariant)]
    private static partial Regex EmailRegex();

    private static readonly HashSet<string> PlaceholderLocals = new(StringComparer.OrdinalIgnoreCase)
    {
        "noreply", "no-reply", "no_reply", "donotreply", "do-not-reply",
        "example", "test", "testing", "placeholder", "your-email", "youremail",
        "your_email", "email", "user", "username", "name", "someone", "anyone",
        "admin@example", "support@example",
    };

    private static readonly HashSet<string> PlaceholderDomains = new(StringComparer.OrdinalIgnoreCase)
    {
        "example.com", "example.org", "example.net", "example.cn",
        "test.com", "test.org", "localhost", "domain.com", "yourdomain.com",
        "placeholder.com",
    };

    // 资源文件名（如 icon@2x.png）会被正则误认，排除文件扩展名式 TLD。
    private static readonly HashSet<string> FileExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        "png", "jpg", "jpeg", "gif", "svg", "webp", "bmp", "ico", "css", "js",
        "json", "html", "woff", "woff2", "ttf", "mp4", "mp3", "pdf", "zip",
    };

    /// <summary>规范化邮箱：去空白、域名转小写；无效或占位返回空。</summary>
    public static string Normalize(string? value)
    {
        var v = (value ?? "").Trim().Trim('.', ',', ';', ':', '<', '>', '(', ')', '[', ']', '"', '\'');
        if (v.Length is 0 or > MaxLength) return "";
        var at = v.IndexOf('@');
        if (at <= 0 || at != v.LastIndexOf('@') || at == v.Length - 1) return "";
        var local = v[..at];
        var domain = v[(at + 1)..].ToLowerInvariant();
        if (local.StartsWith('.') || local.EndsWith('.') || local.Contains("..")) return "";
        if (domain.StartsWith('.') || domain.StartsWith('-') || domain.EndsWith('.')
            || domain.EndsWith('-') || domain.Contains("..") || !domain.Contains('.')) return "";
        var match = EmailRegex().Match(v);
        if (!match.Success || match.Value.Length != v.Length) return "";
        if (IsPlaceholder(local, domain)) return "";
        return local + "@" + domain;
    }

    public static bool IsValid(string? value) => Normalize(value).Length > 0;

    private static bool IsPlaceholder(string local, string domain)
    {
        if (PlaceholderLocals.Contains(local) || PlaceholderDomains.Contains(domain)) return true;
        if (domain.EndsWith(".example", StringComparison.OrdinalIgnoreCase)
            || domain.EndsWith(".test", StringComparison.OrdinalIgnoreCase)
            || domain.EndsWith(".invalid", StringComparison.OrdinalIgnoreCase)
            || domain.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase)) return true;
        var tld = domain[(domain.LastIndexOf('.') + 1)..];
        return FileExtensions.Contains(tld);
    }

    /// <summary>从任意文本中取第一个合理邮箱；找不到返回空。</summary>
    public static string ExtractFirst(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        foreach (Match match in EmailRegex().Matches(text))
        {
            var email = Normalize(match.Value);
            if (email.Length > 0) return email;
        }
        return "";
    }

    /// <summary>从候选列表中取第一个合理邮箱；找不到返回空。</summary>
    public static string ExtractFirst(IEnumerable<string?>? candidates)
    {
        if (candidates == null) return "";
        foreach (var candidate in candidates)
        {
            var email = ExtractFirst(candidate);
            if (email.Length > 0) return email;
        }
        return "";
    }

    /// <summary>
    /// 页面只读扫描脚本：页面文本 + local/sessionStorage 中的邮箱候选，
    /// 去重限量，返回 JSON 数组字符串；合理性过滤由 ExtractFirst 完成。
    /// </summary>
    public const string ScanScript = """
        (function(){try{var re=/[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,24}/g;
        var seen={},out=[];
        function scan(t){if(!t||out.length>=20)return;var m=String(t).slice(0,200000).match(re);
        if(!m)return;for(var i=0;i<m.length&&out.length<20;i++){var v=m[i];
        if(!seen[v]){seen[v]=1;out.push(v);}}}
        function scanStore(s){try{for(var i=0;i<s.length&&out.length<20;i++){
        var k=s.key(i);scan(k);scan(s.getItem(k));}}catch(e){}}
        scanStore(localStorage);scanStore(sessionStorage);
        scan(document.body?document.body.innerText:'');
        return JSON.stringify(out);}catch(e){return '[]'}})()
        """;

    /// <summary>日志用域名（不记录邮箱全文）。</summary>
    public static string DomainOf(string? email)
    {
        var normalized = Normalize(email);
        var at = normalized.IndexOf('@');
        return at > 0 ? normalized[(at + 1)..] : "";
    }
}
