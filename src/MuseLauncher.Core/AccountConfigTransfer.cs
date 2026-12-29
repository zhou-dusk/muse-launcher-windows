using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MuseLauncher.Core;

/// <summary>全局设置快照（随导入导出可选携带）。</summary>
public sealed class GlobalSettingsSnapshot
{
    public bool IsDarkTheme { get; set; }
    public string Language { get; set; } = "";
    public string DownloadDirectory { get; set; } = "";
    /// <summary>侧栏背景预设 id（图片背景不随配置迁移，导入时忽略 image）。</summary>
    public string SidebarBackground { get; set; } = "";
}

/// <summary>
/// 仅账号配置（.json）：不含登录 Cookie、不含代理密码，可分享备份。
/// AvatarImage 为 base64（可空），Proxy 已去掉密码。
/// </summary>
public sealed class ConfigAccount
{
    public string Name { get; set; } = "";
    public string Avatar { get; set; } = "m";
    public string Color { get; set; } = "";
    public string Role { get; set; } = "";
    public string Email { get; set; } = "";
    public bool EmailManual { get; set; }
    public List<string> Tags { get; set; } = new();
    public int Order { get; set; }
    public bool Pinned { get; set; }
    public string Proxy { get; set; } = "";
    public bool ForceProxy { get; set; }
    public string? AvatarImageBase64 { get; set; }
    public string AvatarExtension { get; set; } = "";
    /// <summary>手动头像标记；null = 旧包无此字段，有图片时按手动处理。</summary>
    public bool? AvatarManual { get; set; }
}

public sealed class ConfigBundle
{
    public int Version { get; set; } = 1;
    public DateTimeOffset CreatedUtc { get; set; } = DateTimeOffset.UtcNow;
    public List<ConfigAccount> Accounts { get; set; } = new();
    public GlobalSettingsSnapshot? Settings { get; set; }
}

public enum ImportConflictMode
{
    Append,
    Overwrite,
    Skip,
}

public enum ImportItemAction
{
    Add,
    Overwrite,
    Skip,
}

/// <summary>导入预览/计划的一项：是否与本机同名冲突、按冲突模式将执行的动作。</summary>
public sealed record ImportPlanItem(int Index, string Name, bool HasConflict, ImportItemAction Action);

public static class AccountConfigTransfer
{
    public const int MaximumAccounts = 200;
    public const long MaximumFileBytes = 32L * 1024 * 1024;

