namespace MuseLauncher.Core;

/// <summary>
/// 本地持久化时对代理密码做平台加密的钩子。Core 不依赖 Windows DPAPI，
/// 由应用层在启动时注入实现（DPAPI CurrentUser）；未注入时（如单元测试）
/// 保持旧的明文存储格式。注入后 accounts.json 只保存去掉密码的代理地址，
/// 密码以密文单独存 proxySecret 字段；读取时自动还原，旧明文数据兼容。
/// </summary>
public static class ProxySecretProtector
{
    /// <summary>
    /// 明文密码 -> 密文（Base64）。返回 null/空或抛异常表示加密失败：
    /// AccountJsonCodec 据此抛错阻止保存，绝不回退明文落盘。
    /// </summary>
    public static Func<string, string?>? Protect { get; set; }

    /// <summary>
    /// 密文（Base64）-> 明文密码。返回 null/空或抛异常表示解密失败：
    /// 密文保留在 Account.UndecryptableProxySecret 透传，下次保存原样写回。
    /// </summary>
    public static Func<string, string?>? Unprotect { get; set; }
}
