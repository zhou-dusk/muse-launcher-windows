using System.Text.Json;

namespace MuseLauncher.Core;

/// <summary>页面扫描到的头像候选（URL + 启发式得分）。</summary>
public sealed record AvatarCandidate(string Url, int Score);

/// <summary>
/// 登录头像的页面识别：扫描 img 并按启发式打分（账号中心邮箱行附近、
/// alt/aria 含头像/profile、圆形小图），排除 logo/图标/聊天图片。
/// 只做本机识别；图片字节在页面上下文 fetch（带会话）后回传本机保存。
/// </summary>
public static class AvatarHelper
{
    public const int MaxImageBytes = 2 * 1024 * 1024;
    public const int MinScore = 40;
    private const int MaxUrlLength = 4096;

    /// <summary>校验候选 URL：仅 https 图片或 data:image（png/jpeg/webp/gif），拒绝 http 与脚本类地址。</summary>
    public static bool IsAcceptableUrl(string? url)
    {
        var value = (url ?? "").Trim();
        if (value.Length is 0 or > MaxUrlLength) return false;
        if (value.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase))
        {
            var rest = value["data:image/".Length..];
            return rest.StartsWith("png", StringComparison.OrdinalIgnoreCase)
                || rest.StartsWith("jpeg", StringComparison.OrdinalIgnoreCase)
                || rest.StartsWith("webp", StringComparison.OrdinalIgnoreCase)
                || rest.StartsWith("gif", StringComparison.OrdinalIgnoreCase);
        }
        return Uri.TryCreate(value, UriKind.Absolute, out var uri)
            && uri.Scheme == Uri.UriSchemeHttps
            && !uri.AbsolutePath.EndsWith(".svg", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>解析扫描脚本返回的 JSON 数组（ExecuteScript 外层编码或裸 JSON 均可），按得分降序。</summary>
    public static List<AvatarCandidate> ParseCandidates(string? raw)
    {
        var result = new List<AvatarCandidate>();
        if (string.IsNullOrWhiteSpace(raw)) return result;
        try
        {
            using var outer = JsonDocument.Parse(raw);
            var json = outer.RootElement.ValueKind == JsonValueKind.String
                ? outer.RootElement.GetString() ?? "[]" : raw;
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return result;
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                if (!item.TryGetProperty("u", out var u) || u.ValueKind != JsonValueKind.String) continue;
                var url = (u.GetString() ?? "").Trim();
                if (!IsAcceptableUrl(url)) continue;
                var score = item.TryGetProperty("s", out var s) && s.TryGetInt32(out var v) ? v : 0;
                if (result.All(c => c.Url != url)) result.Add(new AvatarCandidate(url, score));
            }
        }
        catch (JsonException) { }
        return result.OrderByDescending(c => c.Score).ToList();
    }

    /// <summary>取得分最高且达到阈值的候选；没有返回 null（保留色块缩写）。</summary>
    public static AvatarCandidate? PickBest(IEnumerable<AvatarCandidate>? candidates)
        => candidates?.Where(c => c.Score >= MinScore && IsAcceptableUrl(c.Url))
            .OrderByDescending(c => c.Score).FirstOrDefault();

    /// <summary>日志用域名（不记录图片 URL 全文）。</summary>
    public static string DomainOf(string? url)
        => Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.Host : "data";

    /// <summary>
    /// 页面只读扫描脚本：遍历 img 打分，返回得分最高的至多 5 个候选 JSON。
    /// 排除：svg、logo/icon/emoji 类、过大/过小、非近方形；加分：邮箱行附近、
    /// alt/aria/class 含头像/profile/account、圆形裁剪、位于按钮内。
    /// </summary>
    public const string ScanScript = """
        (function(){try{
        var emailRe=/[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,24}/;
        var bad=/logo|icon|emoji|sticker|sprite|banner|gift|badge/i;
        var hint=/avatar|profile|account|头像|个人资料|账户|账号/i;
        var out=[];
        var imgs=document.images;
        for(var i=0;i<imgs.length;i++){var img=imgs[i];
        var src=img.currentSrc||img.src||'';
        if(!src||src.length>4096)continue;
        if(/^data:image\/svg/i.test(src)||/\.svg(\?|$)/i.test(src))continue;
        if(!/^https:\/\//i.test(src)&&!/^data:image\//i.test(src))continue;
        var r=img.getBoundingClientRect();
        var w=r.width,h=r.height;
        if(w<20||w>160||h<20||h>160)continue;
        var ratio=w/h;if(ratio<0.7||ratio>1.43)continue;
        if(img.naturalWidth&&img.naturalWidth<24)continue;
        var label=((img.alt||'')+' '+(img.getAttribute('aria-label')||'')+' '+(img.title||'')
          +' '+(typeof img.className==='string'?img.className:'')+' '+(img.id||''));
        if(bad.test(label)||bad.test(src))continue;
        var score=0;
        if(hint.test(label))score+=50;
        var node=img,nearEmail=false,nearHint=false,inButton=false;
        for(var d=0;d<5&&node;d++){node=node.parentElement;if(!node)break;
          var t=(node.innerText||'').slice(0,500);
          if(emailRe.test(t))nearEmail=true;
          var nl=((node.getAttribute&&node.getAttribute('aria-label'))||'')
            +' '+(typeof node.className==='string'?node.className:'');
          if(hint.test(nl))nearHint=true;
          if(node.tagName==='BUTTON'||node.tagName==='A'
            ||(node.getAttribute&&node.getAttribute('role')==='button'))inButton=true;}
        if(nearEmail)score+=60;
        if(nearHint)score+=30;
        if(inButton)score+=15;
        try{var cs=getComputedStyle(img);
          var rad=parseFloat(cs.borderTopLeftRadius)||0;
          if(rad>=w*0.4)score+=20;}catch(e){}
        if(ratio>0.9&&ratio<1.11)score+=10;
        if(score>=30)out.push({u:src,s:score});}
        out.sort(function(a,b){return b.s-a.s;});
        return JSON.stringify(out.slice(0,5));}catch(e){return '[]'}})()
        """;

