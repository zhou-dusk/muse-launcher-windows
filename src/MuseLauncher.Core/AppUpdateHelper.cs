using System.Text;
using System.Text.Json;

namespace MuseLauncher.Core;

/// <summary>
/// 应用内在线更新检查与版本比较工具（对接 GitHub Releases，纯逻辑层可单测）。
/// </summary>
public static class AppUpdateHelper
{
    public const string ReleasesApiUrl =
        "https://api.github.com/repos/zhou-dusk/muse-launcher-windows/releases/latest";
    public const string ReleasesWebUrl =
        "https://github.com/zhou-dusk/muse-launcher-windows/releases/latest";
    public static readonly long AutoCheckIntervalMs = (long)TimeSpan.FromHours(24).TotalMilliseconds;

    /// <summary>轻量升级包下载大小上限（现行 patch 远小于此，超限视为异常资产拒绝）。</summary>
    public const long MaximumPatchAssetBytes = 128L * 1024 * 1024;
    /// <summary>完整包下载大小上限（现行完整包约 69 MB，留足增长空间）。</summary>
    public const long MaximumFullAssetBytes = 512L * 1024 * 1024;

    public static long MaximumAssetBytes(bool isPatch)
        => isPatch ? MaximumPatchAssetBytes : MaximumFullAssetBytes;

