using MuseLauncher.Core;
using Xunit;

namespace MuseLauncher.Core.Tests;

public class EmailHelperTest
{
    [Theory]
    [InlineData("dusk-zhou@muse.ai", "dusk-zhou@muse.ai")]
    [InlineData("  User.Name+tag@Gmail.COM ", "User.Name+tag@gmail.com")]
    [InlineData("<pumn-zhou@muse.ai>", "pumn-zhou@muse.ai")]
    [InlineData("not-an-email", "")]
    [InlineData("a@b", "")]
    [InlineData("a@@b.com", "")]
    [InlineData(".a@b.com", "")]
    [InlineData("a@b..com", "")]
    [InlineData("", "")]
    [InlineData(null, "")]
    public void Normalize_ValidAndInvalid(string? input, string expected)
        => Assert.Equal(expected, EmailHelper.Normalize(input));

    [Theory]
    [InlineData("noreply@muse.ai")]
    [InlineData("no-reply@company.io")]
    [InlineData("user@example.com")]
    [InlineData("someone@test.com")]
    [InlineData("your-email@domain.com")]
    [InlineData("icon@2x.png")]
    [InlineData("avatar@3x.jpg")]
    public void Normalize_RejectsPlaceholders(string input)
        => Assert.Equal("", EmailHelper.Normalize(input));

    [Fact]
    public void ExtractFirst_SkipsPlaceholdersAndFindsReal()
    {
        var text = "联系 noreply@muse.ai 或 example@test.com，账号 pumn-zhou@muse.ai 已登录";
        Assert.Equal("pumn-zhou@muse.ai", EmailHelper.ExtractFirst(text));
    }

    [Fact]
    public void ExtractFirst_FromCandidates()
    {
        var candidates = new[] { "icon@2x.png", "", "tuan-zhou@muse.ai", "other@gmail.com" };
        Assert.Equal("tuan-zhou@muse.ai", EmailHelper.ExtractFirst(candidates));
        Assert.Equal("", EmailHelper.ExtractFirst(new[] { "noreply@x.io" }));
        Assert.Equal("", EmailHelper.ExtractFirst((string?)null));
    }

    [Fact]
    public void AccountJson_RoundTrip_EmailAndManual()
    {
        var accounts = new List<Account>
        {
            new(1, "墨墨") { Email = "pumn-zhou@muse.ai", EmailManual = true },
            new(2, "团团") { Email = "tuan-zhou@muse.ai" },
            new(3, "阿灰"),
        };
        var parsed = AccountJsonCodec.FromJsonOrNull(AccountJsonCodec.ToJson(accounts));
        Assert.NotNull(parsed);
        Assert.Equal("pumn-zhou@muse.ai", parsed![0].Email);
        Assert.True(parsed[0].EmailManual);
        Assert.Equal("tuan-zhou@muse.ai", parsed[1].Email);
        Assert.False(parsed[1].EmailManual);
        Assert.Equal("", parsed[2].Email);
    }

    [Fact]
    public void AccountJson_LegacyWithoutEmail_StillLoads()
    {
        var parsed = AccountJsonCodec.FromJsonOrNull(
            """[{"id":1,"name":"Dusk","avatar":"D","proxy":"","role":"主力","tags":[]}]""");
        Assert.NotNull(parsed);
        Assert.Equal("", parsed![0].Email);
        Assert.False(parsed[0].EmailManual);
    }

    [Fact]
    public void ConfigJson_RoundTrip_Email()
    {
        var accounts = new List<Account>
        {
            new(1, "墨墨") { Email = "pumn-zhou@muse.ai", EmailManual = true },
        };
        var json = AccountConfigTransfer.ToJson(
            AccountConfigTransfer.BuildConfigBundle(accounts, null));
        var parsed = AccountConfigTransfer.ParseJson(json);
        Assert.Equal("pumn-zhou@muse.ai", parsed.Accounts[0].Email);
        Assert.True(parsed.Accounts[0].EmailManual);
    }

    [Fact]
    public void ConfigJson_LegacyWithoutEmail_StillLoads()
    {
        var parsed = AccountConfigTransfer.ParseJson(
            """{"version":1,"accounts":[{"name":"A","role":"主力"}]}""");
        Assert.Equal("", parsed.Accounts[0].Email);
        Assert.False(parsed.Accounts[0].EmailManual);
    }

    [Fact]
    public void CredentialArchive_RoundTrip_Email()
    {
        var bundle = new CredentialBundle
        {
            Accounts = new()
            {
                new CredentialAccount
                {
                    Name = "墨墨", Email = "pumn-zhou@muse.ai", EmailManual = true,
                },
            },
        };
        var bytes = CredentialArchive.Encrypt(bundle, "test-password-123");
        var decrypted = CredentialArchive.Decrypt(bytes, "test-password-123");
        Assert.Equal("pumn-zhou@muse.ai", decrypted.Accounts[0].Email);
        Assert.True(decrypted.Accounts[0].EmailManual);
    }

