using System.Text.Json;

namespace MuseLauncher.Core;

/// <summary>
/// 周额度抓取（与 Muse Pods 同链路）：页面内同源 fetch muse.ai 的
/// fetchSubscriptionAction 服务端动作，解析 percentUsed/resetsAt。
/// action ID 随站点发版变化：先用缓存 ID 直连，失败再扫已加载脚本块动态发现。
/// 非官方接口，失败静默、保留旧缓存；Cookie/Token 不出页面上下文。
/// </summary>
public static class QuotaHelper
{
    public sealed record Result(
        double PercentUsed, long ResetsAt, string ExtraLabel, string ActionId);

    /// <summary>构建页面内异步抓取脚本，返回 JSON 字符串。</summary>
    public static string BuildFetchScript(string? cachedActionId)
    {
        var cached = JsonSerializer.Serialize(
            IsValidActionId(cachedActionId) ? cachedActionId!.Trim() : "");
        return $$"""
            (async function(){
            function findId(text){
              var m=text.match(/createServerReference\(\s*["']([0-9a-f]{40,})["'][^)]*?["']fetchSubscriptionAction["']\s*\)/);
              if(m)return m[1];
              var idx=text.indexOf('fetchSubscriptionAction');
              while(idx>=0){
                var start=Math.max(0,idx-600),win=text.slice(start,idx+600);
                var re=/["']([0-9a-f]{40,})["']/g,mm,best=null,bestDist=1e9;
                while((mm=re.exec(win))!==null){
                  var dist=Math.abs((start+mm.index)-idx);
                  if(dist<bestDist){bestDist=dist;best=mm[1];}
                }
                if(best)return best;
                idx=text.indexOf('fetchSubscriptionAction',idx+1);
              }
              return null;
            }
            async function request(id){
              try{
                var r=await fetch('/',{method:'POST',credentials:'same-origin',
                  headers:{'Next-Action':id,'Accept':'text/x-component','Content-Type':'text/plain;charset=UTF-8'},
                  body:'[{"includeAgreement":false}]'});
                var t=await r.text();
                var pm=t.match(/percentUsed\\*"\s*:\s*([0-9]+(?:\.[0-9]+)?)/)||t.match(/percentUsed\s*[:=]\s*([0-9]+(?:\.[0-9]+)?)/);
                if(!pm)return null;
                var rm=t.match(/resetsAt\\*"\s*:\s*([0-9]+)/);
                var em=t.match(/topupRowValueLabel\\*"\s*:\s*\\*"([^"\\]{1,60})\\*"/);
                return {percentUsed:parseFloat(pm[1]),resetsAt:rm?parseFloat(rm[1]):0,
                        extraLabel:em?em[1]:'',actionId:id};
              }catch(e){return null;}
            }
            try{
              var cached={{cached}};
              if(cached){var hit=await request(cached);if(hit)return JSON.stringify(hit);}
              var seen={},urls=[];
              function add(u){
                try{var a=new URL(u,location.href).href;}catch(e){return;}
                if(seen[a]||!/\.js($|\?)/.test(a))return;
                seen[a]=true;urls.push(a);
              }
              var scripts=document.scripts||[];
              for(var i=0;i<scripts.length;i++)add(scripts[i].src);
              try{var res=performance.getEntriesByType('resource')||[];
                for(var j=0;j<res.length;j++)add(res[j].name);}catch(e){}
              urls.sort(function(a,b){
                function p(u){return /settings|subscription|account/i.test(u)?0:1;}
                return p(a)-p(b);});
              urls=urls.slice(0,250);
              for(var k=0;k<urls.length;k+=6){
                var texts=await Promise.all(urls.slice(k,k+6).map(function(u){
                  return fetch(u,{credentials:'same-origin'}).then(function(r){return r.text();})
                    .then(function(t){return t&&t.length<=4194304?t:'';}).catch(function(){return '';});
                }));
                for(var n=0;n<texts.length;n++){
                  if(!texts[n]||texts[n].indexOf('fetchSubscriptionAction')<0)continue;
                  var id=findId(texts[n]);
                  if(!id)continue;
                  var got=await request(id);
                  if(got)return JSON.stringify(got);
                }
              }
            }catch(e){}
            return '';
            })()
            """;
    }

    public static bool IsValidActionId(string? value)
    {
        var v = (value ?? "").Trim();
        return v.Length is >= 40 and <= 128 && v.All(char.IsAsciiHexDigit);
    }

    /// <summary>解析抓取脚本返回的 JSON；无效返回 null。</summary>
    public static Result? Parse(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        try
        {
            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (!root.TryGetProperty("percentUsed", out var used)
                || used.ValueKind != JsonValueKind.Number
                || !used.TryGetDouble(out var usedValue)
                || usedValue is < 0 or > 100 || double.IsNaN(usedValue))
                return null;
            long resetsAt = 0;
            if (root.TryGetProperty("resetsAt", out var reset)
                && reset.ValueKind == JsonValueKind.Number
                && reset.TryGetDouble(out var resetValue) && resetValue > 0)
                resetsAt = (long)resetValue;
            var extra = root.TryGetProperty("extraLabel", out var extraEl)
                && extraEl.ValueKind == JsonValueKind.String
                ? (extraEl.GetString() ?? "").Trim() : "";
            if (extra.Length > 60) extra = extra[..60];
            var actionId = root.TryGetProperty("actionId", out var idEl)
                && idEl.ValueKind == JsonValueKind.String
                ? (idEl.GetString() ?? "").Trim() : "";
            return new Result(usedValue, resetsAt, extra,
                IsValidActionId(actionId) ? actionId : "");
        }
        catch (JsonException) { return null; }
    }

    /// <summary>剩余百分比文案：无缓存 --，有缓存为整数。</summary>
    public static string RemainingText(Account account) =>
        account.QuotaRemainingPercent is int remaining ? remaining.ToString() : "--";

    /// <summary>悬停详情：剩余、重置时间、额外额度；无缓存返回空。</summary>
    public static string DetailText(Account account)
    {
        if (account.QuotaRemainingPercent is not int remaining) return "";
        var parts = new List<string> { $"周额度剩 {remaining}%" };
        if (account.QuotaResetsAt > 0)
        {
            var reset = DateTimeOffset.FromUnixTimeSeconds(account.QuotaResetsAt)
                .ToLocalTime();
            parts.Add($"{reset:MM-dd HH:mm} 重置");
        }
        if (account.QuotaExtraLabel.Length > 0)
            parts.Add("额外 " + account.QuotaExtraLabel);
        return string.Join(" · ", parts);
    }
}
