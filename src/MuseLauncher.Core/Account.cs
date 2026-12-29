namespace MuseLauncher.Core;

/// <summary>
/// 账号元数据。登录数据由每账号独立的 WebView2 用户数据目录负责持久化。
/// </summary>
public class Account
{
    public Account(long id, string name)
    {
        Id = id;
        Name = name;
    }

    public long Id { get; }
    public string Name { get; set; } = "";

    /// <summary>头像：1-2 个字符或 emoji，默认 "m"</summary>
    public string Avatar { get; set; } = "m";

    /// <summary>自定义图片头像（可为应用数据 avatars 目录文件名，或本地图片完整路径；空表示使用文字头像）</summary>
    public string AvatarImage { get; set; } = "";

    /// <summary>true = 用户手动选择的图片头像，自动读取不覆盖；「恢复自动头像」清除。</summary>
    public bool AvatarManual { get; set; }

    /// <summary>代理地址，空 = 跟随系统网络</summary>
    public string Proxy { get; set; } = "";

    /// <summary>
    /// 本机无法解密的代理密码密文（换机/换用户后 DPAPI 解不开时保留透传，
    /// 保存时原样写回 proxySecret，绝不因一次保存把密文抹掉）。
    /// 仅本地持久化，不随导入导出迁移；用户改动代理地址时由编辑入口清除。
    /// </summary>
    public string UndecryptableProxySecret { get; set; } = "";

    /// <summary>取消浏览器的本机地址代理绕过；不是系统级防直连。</summary>
    public bool ForceProxy { get; set; }

    /// <summary>头像色块颜色 #RRGGBB；空 = 按列表顺序自动配 iPhone 机身色</summary>
    public string Color { get; set; } = "";

    /// <summary>角色 / 分组（如主力、实验、视频），显示在账号列表，可搜索</summary>
    public string Role { get; set; } = "";

    /// <summary>登录邮箱，显示在账号列表；空 = 未填写/未识别</summary>
    public string Email { get; set; } = "";

    /// <summary>true = 用户手动填写，自动识别不覆盖；编辑页「恢复自动读取」清除标记后下次进入自动回填；未登录时保留值与标记、列表显示「未登录」</summary>
    public bool EmailManual { get; set; }

    /// <summary>true = 置顶，显示在账号列表置顶区最前。</summary>
    public bool Pinned { get; set; }

    /// <summary>标签（侧栏可按标签搜索）</summary>
    public List<string> Tags { get; set; } = new();

    /// <summary>登录态：运行时从 Cookie 探测，不持久化</summary>
    public bool Logged { get; set; }

    /// <summary>周额度已用百分比缓存（0-100）；null = 尚未抓取。仅本地显示，不随导入导出迁移。</summary>
    public double? QuotaPercentUsed { get; set; }

    /// <summary>周额度重置时间（Unix 秒）；0 = 未知。</summary>
    public long QuotaResetsAt { get; set; }

    /// <summary>额外额度文案（如站点返回的 topup 标签）；空 = 未知。</summary>
    public string QuotaExtraLabel { get; set; } = "";

    /// <summary>额度抓取时间（Unix 毫秒）；0 = 尚未抓取。</summary>
    public long QuotaFetchedAt { get; set; }

    /// <summary>周额度剩余百分比（四舍五入）；无缓存返回 null。</summary>
    public int? QuotaRemainingPercent => QuotaPercentUsed is double used
        ? (int)Math.Round(Math.Clamp(100 - used, 0, 100))
        : null;

    public Account Clone() => new(Id, Name)
    {
        Avatar = Avatar,
        AvatarImage = AvatarImage,
        AvatarManual = AvatarManual,
        Proxy = Proxy,
        UndecryptableProxySecret = UndecryptableProxySecret,
        ForceProxy = ForceProxy,
        Color = Color,
        Role = Role,
        Email = Email,
        EmailManual = EmailManual,
        Pinned = Pinned,
        Tags = new List<string>(Tags),
        Logged = Logged,
        QuotaPercentUsed = QuotaPercentUsed,
        QuotaResetsAt = QuotaResetsAt,
        QuotaExtraLabel = QuotaExtraLabel,
        QuotaFetchedAt = QuotaFetchedAt,
    };
}