    [Fact]
    public void ManualEmail_WinsOverDetected_AndKeptOnLogout()
    {
        var store = new AccountsStore(new MemoryStore());
        var added = store.AddNew(new Account(0, "墨墨")
        {
            Email = "manual@gmail.com",
            EmailManual = true,
        });
        // 手动值优先：识别结果不同也不覆盖。
        Assert.False(store.TrySetDetectedEmail(added.Id, "detected@gmail.com"));
        var after = store.FindById(added.Id)!;
        Assert.Equal("manual@gmail.com", after.Email);
        Assert.True(after.EmailManual);
        // 未登录：手动值与标记保留（列表显示「未登录」，重新登录恢复显示）。
        Assert.False(store.ClearEmail(added.Id));
        var kept = store.FindById(added.Id)!;
        Assert.Equal("manual@gmail.com", kept.Email);
        Assert.True(kept.EmailManual);
        // 恢复自动读取（清空+清标记）后，下次识别回填且非手动时每次更新。
        store.Update(new Account(added.Id, "墨墨") { Email = "", EmailManual = false });
        Assert.True(store.TrySetDetectedEmail(added.Id, "pumn-zhou@muse.ai"));
        Assert.False(store.TrySetDetectedEmail(added.Id, "detected@gmail.com"));
        Assert.True(store.TrySetDetectedEmail(added.Id, "other@gmail.com"));
        var auto = store.FindById(added.Id)!;
        Assert.Equal("other@gmail.com", auto.Email);
        Assert.False(auto.EmailManual);
        // 未登录：自动值置空。
        Assert.True(store.ClearEmail(added.Id));
        Assert.Equal("", store.FindById(added.Id)!.Email);
        Assert.False(store.ClearEmail(added.Id));
    }


    [Theory]
    [InlineData("i@c.aa")]
    [InlineData("u@s.ym")]
    [InlineData("m@d.ag")]
    [InlineData("ab@gmail.com")]
    [InlineData("abc@ab.com")]
    [InlineData("pumn-zhou@muse.ai")]
    [InlineData("realuser@sub.muse.ai")]
    public void Detected_RejectsFakeFragmentsAndMuseMail(string input)
    {
        Assert.False(EmailHelper.IsPlausibleDetected(input));
        Assert.True(EmailHelper.IsObviouslyFake(input));
        Assert.Equal("", EmailHelper.ExtractDetected(new[] { input }));
    }

    [Theory]
    [InlineData("zhoulmp@163.com")]
    [InlineData("doudou-zhou@qq.com")]
    [InlineData("realuser@gmail.com")]
    [InlineData("user.name+tag@outlook.com")]
    public void Detected_AcceptsRealLoginEmails(string input)
    {
        Assert.True(EmailHelper.IsPlausibleDetected(input));
        Assert.False(EmailHelper.IsObviouslyFake(input));
        Assert.Equal(input, EmailHelper.ExtractDetected(new[] { "i@c.aa", input }));
    }

    [Fact]
    public void ScanScript_NoStorage_NameAnchored()
    {
        var script = EmailHelper.BuildScanScript("墨墨\"x");
        Assert.DoesNotContain("localStorage", script);
        Assert.DoesNotContain("sessionStorage", script);
        Assert.DoesNotContain("__MY_NAME__", script);
        Assert.Contains("innerText", script);
    }

    [Fact]
    public void FakeStoredEmail_Cleared_ManualKept()
    {
        var store = new AccountsStore(new MemoryStore());
        var fake = store.AddNew(new Account(0, "墨墨") { Email = "i@c.aa" });
        Assert.True(store.ClearObviouslyFakeEmail(fake.Id));
        Assert.Equal("", store.FindById(fake.Id)!.Email);
        var museMail = store.AddNew(new Account(0, "团团") { Email = "tuan-zhou@muse.ai" });
        Assert.True(store.ClearObviouslyFakeEmail(museMail.Id));
        Assert.Equal("", store.FindById(museMail.Id)!.Email);
        var manual = store.AddNew(new Account(0, "阿灰")
        {
            Email = "a@b.io",
            EmailManual = true,
        });
        Assert.False(store.ClearObviouslyFakeEmail(manual.Id));
        Assert.Equal("a@b.io", store.FindById(manual.Id)!.Email);
        // 假片段与 muse.ai 邮箱不落盘为识别结果。
        Assert.False(store.TrySetDetectedEmail(fake.Id, "u@s.ym"));
        Assert.False(store.TrySetDetectedEmail(fake.Id, "pumn-zhou@muse.ai"));
        Assert.Equal("", store.FindById(fake.Id)!.Email);
    }

    [Theory]
    [InlineData("https://accountscenter.meta.com/", true)]
    [InlineData("https://accountscenter.facebook.com/profiles", true)]
    [InlineData("https://accountscenter.instagram.com/", true)]
    [InlineData("https://muse.ai/", false)]
    [InlineData("https://www.meta.com/", false)]
    [InlineData("https://accountscenter.meta.com.evil.io/", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsMetaAccountsCenterPage_Cases(string? url, bool expected)
        => Assert.Equal(expected, MuseUrlHelper.IsMetaAccountsCenterPage(url));

    private sealed class MemoryStore : IKeyValueStore
    {
        private readonly Dictionary<string, object?> values = new();
        public string? GetString(string key, string? fallback)
            => values.TryGetValue(key, out var v) ? v as string : fallback;
        public long GetLong(string key, long fallback)
            => values.TryGetValue(key, out var v) && v is long l ? l : fallback;
        public bool GetBoolean(string key, bool fallback)
            => values.TryGetValue(key, out var v) && v is bool b ? b : fallback;
        public void PutString(string key, string? value) => values[key] = value;
        public void PutLong(string key, long value) => values[key] = value;
        public void PutBoolean(string key, bool value) => values[key] = value;
        public void PutAll(IReadOnlyDictionary<string, object?> entries)
        {
            foreach (var (key, value) in entries) values[key] = value;
        }
    }
}
