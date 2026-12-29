using System.Text.Encodings.Web;
using System.Text.Json;

namespace MuseLauncher.Core;

/// <summary>兼容旧账号数组，严格校验正数/唯一 ID，单条损坏留给调用方提示。</summary>
public static class AccountJsonCodec
{
    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static string? ToJson(IReadOnlyList<Account> accounts)
    {
        var ids = new HashSet<long>();
        var output = new List<Dictionary<string, object?>>();
        foreach (var account in accounts)
        {
            if (account.Id <= 0 || !ids.Add(account.Id) || string.IsNullOrWhiteSpace(account.Name))
                throw new InvalidDataException("账号 ID 或名称无效，未保存");
            var entry = new Dictionary<string, object?>
            {
                ["id"] = account.Id,
                ["name"] = account.Name,
                ["avatar"] = account.Avatar,
                ["avatarImage"] = account.AvatarImage,
                ["avatarManual"] = account.AvatarManual && account.AvatarImage.Length > 0,
                ["proxy"] = StoredProxy(account, out var proxySecret),
                ["color"] = account.Color,
                ["role"] = account.Role,
                ["email"] = EmailHelper.Normalize(account.Email),
                ["emailManual"] = account.EmailManual && EmailHelper.IsValid(account.Email),
                ["forceProxy"] = account.ForceProxy,
                ["pinned"] = account.Pinned,
                ["tags"] = account.Tags,
                ["quotaPercentUsed"] = account.QuotaPercentUsed,
                ["quotaResetsAt"] = account.QuotaResetsAt,
                ["quotaExtraLabel"] = account.QuotaExtraLabel,
                ["quotaFetchedAt"] = account.QuotaFetchedAt,
            };
            if (!string.IsNullOrWhiteSpace(account.AvatarImage))
                entry["avatarImage"] = account.AvatarImage.Trim();
            if (proxySecret != null)
                entry["proxySecret"] = proxySecret;
            output.Add(entry);
        }
        return JsonSerializer.Serialize(output, WriteOptions);
    }

    /// <summary>
    /// 落盘代理地址与密码密文：
    /// - 有明文密码且已注入加密钩子时必须加密成功，失败抛错阻止保存，绝不明文落盘；
    /// - 无明文密码但带着本机解不开的旧密文时原样透传，不抹掉；
    /// - 未注入钩子（单元测试等）保持旧明文格式。
    /// </summary>
    private static string StoredProxy(Account account, out string? proxySecret)
    {
        proxySecret = null;
        if (string.IsNullOrEmpty(account.Proxy))
            return account.Proxy;
        if (ProxySecretProtector.Protect == null)
        {
            // 无加密钩子时旧密文也无从处理：原样保留，避免丢弃。
            if (!string.IsNullOrEmpty(account.UndecryptableProxySecret)
                && !ProxyHasPassword(account.Proxy))
                proxySecret = account.UndecryptableProxySecret;
            return account.Proxy;
        }
        ProxyConfiguration? parsed;
        try { parsed = ProxyConfiguration.Parse(account.Proxy); }
        catch (FormatException)
        {
            // 无法解析的地址若形似带密码（userinfo 中有冒号），拒绝明文落盘；
            // 不带密码的旧格式原样保留，旧密文一并透传。
            if (LooksLikeProxyWithPassword(account.Proxy))
                throw new InvalidDataException("代理地址无法解析，未保存（避免代理密码明文落盘）");
            if (!string.IsNullOrEmpty(account.UndecryptableProxySecret))
                proxySecret = account.UndecryptableProxySecret;
            return account.Proxy;
        }
        if (parsed?.Password is not { Length: > 0 } password)
        {
            if (!string.IsNullOrEmpty(account.UndecryptableProxySecret))
                proxySecret = account.UndecryptableProxySecret;
            return account.Proxy;
        }
        string? secret;
        try { secret = ProxySecretProtector.Protect(password); }
        catch (Exception ex)
        {
            throw new InvalidDataException("代理密码加密失败，未保存（不会明文落盘）", ex);
        }
        if (string.IsNullOrEmpty(secret))
            throw new InvalidDataException("代理密码加密失败，未保存（不会明文落盘）");
        proxySecret = secret;
        var scheme = parsed.Protocol switch
        {
            ProxyProtocol.Http => "http",
            ProxyProtocol.Https => "https",
            _ => "socks5",
        };
        var authority = parsed.Host.Contains(':') ? "[" + parsed.Host + "]" : parsed.Host;
        return scheme + "://" + Uri.EscapeDataString(parsed.Username ?? "") + "@" + authority + ":" + parsed.Port;
    }

    private static bool ProxyHasPassword(string proxy)
    {
        try { return ProxyConfiguration.Parse(proxy)?.Password is { Length: > 0 }; }
        catch (FormatException) { return LooksLikeProxyWithPassword(proxy); }
    }

    /// <summary>userinfo 段（@ 之前）含冒号即形似带密码；仅用于拒绝明文落盘的保守判断。</summary>
    private static bool LooksLikeProxyWithPassword(string proxy)
    {
        var schemeEnd = proxy.IndexOf("://", StringComparison.Ordinal);
        var authority = schemeEnd < 0 ? proxy : proxy[(schemeEnd + 3)..];
        var at = authority.LastIndexOf('@');
        return at > 0 && authority[..at].Contains(':');
    }

