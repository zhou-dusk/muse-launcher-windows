using MuseLauncher.Core;
using Xunit;

namespace MuseLauncher.Core.Tests;

public class AccountConfigTransferTest
{
    [Fact]
    public void StripProxyPassword_RemovesPasswordKeepsUserAndHost()
    {
        Assert.Equal("socks5://user@127.0.0.1:7890",
            AccountConfigTransfer.StripProxyPassword("socks5://user:secret@127.0.0.1:7890"));
        Assert.Equal("http://127.0.0.1:7890",
            AccountConfigTransfer.StripProxyPassword("http://127.0.0.1:7890"));
        Assert.Equal("", AccountConfigTransfer.StripProxyPassword(""));
        Assert.Equal("", AccountConfigTransfer.StripProxyPassword(null));
    }

    [Fact]
    public void ConfigJson_RoundTrip_WithoutSecrets()
    {
        var accounts = new List<Account>
        {
            new(1, "Dusk") { Avatar = "D", Role = "主力", Tags = new() { "core" }, Proxy = "socks5://u:p@127.0.0.1:7890" },
            new(2, "墨墨") { Avatar = "墨", Role = "实验" },
        };
        var bundle = AccountConfigTransfer.BuildConfigBundle(accounts,
            new GlobalSettingsSnapshot { IsDarkTheme = false, Language = "zh", DownloadDirectory = "D:\\dl" });
        var json = AccountConfigTransfer.ToJson(bundle);
        Assert.DoesNotContain(":p@", json);
        var parsed = AccountConfigTransfer.ParseJson(json);
        Assert.Equal(2, parsed.Accounts.Count);
        Assert.Equal("主力", parsed.Accounts[0].Role);
        Assert.Equal("socks5://u@127.0.0.1:7890", parsed.Accounts[0].Proxy);
        Assert.Equal(1, parsed.Accounts[1].Order);
        Assert.NotNull(parsed.Settings);
        Assert.False(parsed.Settings!.IsDarkTheme);
    }

    [Fact]
    public void ParseJson_StripsProxyPasswordFromFile()
    {
        var json = """{"version":1,"accounts":[{"name":"A","proxy":"http://u:secret@host:8080"}]}""";
        var parsed = AccountConfigTransfer.ParseJson(json);
        Assert.DoesNotContain("secret", parsed.Accounts[0].Proxy);
    }

    [Theory]
    [InlineData(ImportConflictMode.Append, ImportItemAction.Add)]
    [InlineData(ImportConflictMode.Overwrite, ImportItemAction.Overwrite)]
    [InlineData(ImportConflictMode.Skip, ImportItemAction.Skip)]
    public void PlanImport_ConflictModes(ImportConflictMode mode, ImportItemAction expected)
    {
        var plan = AccountConfigTransfer.PlanImport(
            new[] { "Dusk", "墨墨" }, new[] { "dusk", "团团" }, mode);
        Assert.True(plan[0].HasConflict);
        Assert.Equal(expected, plan[0].Action);
        Assert.False(plan[1].HasConflict);
        Assert.Equal(ImportItemAction.Add, plan[1].Action);
    }

    [Fact]
    public void IsConfigJsonFile_DetectsByExtensionAndContent()
    {
        Assert.True(AccountConfigTransfer.IsConfigJsonFile("a.json", ReadOnlySpan<byte>.Empty));
        Assert.False(AccountConfigTransfer.IsConfigJsonFile("a.musecred", "{}"u8));
        Assert.True(AccountConfigTransfer.IsConfigJsonFile("a.dat", " {\"version\":1}"u8));
    }
}

public class AccountColorTransferTest
{
    [Fact]
    public void Color_RoundTripsThroughAccountJsonAndConfigJson()
    {
        var account = new Account(3, "团团") { Color = "#D68A50", Role = "视频" };
        var restored = Assert.Single(AccountJsonCodec.FromJsonOrNull(
            AccountJsonCodec.ToJson(new[] { account }))!);
        Assert.Equal("#D68A50", restored.Color);

        var bundle = AccountConfigTransfer.BuildConfigBundle(new[] { account },
            new GlobalSettingsSnapshot { SidebarBackground = "gradient-b" });
        var parsed = AccountConfigTransfer.ParseJson(AccountConfigTransfer.ToJson(bundle));
        Assert.Equal("#D68A50", parsed.Accounts[0].Color);
        Assert.Equal("gradient-b", parsed.Settings!.SidebarBackground);
    }

    [Theory]
    [InlineData("[{\"id\":3,\"name\":\"legacy\"}]", "")]
    [InlineData("[{\"id\":3,\"name\":\"a\",\"color\":\"red\"}]", "")]
    [InlineData("[{\"id\":3,\"name\":\"a\",\"color\":\"#e8b4bc\"}]", "#E8B4BC")]
    public void Color_MissingOrInvalid_FallsBackToAuto(string json, string expected)
    {
        var account = Assert.Single(AccountJsonCodec.FromJsonOrNull(json)!);
        Assert.Equal(expected, account.Color);
    }

    [Fact]
    public void CredentialArchive_RoundTripsColorRoleAndSettings()
    {
        var bundle = new CredentialBundle
        {
            Settings = new GlobalSettingsSnapshot
            {
                IsDarkTheme = true, Language = "zh", DownloadDirectory = "", SidebarBackground = "gradient-f",
            },
            Accounts = new()
            {
                new CredentialAccount { Name = "墨墨", Avatar = "墨", Color = "#1D1D1F", Role = "实验" },
            },
        };
        var bytes = CredentialArchive.Encrypt(bundle, "test-password-123");
        var back = CredentialArchive.Decrypt(bytes, "test-password-123");
        Assert.Equal("#1D1D1F", back.Accounts[0].Color);
        Assert.Equal("实验", back.Accounts[0].Role);
        Assert.NotNull(back.Settings);
        Assert.Equal("gradient-f", back.Settings!.SidebarBackground);
    }
}
