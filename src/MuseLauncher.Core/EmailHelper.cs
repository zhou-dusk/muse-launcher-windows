using System.Text.Json;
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

    // 已知真实短域名：二级标签不足 3 字符也放行（锚定仍是主门槛）。
    private static readonly HashSet<string> KnownShortDomains = new(StringComparer.OrdinalIgnoreCase)
    {
        "qq.com", "126.com", "163.com", "yeah.net", "sina.com", "sohu.com",
        "139.com", "189.cn", "21cn.com", "x.io",
    };

    /// <summary>
    /// 自动识别邮箱的合理性门槛（手动填写/导入不走此门槛，短邮箱仍可手动保存）：
    /// 本地名至少 3 字符，域名二级标签至少 3 字符（已知短域名白名单除外），
    /// 各标签不以连字符开头/结尾。挡住 storage 编码串切出的 i@c.aa 类假片段；
    /// 代价是 bob@x.io、abc@ab.com 这类真实短邮箱自动读不到（可手动填，手动优先），
    /// 宁可不读也不读错。锚定（资料区/本人名字紧邻）是主门槛，长度只是辅助。
    /// </summary>
    public static bool IsPlausibleDetected(string? value)
    {
        var email = Normalize(value);
        if (email.Length == 0) return false;
        var at = email.IndexOf('@');
        var local = email[..at];
        var domain = email[(at + 1)..];
        if (local.Length < 3) return false;
        // @muse.ai 是 Muse 邮箱，不是登录邮箱，自动识别永不接受。
        if (domain.Equals("muse.ai", StringComparison.OrdinalIgnoreCase)
            || domain.EndsWith(".muse.ai", StringComparison.OrdinalIgnoreCase)) return false;
        var labels = domain.Split('.');
        if (labels.Length < 2) return false;
        foreach (var label in labels)
            if (label.Length == 0 || label.StartsWith('-') || label.EndsWith('-')) return false;
        if (labels[^2].Length < 3 && !KnownShortDomains.Contains(domain)) return false;
        return true;
    }

    /// <summary>已存邮箱是否明显是旧扫描切出的假片段（非手动时应清除，手动永不清除）。</summary>
    public static bool IsObviouslyFake(string? value)
        => !string.IsNullOrWhiteSpace(value) && !IsPlausibleDetected(value);

    /// <summary>从锚定扫描候选中取第一个合理邮箱；假片段跳过，找不到返回空。</summary>
    public static string ExtractDetected(IEnumerable<string?>? candidates)
    {
        if (candidates == null) return "";
        foreach (var candidate in candidates)
        {
            if (string.IsNullOrEmpty(candidate)) continue;
            foreach (Match match in EmailRegex().Matches(candidate))
            {
                var email = Normalize(match.Value);
                if (email.Length > 0 && IsPlausibleDetected(email)) return email;
            }
        }
        return "";
    }

    /// <summary>生成带本人名字锚定的邮箱扫描脚本（名字以 JSON 字面量注入）。</summary>
    public static string BuildScanScript(string? accountName)
        => ScanScript.Replace("__MY_NAME__",
            JsonSerializer.Serialize((accountName ?? "").Trim()));

    /// <summary>
    /// 页面只读扫描脚本：只扫页面可见文本，绝不扫 local/sessionStorage
    /// （storage 编码登录态/ID 会被正则切出 i@c.aa 类假邮箱，2026-12-29 实证）。
    /// 强锚定（须满足其一）：本人名字紧邻的紧凑容器（文本≤220字、高≤220px、
    /// 宽≤520px；资料页放宽 400字/420px/720px），或资料/设置/账号中心语义区
    /// （accountscenter 域名、settings/profile/account 路径，或容器/祖先带
    /// profile/account/avatar 语义）内的紧凑容器。普通页面散落邮箱不接受。
    /// 按锚定强度与容器大小打分，返回至多 10 个候选 JSON 数组字符串；
    /// 合理性过滤由 ExtractDetected 完成。必须经 BuildScanScript 注入账号名后执行。
    /// </summary>
    public const string ScanScript = """
        (function(){try{
        var myName=__MY_NAME__;
        var re=/[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,24}/g;
        var hint=/avatar|profile|account|settings|头像|个人资料|账户|账号|设置/i;
        var profilePage=/accountscenter\./i.test(location.hostname)
          ||/(settings|profile|account)/i.test(location.pathname);
        var scores={};
        var els=document.querySelectorAll('div,span,p,a,button,li,td,section,header,nav,aside');
        for(var i=0;i<els.length;i++){var el=els[i];
          var t=(el.innerText||'').trim();
          if(!t||t.length>400||t.indexOf('@')<0)continue;
          var r=el.getBoundingClientRect();
          if(r.width<=0||r.height<=0)continue;
          var compact=t.length<=220&&r.height<=220&&r.width<=520;
          var roomy=profilePage&&t.length<=400&&r.height<=420&&r.width<=720;
          if(!compact&&!roomy)continue;
          try{var cs=getComputedStyle(el);
            if(cs.display==='none'||cs.visibility==='hidden')continue;}catch(e){}
          var nameAnchor=myName.length>=2&&t.indexOf(myName)>=0;
          var zone=profilePage;
          if(!zone){var node=el;
            for(var d=0;d<5&&node;d++){node=node.parentElement;if(!node)break;
              var nl=((node.getAttribute&&node.getAttribute('aria-label'))||'')
                +' '+(typeof node.className==='string'?node.className:'')
                +' '+(node.id||'');
              if(hint.test(nl)){zone=true;break;}}}
          if(!nameAnchor&&!zone)continue;
          var m=t.match(re);if(!m)continue;
          var score=(nameAnchor?70:0)+(zone?40:0)+(compact?10:0)
            +Math.max(0,20-Math.floor(t.length/20));
          for(var j=0;j<m.length;j++){var v=m[j].toLowerCase();
            if(!(v in scores)||scores[v]<score)scores[v]=score;}}
        var out=Object.keys(scores).sort(function(a,b){return scores[b]-scores[a];});
        return JSON.stringify(out.slice(0,10));}catch(e){return '[]'}})()
        """;

    /// <summary>日志用域名（不记录邮箱全文）。</summary>
    public static string DomainOf(string? email)
    {
        var normalized = Normalize(email);
        var at = normalized.IndexOf('@');
        return at > 0 ? normalized[(at + 1)..] : "";
    }
}