    /// <summary>头像扩展名白名单，与 .musecred（CredentialArchive）口径一致；其余一律拒绝。</summary>
    private static readonly HashSet<string> AllowedAvatarExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".bmp", ".gif", ".webp",
    };

    /// <summary>白名单内返回小写扩展名，否则返回空（调用方据此拒绝，绝不把原值拼进路径）。</summary>
    public static string NormalizeAvatarExtension(string? raw)
    {
        var ext = (raw ?? "").Trim().ToLowerInvariant();
        return AllowedAvatarExtensions.Contains(ext) ? ext : "";
    }

    public static bool IsAllowedAvatarExtension(string? raw) => NormalizeAvatarExtension(raw).Length > 0;

    /// <summary>
    /// 把单个文件名解析到指定目录的直接子文件：文件名含分隔符/盘符/.. 或规范化后
    /// 不在目录内一律抛 InvalidDataException。头像等导入落盘必须经此校验。
    /// </summary>
    public static string ResolvePathWithinDirectory(string directory, string fileName)
    {
        if (string.IsNullOrWhiteSpace(directory))
            throw new InvalidDataException("目标目录无效");
        if (string.IsNullOrWhiteSpace(fileName)
            || fileName.IndexOfAny(['/', '\\', ':', '\0']) >= 0
            || fileName is "." or ".."
            || Path.IsPathRooted(fileName))
            throw new InvalidDataException("文件名无效，已拒绝写入");
        var root = Path.GetFullPath(directory);
        var target = Path.GetFullPath(Path.Combine(root, fileName));
        var parent = Path.GetDirectoryName(target);
        var rootTrimmed = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (!string.Equals(parent, rootTrimmed.Length == 0 ? root : rootTrimmed,
                StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("目标路径超出允许目录，已拒绝写入");
        return target;
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>去掉代理地址中的密码（保留协议/用户名/主机/端口）；无法解析时保守地去掉整个 userinfo。</summary>
    public static string StripProxyPassword(string? proxy)
    {
        var value = (proxy ?? "").Trim();
        if (value.Length == 0) return "";
        try
        {
            var parsed = ProxyConfiguration.Parse(value);
            if (parsed == null) return "";
            if (!parsed.HasCredentials) return parsed.DisplayAddress;
            var scheme = parsed.Protocol switch
            {
                ProxyProtocol.Http => "http",
                ProxyProtocol.Https => "https",
                _ => "socks5",
            };
            return scheme + "://" + Uri.EscapeDataString(parsed.Username!) + "@"
                + parsed.DisplayAddress[(scheme.Length + 3)..];
        }
        catch (Exception)
        {
            var schemeEnd = value.IndexOf("://", StringComparison.Ordinal);
            var authorityStart = schemeEnd < 0 ? 0 : schemeEnd + 3;
            var at = value.LastIndexOf('@');
            return at > authorityStart ? value[..authorityStart] + value[(at + 1)..] : value;
        }
    }

    public static ConfigBundle BuildConfigBundle(
        IReadOnlyList<Account> accounts,
        GlobalSettingsSnapshot? settings,
        Func<Account, (byte[]? Image, string Extension)>? avatarLoader = null)
    {
        var bundle = new ConfigBundle { Settings = settings };
        for (var i = 0; i < accounts.Count; i++)
        {
            var account = accounts[i];
            var item = new ConfigAccount
            {
                Name = account.Name,
                Avatar = account.Avatar,
                Color = account.Color,
                Role = account.Role,
                Email = EmailHelper.Normalize(account.Email),
                EmailManual = account.EmailManual && EmailHelper.IsValid(account.Email),
                Tags = new List<string>(account.Tags),
                Order = i,
                Pinned = account.Pinned,
                Proxy = StripProxyPassword(account.Proxy),
                ForceProxy = account.ForceProxy,
                AvatarManual = account.AvatarManual && account.AvatarImage.Length > 0,
            };
            var (image, extension) = avatarLoader?.Invoke(account) ?? (null, "");
            if (image is { Length: > 0 })
            {
                var normalizedExtension = NormalizeAvatarExtension(extension);
                if (normalizedExtension.Length == 0)
                    throw new InvalidDataException("头像扩展名不受支持，未导出");
                item.AvatarImageBase64 = Convert.ToBase64String(image);
                item.AvatarExtension = normalizedExtension;
            }
            bundle.Accounts.Add(item);
        }
        return bundle;
    }

    public static string ToJson(ConfigBundle bundle)
        => JsonSerializer.Serialize(bundle, JsonOptions);

    public static ConfigBundle ParseJson(string json)
    {
        ConfigBundle? bundle;
        try { bundle = JsonSerializer.Deserialize<ConfigBundle>(json, JsonOptions); }
        catch (JsonException ex) { throw new InvalidDataException("配置文件不是有效的 JSON", ex); }
        if (bundle == null || bundle.Version < 1 || bundle.Version > 1)
            throw new InvalidDataException("配置文件版本不受支持");
        bundle.Accounts ??= new();
        if (bundle.Accounts.Count > MaximumAccounts)
            throw new InvalidDataException("账号数量超过导入上限");
        foreach (var account in bundle.Accounts)
        {
            if (account == null || string.IsNullOrWhiteSpace(account.Name))
                throw new InvalidDataException("配置文件中有账号缺少名称");
            account.Name = account.Name.Trim();
            account.Avatar = string.IsNullOrWhiteSpace(account.Avatar) ? "m" : account.Avatar;
            account.Color = AccountJsonCodec.NormalizeColor(account.Color);
            account.Role ??= "";
            account.Email = EmailHelper.Normalize(account.Email);
            if (account.Email.Length == 0) account.EmailManual = false;
            account.Tags ??= new();
            // 纵深防御：即便文件里带了代理密码，配置导入也不接受。
            account.Proxy = StripProxyPassword(account.Proxy);
            // 头像扩展名白名单（与 .musecred 一致）：带图片时必须在白名单内，
            // 形如 /../../evil.bat 的穿越扩展名整包拒绝；无图片时不保留扩展名。
            account.AvatarExtension = NormalizeAvatarExtension(account.AvatarExtension);
            account.AvatarManual = (account.AvatarManual ?? !string.IsNullOrEmpty(account.AvatarImageBase64))
                && !string.IsNullOrEmpty(account.AvatarImageBase64);
            if (!string.IsNullOrEmpty(account.AvatarImageBase64))
            {
                if (account.AvatarExtension.Length == 0)
                    throw new InvalidDataException("配置文件中有头像扩展名不受支持");
                try { _ = Convert.FromBase64String(account.AvatarImageBase64); }
                catch (FormatException ex) { throw new InvalidDataException("配置文件中有头像数据损坏", ex); }
            }
            else
            {
                account.AvatarImageBase64 = null;
                account.AvatarExtension = "";
            }
        }
        bundle.Accounts = bundle.Accounts.OrderBy(a => a.Order).ToList();
        return bundle;
    }

    public static bool IsConfigJsonFile(string path, ReadOnlySpan<byte> head)
    {
        if (path.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) return true;
        if (path.EndsWith(".musecred", StringComparison.OrdinalIgnoreCase)) return false;
        var text = Encoding.UTF8.GetString(head);
        return text.TrimStart().StartsWith('{');
    }

    /// <summary>按同名（忽略大小写与首尾空白）判定冲突，并按模式给出每项动作。</summary>
    public static IReadOnlyList<ImportPlanItem> PlanImport(
        IEnumerable<string> existingNames,
        IReadOnlyList<string> incomingNames,
        ImportConflictMode mode)
    {
        var existing = new HashSet<string>(
            existingNames.Select(n => (n ?? "").Trim()), StringComparer.OrdinalIgnoreCase);
        var plan = new List<ImportPlanItem>(incomingNames.Count);
        for (var i = 0; i < incomingNames.Count; i++)
        {
            var name = (incomingNames[i] ?? "").Trim();
            var conflict = existing.Contains(name);
            var action = !conflict ? ImportItemAction.Add
                : mode switch
                {
                    ImportConflictMode.Overwrite => ImportItemAction.Overwrite,
                    ImportConflictMode.Skip => ImportItemAction.Skip,
                    _ => ImportItemAction.Add,
                };
            plan.Add(new ImportPlanItem(i, name, conflict, action));
            // 同一批次内重名：追加模式下后续项仍追加；覆盖/跳过时按已存在处理。
            existing.Add(name);
        }
        return plan;
    }
}
