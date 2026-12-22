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
    private const int MaxDataUrlLength = 1500000;

    /// <summary>校验候选 URL：仅 https 图片、blob:https 地址或 data:image（png/jpeg/webp/gif），拒绝 http 与脚本类地址。</summary>
    public static bool IsAcceptableUrl(string? url)
    {
        var value = (url ?? "").Trim();
        if (value.Length == 0 || value.Length > MaxDataUrlLength) return false;
        if (value.Length > MaxUrlLength
            && !value.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase))
            return false;
        if (value.StartsWith("blob:https://", StringComparison.OrdinalIgnoreCase))
            return Uri.TryCreate(value["blob:".Length..], UriKind.Absolute, out var blobOrigin)
                && blobOrigin.Scheme == Uri.UriSchemeHttps;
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
    {
        var value = (url ?? "").Trim();
        if (value.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) return "data";
        if (value.StartsWith("blob:", StringComparison.OrdinalIgnoreCase)) return "blob";
        return Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Host.Length > 0
            ? uri.Host : "data";
    }

    /// <summary>
    /// 两次扫描的候选是否为同一张头像：https 地址忽略查询串与片段
    /// （CDN 签名参数会轮换，路径不变即同一图），data: 地址须完全一致。
    /// </summary>
    public static bool SameAvatarCandidateUrl(string? a, string? b)
    {
        var left = (a ?? "").Trim();
        var right = (b ?? "").Trim();
        if (left.Length == 0 || right.Length == 0) return false;
        if (string.Equals(left, right, StringComparison.Ordinal)) return true;
        return Uri.TryCreate(left, UriKind.Absolute, out var lu)
            && Uri.TryCreate(right, UriKind.Absolute, out var ru)
            && lu.Scheme == Uri.UriSchemeHttps && ru.Scheme == Uri.UriSchemeHttps
            && string.Equals(lu.Host, ru.Host, StringComparison.OrdinalIgnoreCase)
            && string.Equals(lu.AbsolutePath, ru.AbsolutePath, StringComparison.Ordinal);
    }

    /// <summary>头像确认扫描的最短等待：此前的候选可能还是页面默认头像，不落盘。</summary>
    public const int AvatarSettleMinElapsedMs = 10000;

    /// <summary>
    /// 多轮扫描时本轮候选是否可落盘。页面先渲染默认头像、真实头像随后换上，
    /// 单次早期扫描会把默认图存成账号头像（2026-12-22 实测）。规则：候选与
    /// 上一轮相同且已等满 <see cref="AvatarSettleMinElapsedMs"/> 才落盘；
    /// 最后一轮取最新候选（即使刚变化，也是目前最接近真实头像的一张，
    /// 下次点进账号仍会重新识别覆盖）。
    /// </summary>
    public static bool ShouldApplyCandidate(
        string? previousUrl, string? currentUrl, int elapsedMs, bool isFinalScan)
    {
        if (string.IsNullOrWhiteSpace(currentUrl)) return false;
        if (isFinalScan) return true;
        return elapsedMs >= AvatarSettleMinElapsedMs
            && SameAvatarCandidateUrl(previousUrl, currentUrl);
    }

    /// <summary>
    /// 页面只读扫描脚本：遍历 img、video、canvas 与带头像语义的背景图元素打分，
    /// 返回得分最高的至多 5 个候选 JSON（低分候选也返回，供日志诊断为何没读到）。
    /// 形象可能是动图、视频、canvas 动画或 blob 地址：video/canvas 额外加分
    /// （真实形象常是这类元素，页面里同时存在的默认图 img 不应抢先），
    /// 取图时由 BuildFetchScript 截取视频当前帧，canvas 直接导出当前帧。
    /// 排除：未加载完成、空白 canvas、svg、logo/icon/emoji 类、过大/过小、非近方形；
    /// 加分：邮箱行附近、alt/aria/class 含头像/profile/account、圆形裁剪、
    /// 位于按钮内、位于导航/侧栏区域。
    /// </summary>
    public const string ScanScript = """
        (function(){try{
        var emailRe=/[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,24}/;
        var bad=/logo|icon|emoji|sticker|sprite|banner|gift|badge/i;
        var hint=/avatar|profile|account|头像|个人资料|账户|账号/i;
        var out=[];
        var els=[];
        for(var i=0;i<document.images.length;i++)els.push({e:document.images[i],c:-1});
        var vids=document.getElementsByTagName('video');
        for(var i=0;i<vids.length;i++)els.push({e:vids[i],c:-1});
        var canvases=document.getElementsByTagName('canvas');
        for(var i=0;i<canvases.length;i++)els.push({e:canvases[i],c:i});
        try{var bgs=document.querySelectorAll(
          '[class*="avatar"],[class*="Avatar"],[class*="profile"],[class*="Profile"],[aria-label*="avatar"],[aria-label*="Avatar"]');
          for(var i=0;i<bgs.length;i++)els.push({e:bgs[i],c:-1});}catch(e){}
        for(var i=0;i<els.length;i++){var img=els[i].e;var canvasIndex=els[i].c;
        var isVideo=img.tagName==='VIDEO';
        var isCanvas=img.tagName==='CANVAS';
        var r=img.getBoundingClientRect();
        var w=r.width,h=r.height;
        if(w<20||w>160||h<20||h>160)continue;
        var ratio=w/h;if(ratio<0.7||ratio>1.43)continue;
        var src='';
        if(isVideo){
          if(img.readyState<2||img.videoWidth<24||img.videoHeight<24)continue;
          src=img.poster||img.currentSrc||img.src||'';
        }else if(isCanvas){
          if(img.width<24||img.height<24)continue;
          try{var ctx=img.getContext('2d');
            var px=ctx.getImageData(0,0,img.width,img.height).data;
            var opaque=0,total=0;
            for(var k=3;k<px.length;k+=16){total++;if(px[k]>16)opaque++;}
            if(total&&opaque/total<0.02)continue;
            src=img.toDataURL('image/png')+'#canvas='+canvasIndex;}catch(e){continue;}
        }else if(img.tagName==='IMG'){
          if(!img.complete||img.naturalWidth<24||img.naturalHeight<24)continue;
          src=img.currentSrc||img.src||'';
        }else{
          try{var bg=getComputedStyle(img).backgroundImage||'';
            var m=bg.match(/url\(["']?([^"')]+)["']?\)/);
            src=m?m[1]:'';}catch(e){continue;}
        }
        if(!src)continue;
        if(src.length>4096&&src.indexOf('data:image/png')!==0)continue;
        if(src.length>1500000)continue;
        if(/^data:image\/svg/i.test(src)||/\.svg(\?|$)/i.test(src))continue;
        if(!/^https:\/\//i.test(src)&&!/^data:image\//i.test(src)
          &&!/^blob:https:\/\//i.test(src))continue;
        var label=((img.alt||'')+' '+(img.getAttribute('aria-label')||'')+' '+(img.title||'')
          +' '+(typeof img.className==='string'?img.className:'')+' '+(img.id||''));
        if(bad.test(label)||bad.test(src.slice(0,512)))continue;
        var score=(isVideo||isCanvas)?25:0;
        if(hint.test(label))score+=50;
        var node=img,nearEmail=false,nearHint=false,inButton=false,inNav=false;
        for(var d=0;d<6&&node;d++){node=node.parentElement;if(!node)break;
          var t=(node.innerText||'').slice(0,500);
          if(emailRe.test(t))nearEmail=true;
          var nl=((node.getAttribute&&node.getAttribute('aria-label'))||'')
            +' '+(typeof node.className==='string'?node.className:'');
          if(hint.test(nl))nearHint=true;
          if(node.tagName==='BUTTON'||node.tagName==='A'
            ||(node.getAttribute&&node.getAttribute('role')==='button'))inButton=true;
          if(node.tagName==='NAV'||node.tagName==='ASIDE'||node.tagName==='HEADER')inNav=true;}
        if(nearEmail)score+=60;
        if(nearHint)score+=30;
        if(inButton)score+=15;
        if(inNav)score+=15;
        try{var cs=getComputedStyle(img);
          var rad=parseFloat(cs.borderTopLeftRadius)||0;
          if(rad>=w*0.4)score+=20;}catch(e){}
        if(ratio>0.9&&ratio<1.11)score+=10;
        if(score>=15)out.push({u:src,s:score});}
        out.sort(function(a,b){return b.s-a.s;});
        var seen={},dedup=[];
        for(var i=0;i<out.length;i++){if(seen[out[i].u])continue;seen[out[i].u]=1;dedup.push(out[i]);}
        return JSON.stringify(dedup.slice(0,5));}catch(e){return '[]'}})()
        """;

    /// <summary>
    /// 在页面上下文取图脚本（异步，CDP awaitPromise）：候选来自 video/canvas 元素时
    /// 先用 canvas 序列截帧（16 帧、间隔 150ms，返回 {t:'frames'}，调用方拼 APNG；
    /// poster 可能还是默认图，截帧才是真实形象，空白帧则放弃）；
    /// 否则 fetch 带会话、限 2MB、只接受 image/*（保留 GIF/动图 WebP 原文件）；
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
            function capture(el,sw,sh){
              var side=Math.min(sw,sh,256);
              var canvas=document.createElement('canvas');
              canvas.width=side;canvas.height=side;
              var ctx=canvas.getContext('2d');
              var ss=Math.min(sw,sh);
              ctx.drawImage(el,(sw-ss)/2,(sh-ss)/2,ss,ss,0,0,side,side);
              try{var px=ctx.getImageData(0,0,side,side).data;
                var opaque=0,total=0;
                for(var i=3;i<px.length;i+=16){total++;if(px[i]>16)opaque++;}
                if(total&&opaque/total<0.02)return '';}catch(e){}
              var data=canvas.toDataURL('image/png');
              var comma=data.indexOf(',');
              return comma>0?JSON.stringify({t:'image/png',b:data.slice(comma+1)}):'';}
            function sleep(ms){return new Promise(function(r){setTimeout(r,ms);});}
            async function captureSequence(el,sw,sh){
              var frames=[],last='';
              for(var n=0;n<16;n++){
                var shot=capture(el,sw,sh);
                if(shot){var b=JSON.parse(shot).b;
                  if(b!==last){frames.push(b);last=b;}}
                if(n<15)await sleep(150);}
              if(frames.length>1)
                return JSON.stringify({t:'frames',delay:150,frames:frames});
              return frames.length?JSON.stringify({t:'image/png',b:frames[0]}):'';}
            try{
              var cm=url.match(/#canvas=(\d+)$/);
              if(cm){var cv=document.getElementsByTagName('canvas')[parseInt(cm[1],10)];
                if(cv&&cv.width>=24){var seq=await captureSequence(cv,cv.width,cv.height);
                  if(seq)return seq;}}
              var vids=document.getElementsByTagName('video');
              for(var i=0;i<vids.length;i++){var v=vids[i];
                if(v.poster!==url&&v.currentSrc!==url&&v.src!==url)continue;
                if(v.readyState<2||!v.videoWidth)continue;
                var seq2=await captureSequence(v,v.videoWidth,v.videoHeight);
                if(seq2)return seq2;}
            }catch(e){}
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
                var seq=await captureSequence(img,img.naturalWidth,img.naturalHeight);
                if(seq)return seq;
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

    /// <summary>是否为 WebP 图片（RIFF/WEBP 魔数）。</summary>
    public static bool IsWebP(byte[]? bytes)
        => bytes is { Length: >= 12 }
            && bytes[0] == (byte)'R' && bytes[1] == (byte)'I'
            && bytes[2] == (byte)'F' && bytes[3] == (byte)'F'
            && bytes[8] == (byte)'W' && bytes[9] == (byte)'E'
            && bytes[10] == (byte)'B' && bytes[11] == (byte)'P';

    /// <summary>
    /// 是否为动图 WebP：VP8X 扩展标志的动画位（0x02）置位，或存在 ANIM 块。
    /// 只扫文件头部的块表，不解码像素。
    /// </summary>
    public static bool IsAnimatedWebP(byte[]? bytes)
    {
        if (!IsWebP(bytes)) return false;
        var pos = 12;
        while (pos + 8 <= bytes!.Length)
        {
            var chunk = System.Text.Encoding.ASCII.GetString(bytes, pos, 4);
            var size = BitConverter.ToUInt32(bytes, pos + 4);
            if (chunk == "ANIM") return true;
            if (chunk == "VP8X" && size >= 1 && pos + 8 < bytes.Length
                && (bytes[pos + 8] & 0x02) != 0)
                return true;
            if (chunk is "VP8 " or "VP8L") return false; // 静态图数据块已出现
            var next = (long)pos + 8 + size + (size % 2);
            if (next <= pos || next > bytes.Length) return false;
            pos = (int)next;
        }
        return false;
    }
}
