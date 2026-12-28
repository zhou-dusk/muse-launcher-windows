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

    /// <summary>有密码且已注入加密钩子时，落盘地址去掉密码，密码密文单独返回。</summary>
    private static string StoredProxy(Account account, out string? proxySecret)
    {
        proxySecret = null;
        if (ProxySecretProtector.Protect == null || string.IsNullOrEmpty(account.Proxy))
            return account.Proxy;
        ProxyConfiguration? parsed;
        try { parsed = ProxyConfiguration.Parse(account.Proxy); }
        catch (FormatException) { return account.Proxy; }
        if (parsed?.Password is not { Length: > 0 } password)
            return account.Proxy;
        var secret = ProxySecretProtector.Protect(password);
        if (string.IsNullOrEmpty(secret)) return account.Proxy;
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

    /// <summary>把解密出的密码拼回代理地址；解密失败则保留无密码地址（代理会认证失败但不丢账号）。</summary>
    private static string RestoreProxy(string storedProxy, string? proxySecret)
    {
        if (string.IsNullOrEmpty(proxySecret) || ProxySecretProtector.Unprotect == null)
            return storedProxy;
        var password = ProxySecretProtector.Unprotect(proxySecret);
        if (string.IsNullOrEmpty(password)) return storedProxy;
        var at = storedProxy.LastIndexOf('@');
        if (at < 0) return storedProxy;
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
                        account.Proxy = RestoreProxy(account.Proxy, proxySecret.GetString());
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