    /// <summary>
    /// 校验 GitHub asset digest（"sha256:&lt;64 位 hex&gt;"，也接受裸 hex），
    /// 成功时输出小写 hex。缺失/格式不对返回 false，调用方必须拒绝该资产。
    /// </summary>
    public static bool TryNormalizeSha256Digest(string? raw, out string hex)
    {
        hex = "";
        var value = (raw ?? "").Trim();
        if (value.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
            value = value["sha256:".Length..].Trim();
        if (value.Length != 64) return false;
        foreach (var ch in value)
            if (!char.IsAsciiHexDigit(ch)) return false;
        hex = value.ToLowerInvariant();
        return true;
    }

    /// <summary>资产是否可下载：大小在上限内且带有效 GitHub digest（缺失即拒绝，不降级）。</summary>
    public static bool IsHttpsUrl(string? url)
        => Uri.TryCreate(url, UriKind.Absolute, out var uri)
            && uri.Scheme == Uri.UriSchemeHttps;

    public static bool IsDownloadableAsset(long sizeBytes, bool isPatch, string? digest)
        => sizeBytes > 0 && sizeBytes <= MaximumAssetBytes(isPatch)
            && TryNormalizeSha256Digest(digest, out _);

    /// <summary>期望资产文件名（与 build.ps1 / pack_patch.py 产出一致）；旧版/异名资产不接受，防降级。</summary>
    public static string ExpectedAssetName(string version, bool isPatch)
        => isPatch
            ? $"MuseLauncher-win-x64-v{NormalizeVersion(version)}-patch.zip"
            : $"MuseLauncher-win-x64-v{NormalizeVersion(version)}.zip";

    public sealed record UpdateAsset(
        string Url,
        string Name,
        long SizeBytes,
        bool IsPatch,
        string Digest = "");

    public sealed record ReleaseInfo(
        string TagName,
        string VersionName,
        string Title,
        string Notes,
        string AssetUrl,
        string AssetName,
        long AssetSizeBytes,
        string HtmlUrl,
        string PatchAssetUrl = "",
        string PatchAssetName = "",
        long PatchAssetSizeBytes = 0L,
        string AssetDigest = "",
        string PatchAssetDigest = "")
    {
        public bool HasPatchAsset => !string.IsNullOrWhiteSpace(PatchAssetUrl);
        public bool HasFullAsset => !string.IsNullOrWhiteSpace(AssetUrl);
        /// <summary>可下载 = 有资产且大小合规且带有效 GitHub digest；digest 缺失不降级放行。</summary>
        public bool HasDownloadableAsset => SelectPreferredAsset() != null;

        /// <summary>
        /// 按优先级选择下载资产：默认优先轻量升级包，不存在或不可下载时回退完整包。
        /// 大小超限或 digest 缺失/无效的资产一律不选。
        /// </summary>
        public UpdateAsset? SelectPreferredAsset(bool preferPatch = true)
        {
            var patch = HasPatchAsset && IsHttpsUrl(PatchAssetUrl)
                && IsDownloadableAsset(PatchAssetSizeBytes, true, PatchAssetDigest)
                ? new UpdateAsset(PatchAssetUrl, PatchAssetName, PatchAssetSizeBytes, IsPatch: true, PatchAssetDigest)
                : null;
            var full = HasFullAsset && IsHttpsUrl(AssetUrl)
                && IsDownloadableAsset(AssetSizeBytes, false, AssetDigest)
                ? new UpdateAsset(AssetUrl, AssetName, AssetSizeBytes, IsPatch: false, AssetDigest)
                : null;
            return preferPatch ? patch ?? full : full ?? patch;
        }
    }

    public static bool ShouldAutoCheck(long lastCheckAtMs, long nowMs)
        => lastCheckAtMs <= 0 || (nowMs - lastCheckAtMs) >= AutoCheckIntervalMs;

    /// <summary>版本串是否可解析（数字段 + 可选预发布段）。</summary>
    public static bool IsValidVersion(string? raw) => TryParseVersion(raw, out _, out _);

    /// <summary>去掉前导 v/V 与首尾空白。</summary>
    public static string NormalizeVersion(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        var trimmed = raw.Trim();
        if (trimmed.StartsWith('v') || trimmed.StartsWith('V'))
            trimmed = trimmed[1..].Trim();
        return trimmed;
    }

    /// <summary>
    /// 比较远端版本是否严格高于当前版本（支持 1.0.4 vs 1.1.0、1.1.0-beta.1 vs 1.1.0、1.1.0-beta.1 vs 1.1.0-beta.2）。
    /// 规则：主次修订号相同的情况下，正式版 > 预发布版；同为预发布版时按字典序/数字尾段比较。
    /// </summary>
    public static bool IsNewerVersion(string? remoteRaw, string? currentRaw)
    {
        if (!TryParseVersion(remoteRaw, out var remoteParts, out var remotePre)) return false;
        if (!TryParseVersion(currentRaw, out var currentParts, out var currentPre)) return false;

        var maxLen = Math.Max(remoteParts.Length, currentParts.Length);
        for (var i = 0; i < maxLen; i++)
        {
            var rv = i < remoteParts.Length ? remoteParts[i] : 0;
            var cv = i < currentParts.Length ? currentParts[i] : 0;
            if (rv != cv) return rv > cv;
        }

        // 数字段完全相等：正式版（无 pre）严格高于预发布版（有 pre）
        if (string.IsNullOrEmpty(remotePre) && !string.IsNullOrEmpty(currentPre)) return true;
        if (!string.IsNullOrEmpty(remotePre) && string.IsNullOrEmpty(currentPre)) return false;
        if (string.IsNullOrEmpty(remotePre) && string.IsNullOrEmpty(currentPre)) return false;

        return ComparePreRelease(remotePre!, currentPre!) > 0;
    }

    /// <summary>
    /// 解析 GitHub Releases latest JSON。只认与 tag 版本精确对应的资产名
    /// （MuseLauncher-win-x64-v{版本}.zip / -patch.zip），旧版或异名资产不选，防降级；
    /// 同时带回 GitHub asset digest，下载与解压前必须验（缺失拒绝，见 SelectPreferredAsset）。
    /// </summary>
    public static ReleaseInfo? ParseReleaseJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;

            var tag = root.TryGetProperty("tag_name", out var tagProp) ? tagProp.GetString() ?? "" : "";
            var version = NormalizeVersion(tag);
            if (string.IsNullOrEmpty(version)) return null;

            var title = root.TryGetProperty("name", out var nameProp) ? nameProp.GetString() ?? "" : "";
            if (string.IsNullOrWhiteSpace(title)) title = tag;
            var rawBody = root.TryGetProperty("body", out var bodyProp) ? bodyProp.GetString() ?? "" : "";
            var htmlUrl = root.TryGetProperty("html_url", out var urlProp) ? urlProp.GetString() ?? "" : "";
            if (string.IsNullOrWhiteSpace(htmlUrl)) htmlUrl = ReleasesWebUrl;

            var assetUrl = "";
            var assetName = "";
            var assetSize = 0L;
            var assetDigest = "";

            var patchAssetUrl = "";
            var patchAssetName = "";
            var patchAssetSize = 0L;
            var patchAssetDigest = "";

            var expectedFull = ExpectedAssetName(version, isPatch: false);
            var expectedPatch = ExpectedAssetName(version, isPatch: true);

            if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
            {
                foreach (var asset in assets.EnumerateArray())
                {
                    if (asset.ValueKind != JsonValueKind.Object) continue;
                    var name = asset.TryGetProperty("name", out var an) ? an.GetString() ?? "" : "";
                    var dl = asset.TryGetProperty("browser_download_url", out var au) ? au.GetString() ?? "" : "";
                    var size = asset.TryGetProperty("size", out var asz) && asz.ValueKind == JsonValueKind.Number
                        && asz.TryGetInt64(out var sizeValue) ? sizeValue : 0L;
                    var digest = asset.TryGetProperty("digest", out var ad)
                        && ad.ValueKind == JsonValueKind.String ? ad.GetString() ?? "" : "";
                    if (string.IsNullOrWhiteSpace(dl)) continue;

                    if (string.Equals(name, expectedPatch, StringComparison.OrdinalIgnoreCase)
                        && patchAssetUrl.Length == 0)
                    {
                        patchAssetName = name;
                        patchAssetUrl = dl;
                        patchAssetSize = size;
                        patchAssetDigest = digest;
                    }
                    else if (string.Equals(name, expectedFull, StringComparison.OrdinalIgnoreCase)
                        && assetUrl.Length == 0)
                    {
                        assetName = name;
                        assetUrl = dl;
                        assetSize = size;
                        assetDigest = digest;
                    }
                }
            }

            return new ReleaseInfo(
                tag, version, title.Trim(), CleanReleaseNotes(rawBody),
                assetUrl, assetName, assetSize, htmlUrl,
                patchAssetUrl, patchAssetName, patchAssetSize,
                assetDigest, patchAssetDigest);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static bool IsPatchAssetName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        var lower = name.ToLowerInvariant();
        if (!lower.EndsWith(".zip", StringComparison.Ordinal)) return false;
        return lower.Contains("-patch") || lower.Contains("_patch")
            || lower.Contains("-update") || lower.Contains("_update");
    }