    /// <summary>
    /// 把解密出的密码拼回代理地址。解密失败（换机/换用户/钩子未注入）时
    /// 保留无密码地址并把密文透传到账号上，下次保存原样写回，不永久丢失。
    /// </summary>
    private static string RestoreProxy(Account account, string storedProxy, string? proxySecret)
    {
        account.UndecryptableProxySecret = "";
        if (string.IsNullOrEmpty(proxySecret))
            return storedProxy;
        string? password = null;
        if (ProxySecretProtector.Unprotect != null)
        {
            try { password = ProxySecretProtector.Unprotect(proxySecret); }
            catch (Exception) { password = null; }
        }
        var at = storedProxy.LastIndexOf('@');
        if (string.IsNullOrEmpty(password) || at < 0)
        {
            account.UndecryptableProxySecret = proxySecret;
            return storedProxy;
        }
        return storedProxy[..at] + ":" + Uri.EscapeDataString(password) + storedProxy[at..];
    }

    /// <summary>规范化 #RRGGBB；无效返回空（按序自动配色），不因颜色损坏丢账号。</summary>
    internal static string NormalizeColor(string? value)
    {
        var v = (value ?? "").Trim();
        if (v.Length != 7 || v[0] != '#') return "";
        foreach (var ch in v.AsSpan(1))
            if (!char.IsAsciiHexDigit(ch)) return "";
        return "#" + v[1..].ToUpperInvariant();
    }

    public static List<Account>? FromJsonOrNull(string? raw) => FromJsonOrNull(raw, out _);

    public static List<Account>? FromJsonOrNull(string? raw, out bool skippedEntries)
    {
        skippedEntries = false;
        if (raw == null) return null;
        JsonDocument document;
        try { document = JsonDocument.Parse(raw); }
        catch (JsonException) { return null; }
        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Array) return null;
            var result = new List<Account>();
            var ids = new HashSet<long>();
            foreach (var item in document.RootElement.EnumerateArray())
            {
                try
                {
                    var id = item.GetProperty("id").GetInt64();
                    var name = item.GetProperty("name").GetString();
                    if (id <= 0 || string.IsNullOrWhiteSpace(name) || !ids.Add(id))
                    {
                        skippedEntries = true;
                        continue;
                    }
                    var account = new Account(id, name);
                    if (item.TryGetProperty("avatar", out var avatar) && avatar.ValueKind == JsonValueKind.String)
                        account.Avatar = avatar.GetString() ?? "m";
                    if (item.TryGetProperty("avatarImage", out var avatarImage) && avatarImage.ValueKind == JsonValueKind.String)
                        account.AvatarImage = (avatarImage.GetString() ?? "").Trim();
                    // 旧数据无 avatarManual 字段：已有图片头像视为手动选择，自动读取不覆盖。
                    if (item.TryGetProperty("avatarManual", out var avatarManual)
                        && avatarManual.ValueKind is JsonValueKind.True or JsonValueKind.False)
                        account.AvatarManual = avatarManual.ValueKind == JsonValueKind.True
                            && account.AvatarImage.Length > 0;
                    else
                        account.AvatarManual = account.AvatarImage.Length > 0;
                    if (item.TryGetProperty("proxy", out var proxy) && proxy.ValueKind == JsonValueKind.String)
                        account.Proxy = proxy.GetString() ?? "";
                    if (item.TryGetProperty("proxySecret", out var proxySecret) && proxySecret.ValueKind == JsonValueKind.String)
                        account.Proxy = RestoreProxy(account, account.Proxy, proxySecret.GetString());
                    if (item.TryGetProperty("color", out var color) && color.ValueKind == JsonValueKind.String)
                        account.Color = NormalizeColor(color.GetString());
                    if (item.TryGetProperty("role", out var role) && role.ValueKind == JsonValueKind.String)
                        account.Role = (role.GetString() ?? "").Trim();
                    if (item.TryGetProperty("email", out var email) && email.ValueKind == JsonValueKind.String)
                        account.Email = EmailHelper.Normalize(email.GetString());
                    if (account.Email.Length > 0
                        && item.TryGetProperty("emailManual", out var emailManual)
                        && emailManual.ValueKind == JsonValueKind.True)
                        account.EmailManual = true;
                    if (item.TryGetProperty("forceProxy", out var force) && force.ValueKind == JsonValueKind.True)
                        account.ForceProxy = true;
                    if (item.TryGetProperty("quotaPercentUsed", out var quotaUsed)
                        && quotaUsed.ValueKind == JsonValueKind.Number
                        && quotaUsed.TryGetDouble(out var quotaUsedValue)
                        && quotaUsedValue is >= 0 and <= 100)
                        account.QuotaPercentUsed = quotaUsedValue;
                    if (item.TryGetProperty("quotaResetsAt", out var quotaReset)
                        && quotaReset.ValueKind == JsonValueKind.Number
                        && quotaReset.TryGetInt64(out var quotaResetValue) && quotaResetValue > 0)
                        account.QuotaResetsAt = quotaResetValue;
                    if (item.TryGetProperty("quotaExtraLabel", out var quotaExtra)
                        && quotaExtra.ValueKind == JsonValueKind.String)
                        account.QuotaExtraLabel = (quotaExtra.GetString() ?? "").Trim();
                    if (item.TryGetProperty("quotaFetchedAt", out var quotaFetched)
                        && quotaFetched.ValueKind == JsonValueKind.Number
                        && quotaFetched.TryGetInt64(out var quotaFetchedValue) && quotaFetchedValue > 0)
                        account.QuotaFetchedAt = quotaFetchedValue;
                    if (item.TryGetProperty("pinned", out var pinned) && pinned.ValueKind == JsonValueKind.True)
                        account.Pinned = true;
                    if (item.TryGetProperty("tags", out var tags) && tags.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var tag in tags.EnumerateArray())
                            if (tag.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(tag.GetString()))
                                account.Tags.Add(tag.GetString()!);
                    }
                    result.Add(account);
                }
                catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
                {
                    skippedEntries = true;
                }
            }
            return result;
        }
    }
}
