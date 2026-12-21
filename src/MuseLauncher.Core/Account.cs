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

    /// <summary>标签（侧栏可按标签搜索）</summary>
    public List<string> Tags { get; set; } = new();

    /// <summary>登录态：运行时从 Cookie 探测，不持久化</summary>
    public bool Logged { get; set; }

    public Account Clone() => new(Id, Name)
    {
        Avatar = Avatar,
        AvatarImage = AvatarImage,
        AvatarManual = AvatarManual,
        Proxy = Proxy,
        ForceProxy = ForceProxy,
        Color = Color,
        Role = Role,
        Email = Email,
        EmailManual = EmailManual,
        Tags = new List<string>(Tags),
        Logged = Logged,
    };
}
