using MuseLauncher.Core;
using Xunit;

namespace MuseLauncher.Core.Tests;

/** 账号列表 JSON 编解码的容错——移植自安卓 AccountJsonCodecTest */
public class AccountJsonCodecTest
{
    private static List<Account> Sample()
    {
        var l = new List<Account>();
        var a = new Account(2, "干杂活")
        {
            Avatar = "干",
            Proxy = "http://u:p@1.2.3.4:3129",
        };
        a.Tags.Add("电商");
        a.Tags.Add("主力");
        l.Add(a);
        var b = new Account(5, "Muse 😊") { Avatar = "😊" };
        l.Add(b);
        return l;
    }

    [Fact]
    public void RoundTrip_PreservesAllFields()
    {
        var json = AccountJsonCodec.ToJson(Sample());
        var back = AccountJsonCodec.FromJsonOrNull(json)!;
        Assert.Equal(2, back.Count);
        var a = back[0];
        Assert.Equal(2L, a.Id);
        Assert.Equal("干杂活", a.Name);
        Assert.Equal("干", a.Avatar);
        Assert.Equal("http://u:p@1.2.3.4:3129", a.Proxy);
        Assert.Equal(2, a.Tags.Count);
        Assert.Equal("电商", a.Tags[0]);
        Assert.Equal("主力", a.Tags[1]);
        Assert.Equal("😊", back[1].Avatar);
    }

    [Theory]
    [InlineData("[{\"id\":3,\"name\":\"legacy\",\"avatar\":\"旧\"}]")]
    [InlineData("[{\"id\":3,\"name\":\"legacy\",\"avatar\":\"旧\",\"avatarImage\":null}]")]
    [InlineData("[{\"id\":3,\"name\":\"legacy\",\"avatar\":\"旧\",\"avatarImage\":42}]")]
    public void AvatarImage_MissingOrInvalidOptionalField_PreservesAccount(string json)
    {
        var accounts = AccountJsonCodec.FromJsonOrNull(json, out var skipped);
        var account = Assert.Single(accounts!);
        Assert.False(skipped);
        Assert.Equal(3L, account.Id);
        Assert.Equal("legacy", account.Name);
        Assert.Equal("旧", account.Avatar);
        Assert.Equal("", account.AvatarImage);
    }

    [Theory]
    [InlineData("")]
    [InlineData(@"C:\synthetic avatars\头像 😊\image.png")]
    public void AvatarImage_RoundTrip_PreservesPathAndTextFallback(string path)
    {
        var account = new Account(7, "synthetic") { Avatar = "头像", AvatarImage = path };
        var json = AccountJsonCodec.ToJson(new[] { account });
        var restored = Assert.Single(AccountJsonCodec.FromJsonOrNull(json)!);
        Assert.Equal(path, restored.AvatarImage);
        Assert.Equal(account.Avatar, restored.Avatar);
    }

    [Fact]
    public void NullOrGarbage_ReturnsNull()
    {
        Assert.Null(AccountJsonCodec.FromJsonOrNull(null));
        Assert.Null(AccountJsonCodec.FromJsonOrNull("not json at all"));
        Assert.Null(AccountJsonCodec.FromJsonOrNull("{\"a\":1}"));   // 对象而非数组
        Assert.Null(AccountJsonCodec.FromJsonOrNull("[{broken"));
    }

    [Fact]
    public void EmptyArray_EmptyList()
    {
        var output = AccountJsonCodec.FromJsonOrNull("[]")!;
        Assert.Empty(output);
    }

    /// <summary>单条损坏：跳过该条，其余保留</summary>
    [Fact]
    public void PartialCorruption_SkipsBadEntryOnly()
    {
        var json = "[{\"id\":2,\"name\":\"好账号\"},"
                   + "{\"id\":\"不是数字\",\"name\":\"坏账号\"},"
                   + "{\"id\":5,\"name\":\"另一个好账号\",\"proxy\":\"\",\"tags\":[]}]";
        var output = AccountJsonCodec.FromJsonOrNull(json)!;
        Assert.Equal(2, output.Count);
        Assert.Equal("好账号", output[0].Name);
        Assert.Equal("另一个好账号", output[1].Name);
    }

    [Fact]
    public void MissingOptionalFields_Defaults()
    {
        var output = AccountJsonCodec.FromJsonOrNull("[{\"id\":3,\"name\":\"n\"}]")!;
        Assert.Equal(1, output.Count);
        Assert.Equal("m", output[0].Avatar);
        Assert.Equal("", output[0].Proxy);
        Assert.False(output[0].ForceProxy);
        Assert.Empty(output[0].Tags);
    }

    /// <summary>强制走代理开关需要持久化，否则重启后设置丢失、真实 IP 可能泄露。</summary>
    [Fact]
    public void ForceProxy_RoundTrips()
    {
        var a = new Account(7, "代理号") { Proxy = "http://u:p@1.2.3.4:3129", ForceProxy = true };
        var json = AccountJsonCodec.ToJson(new List<Account> { a })!;
        var back = AccountJsonCodec.FromJsonOrNull(json)![0];
        Assert.True(back.ForceProxy);
        Assert.Equal("http://u:p@1.2.3.4:3129", back.Proxy);
    }