    /// <summary>
    /// 在页面上下文取图脚本（异步，CDP awaitPromise）：fetch 带会话、限 2MB、只接受 image/*；
    /// fetch 失败（如 CDN 跨域）时退回 canvas 绘制同页 img（污染则失败）。
    /// 返回 JSON 字符串 {t:类型,b:base64}，失败返回空串。
    /// </summary>
    public static string BuildFetchScript(string url)
    {
        var literal = JsonSerializer.Serialize(url);
        return """
            (async function(){try{
            var url=__URL__;
            function toB64(buf){var bytes=new Uint8Array(buf);var s='';
              for(var i=0;i<bytes.length;i+=32768){
                s+=String.fromCharCode.apply(null,bytes.subarray(i,i+32768));}
              return btoa(s);}
            try{
              var ctl=new AbortController();
              var timer=setTimeout(function(){ctl.abort();},8000);
              var resp=await fetch(url,{credentials:'include',signal:ctl.signal});
              clearTimeout(timer);
              if(resp.ok){
                var type=(resp.headers.get('content-type')||'').split(';')[0].trim().toLowerCase();
                var blob=await resp.blob();
                if(blob.size>0&&blob.size<=__MAX__
                  &&(type.indexOf('image/')===0||blob.type.indexOf('image/')===0)){
                  var buf=await blob.arrayBuffer();
                  return JSON.stringify({t:type||blob.type,b:toB64(buf)});}
              }
            }catch(e){}
            try{
              var imgs=document.images;
              for(var i=0;i<imgs.length;i++){var img=imgs[i];
                if((img.currentSrc||img.src)!==url)continue;
                if(!img.naturalWidth)continue;
                var side=Math.min(img.naturalWidth,img.naturalHeight,256);
                var canvas=document.createElement('canvas');
                canvas.width=side;canvas.height=side;
                var ctx=canvas.getContext('2d');
                var sx=(img.naturalWidth-Math.min(img.naturalWidth,img.naturalHeight))/2;
                var sy=(img.naturalHeight-Math.min(img.naturalWidth,img.naturalHeight))/2;
                var ss=Math.min(img.naturalWidth,img.naturalHeight);
                ctx.drawImage(img,sx,sy,ss,ss,0,0,side,side);
                var data=canvas.toDataURL('image/png');
                var comma=data.indexOf(',');
                if(comma>0)return JSON.stringify({t:'image/png',b:data.slice(comma+1)});
              }
            }catch(e){}
            return '';}catch(e){return ''}})()
            """.Replace("__URL__", literal).Replace("__MAX__", MaxImageBytes.ToString());
    }

    /// <summary>校验回传图片字节：大小上限 + 常见图片魔数（png/jpeg/gif/webp/bmp）。</summary>
    public static bool IsAcceptableImage(byte[]? bytes)
    {
        if (bytes is not { Length: >= 8 and <= MaxImageBytes }) return false;
        if (bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47) return true;
        if (bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF) return true;
        if (bytes[0] == 0x47 && bytes[1] == 0x49 && bytes[2] == 0x46) return true;
        if (bytes[0] == 0x42 && bytes[1] == 0x4D) return true;
        return bytes[0] == 0x52 && bytes[1] == 0x49 && bytes[2] == 0x46 && bytes[3] == 0x46
            && bytes[8] == 0x57 && bytes[9] == 0x45 && bytes[10] == 0x42 && bytes[11] == 0x50;
    }
}