    /// <summary>将 GitHub Release Markdown 正文整理为适合原生弹窗阅读的清晰纯文本。</summary>
    public static string CleanReleaseNotes(string? rawBody)
    {
        if (string.IsNullOrWhiteSpace(rawBody)) return "";
        var lines = rawBody.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var sb = new StringBuilder();
        var prevBlank = false;
        foreach (var rawLine in lines)
        {
            var line = rawLine.Trim();
            if (line.Length == 0)
            {
                if (sb.Length > 0 && !prevBlank) sb.AppendLine();
                prevBlank = true;
                continue;
            }
            if (line.StartsWith("```")) continue;
            // 去除 Markdown 标题前缀 # / ## / ###
            while (line.StartsWith('#')) line = line[1..].TrimStart();
            // 列表项统一为 •
            if (line.StartsWith("- ") || line.StartsWith("* ")) line = "• " + line[2..].TrimStart();
            // 去掉粗体和行内代码标记
            line = line.Replace("**", "").Replace("`", "");
            if (line.Length == 0) continue;
            sb.AppendLine(line);
            prevBlank = false;
        }
        return sb.ToString().Trim();
    }

    private static bool TryParseVersion(string? raw, out int[] parts, out string? preRelease)
    {
        parts = Array.Empty<int>();
        preRelease = null;
        var s = NormalizeVersion(raw);
        if (string.IsNullOrEmpty(s)) return false;

        var plus = s.IndexOf('+');
        if (plus >= 0) s = s[..plus];
        var dash = s.IndexOf('-');
        if (dash >= 0)
        {
            preRelease = s[(dash + 1)..].Trim();
            s = s[..dash];
        }
        if (string.IsNullOrEmpty(s)) return false;

        var segments = s.Split('.');
        var nums = new int[segments.Length];
        for (var i = 0; i < segments.Length; i++)
        {
            var seg = segments[i].Trim();
            if (seg.Length == 0 || !int.TryParse(seg, out var value) || value < 0) return false;
            nums[i] = value;
        }
        parts = nums;
        return true;
    }

    private static int ComparePreRelease(string a, string b)
    {
        var aParts = a.Split('.');
        var bParts = b.Split('.');
        var len = Math.Max(aParts.Length, bParts.Length);
        for (var i = 0; i < len; i++)
        {
            if (i >= aParts.Length) return -1;
            if (i >= bParts.Length) return 1;
            var aIsNum = int.TryParse(aParts[i], out var an);
            var bIsNum = int.TryParse(bParts[i], out var bn);
            if (aIsNum && bIsNum)
            {
                if (an != bn) return an.CompareTo(bn);
            }
            else
            {
                var cmp = string.Compare(aParts[i], bParts[i], StringComparison.OrdinalIgnoreCase);
                if (cmp != 0) return cmp;
            }
        }
        return 0;
    }
}