    /// <summary>旧版本 accounts.json 没有 forceProxy 字段，必须能正常读入（向后兼容）。</summary>
    [Fact]
    public void LegacyJsonWithoutForceProxy_StillLoads()
    {
        var back = AccountJsonCodec.FromJsonOrNull(
            "[{\"id\":2,\"name\":\"老账号\",\"avatar\":\"m\",\"proxy\":\"127.0.0.1:7890\",\"tags\":[\"主力\"]}]")!;
        Assert.Single(back);
        Assert.False(back[0].ForceProxy);
        Assert.Equal("老账号", back[0].Name);
        Assert.Equal("主力", back[0].Tags[0]);
    }

    [Fact]
    public void RoundTrip_PreservesRole()
    {
        var account = new Account(7, "墨墨") { Role = "实验" };
        var back = AccountJsonCodec.FromJsonOrNull(AccountJsonCodec.ToJson(new[] { account }))!;
        Assert.Equal("实验", Assert.Single(back).Role);
    }

    [Fact]
    public void ProxyPassword_StoredEncryptedWhenProtectorInstalled()
    {
        ProxySecretProtector.Protect = plain => "enc:" + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(plain));
        ProxySecretProtector.Unprotect = secret => secret.StartsWith("enc:")
            ? System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(secret[4..])) : null;
        try
        {
            var account = new Account(8, "a") { Proxy = "http://user:s3cret@1.2.3.4:8080" };
            var json = AccountJsonCodec.ToJson(new[] { account })!;
            Assert.DoesNotContain("s3cret", json);
            Assert.Contains("proxySecret", json);
            var back = AccountJsonCodec.FromJsonOrNull(json)!;
            Assert.Equal("http://user:s3cret@1.2.3.4:8080", Assert.Single(back).Proxy);
        }
        finally
        {
            ProxySecretProtector.Protect = null;
            ProxySecretProtector.Unprotect = null;
        }
    }

    /// <summary>加密失败必须抛错阻止保存，绝不把代理密码明文写进 accounts.json。</summary>
    [Fact]
    public void ProxyPassword_ProtectFailure_ThrowsAndNeverPlaintext()
    {
        ProxySecretProtector.Protect = _ => null;
        ProxySecretProtector.Unprotect = _ => null;
        try
        {
            var account = new Account(9, "a") { Proxy = "http://user:s3cret@1.2.3.4:8080" };
            var ex = Assert.Throws<InvalidDataException>(
                () => AccountJsonCodec.ToJson(new[] { account }));
            Assert.DoesNotContain("s3cret", ex.Message);
        }
        finally
        {
            ProxySecretProtector.Protect = null;
            ProxySecretProtector.Unprotect = null;
        }
    }

    [Fact]
    public void ProxyPassword_ProtectThrows_ThrowsAndNeverPlaintext()
    {
        ProxySecretProtector.Protect = _ => throw new InvalidOperationException("dpapi down");
        ProxySecretProtector.Unprotect = _ => null;
        try
        {
            var account = new Account(9, "a") { Proxy = "socks5://user:s3cret@1.2.3.4:1080" };
            Assert.Throws<InvalidDataException>(() => AccountJsonCodec.ToJson(new[] { account }));
        }
        finally
        {
            ProxySecretProtector.Protect = null;
            ProxySecretProtector.Unprotect = null;
        }
    }

    /// <summary>解密失败（换机/换用户）后保存，密文必须原样保留，不能被一次保存抹掉。</summary>
    [Fact]
    public void ProxyPassword_UnprotectFailure_PreservesCiphertextAcrossSave()
    {
        const string stored = "[{\"id\":9,\"name\":\"a\","
            + "\"proxy\":\"http://user@1.2.3.4:8080\",\"proxySecret\":\"cipher-text\"}]";
        ProxySecretProtector.Protect = plain => "enc:" + plain;
        ProxySecretProtector.Unprotect = _ => null;
        try
        {
            var loaded = Assert.Single(AccountJsonCodec.FromJsonOrNull(stored)!);
            Assert.Equal("http://user@1.2.3.4:8080", loaded.Proxy);
            Assert.Equal("cipher-text", loaded.UndecryptableProxySecret);

            // 模拟额度/邮箱等自动保存触发的整表落盘：密文透传不丢。
            var saved = AccountJsonCodec.ToJson(new[] { loaded })!;
            Assert.Contains("cipher-text", saved);
            Assert.Contains("proxySecret", saved);

            var reloaded = Assert.Single(AccountJsonCodec.FromJsonOrNull(saved)!);
            Assert.Equal("cipher-text", reloaded.UndecryptableProxySecret);
        }
        finally
        {
            ProxySecretProtector.Protect = null;
            ProxySecretProtector.Unprotect = null;
        }
    }

    [Fact]
    public void ProxyPassword_UnprotectThrows_PreservesCiphertext()
    {
        const string stored = "[{\"id\":9,\"name\":\"a\","
            + "\"proxy\":\"http://user@1.2.3.4:8080\",\"proxySecret\":\"cipher-text\"}]";
        ProxySecretProtector.Protect = plain => "enc:" + plain;
        ProxySecretProtector.Unprotect = _ => throw new InvalidOperationException("dpapi down");
        try
        {
            var loaded = Assert.Single(AccountJsonCodec.FromJsonOrNull(stored)!);
            Assert.Equal("cipher-text", loaded.UndecryptableProxySecret);
            Assert.Contains("cipher-text", AccountJsonCodec.ToJson(new[] { loaded })!);
        }
        finally
        {
            ProxySecretProtector.Protect = null;
            ProxySecretProtector.Unprotect = null;
        }
    }
}
