using MuseLauncher.Core;
using Xunit;

namespace MuseLauncher.Core.Tests;

public class AvatarHelperTest
{
    [Theory]
    [InlineData("https://scontent.example-cdn.net/v/avatar.jpg?oh=abc", true)]
    [InlineData("data:image/png;base64,iVBORw0KGgo=", true)]
    [InlineData("http://example.com/a.png", false)]
    [InlineData("https://example.com/logo.svg", false)]
    [InlineData("javascript:alert(1)", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsAcceptableUrl_OnlyHttpsAndDataImages(string? url, bool expected)
        => Assert.Equal(expected, AvatarHelper.IsAcceptableUrl(url));

    [Fact]
    public void ParseCandidates_SortsByScoreAndFilters()
    {
        var raw = "\"[{\\\"u\\\":\\\"https://cdn.example.com/a.jpg\\\",\\\"s\\\":50},"
            + "{\\\"u\\\":\\\"http://bad.example.com/b.jpg\\\",\\\"s\\\":99},"
            + "{\\\"u\\\":\\\"https://cdn.example.com/c.jpg\\\",\\\"s\\\":80}]\"";
        var candidates = AvatarHelper.ParseCandidates(raw);
        Assert.Equal(2, candidates.Count);
        Assert.Equal(80, candidates[0].Score);
        Assert.Equal("https://cdn.example.com/c.jpg", AvatarHelper.PickBest(candidates)!.Url);
    }

    [Fact]
    public void PickBest_BelowThresholdReturnsNull()
    {
        var candidates = new[] { new AvatarCandidate("https://cdn.example.com/a.jpg", 30) };
        Assert.Null(AvatarHelper.PickBest(candidates));
        Assert.Null(AvatarHelper.PickBest(null));
    }

    [Fact]
    public void IsAcceptableImage_MagicBytesAndSize()
    {
        Assert.True(AvatarHelper.IsAcceptableImage(
            new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2 }));
        Assert.True(AvatarHelper.IsAcceptableImage(
            new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0, 0, 0, 0 }));
        Assert.False(AvatarHelper.IsAcceptableImage(
            System.Text.Encoding.UTF8.GetBytes("<html>not image</html>")));
        Assert.False(AvatarHelper.IsAcceptableImage(null));
        Assert.False(AvatarHelper.IsAcceptableImage(new byte[AvatarHelper.MaxImageBytes + 1]));
    }

    [Fact]
    public void AccountJson_RoundTrip_AvatarManual()
    {
        var accounts = new List<Account>
        {
            new(1, "墨墨") { AvatarImage = "C:\\Avatars\\a.png", AvatarManual = true },
            new(2, "团团") { AvatarImage = "C:\\Avatars\\acct2-auto-x.png" },
            new(3, "阿灰"),
        };
        var parsed = AccountJsonCodec.FromJsonOrNull(AccountJsonCodec.ToJson(accounts));
        Assert.NotNull(parsed);
        Assert.True(parsed![0].AvatarManual);
        Assert.False(parsed[1].AvatarManual);
        Assert.False(parsed[2].AvatarManual);
    }

    [Fact]
    public void AccountJson_LegacyImageWithoutFlag_TreatedAsManual()
    {
        var legacy = "[{\"id\":1,\"name\":\"墨墨\",\"avatarImage\":\"C:\\\\Avatars\\\\old.png\"},"
            + "{\"id\":2,\"name\":\"团团\",\"avatarImage\":\"\"}]";
        var parsed = AccountJsonCodec.FromJsonOrNull(legacy);
        Assert.NotNull(parsed);
        Assert.True(parsed![0].AvatarManual);
        Assert.False(parsed[1].AvatarManual);
    }

    [Fact]
    public void ConfigTransfer_RoundTrip_AvatarManualAndLegacyInference()
    {
        var accounts = new List<Account>
        {
            new(1, "墨墨") { AvatarImage = "a.png", AvatarManual = true },
            new(2, "团团") { AvatarImage = "b.png" },
        };
        var bundle = AccountConfigTransfer.BuildConfigBundle(accounts, null,
            a => (new byte[] { 1, 2, 3 }, ".png"));
        var parsed = AccountConfigTransfer.ParseJson(AccountConfigTransfer.ToJson(bundle));
        Assert.True(parsed.Accounts[0].AvatarManual);
        Assert.False(parsed.Accounts[1].AvatarManual);

        var legacy = "{\"version\":1,\"accounts\":[{\"name\":\"旧\",\"avatarImageBase64\":\"AQID\","
            + "\"avatarExtension\":\".png\"}]}";
        var legacyParsed = AccountConfigTransfer.ParseJson(legacy);
        Assert.True(legacyParsed.Accounts[0].AvatarManual);
    }

    [Fact]
    public void CredentialArchive_RoundTrip_AvatarManual()
    {
        var bundle = new CredentialBundle
        {
            Accounts =
            {
                new CredentialAccount
                {
                    Name = "墨墨", AvatarImage = new byte[] { 1, 2, 3 },
                    AvatarExtension = ".png", AvatarManual = false,
                },
                new CredentialAccount
                {
                    Name = "团团", AvatarImage = new byte[] { 4, 5, 6 },
                    AvatarExtension = ".png", AvatarManual = true,
                },
            },
        };
        var bytes = CredentialArchive.Encrypt(bundle, "test-password-123");
        var imported = CredentialArchive.Decrypt(bytes, "test-password-123");
        Assert.False(imported.Accounts[0].AvatarManual);
        Assert.True(imported.Accounts[1].AvatarManual);
    }
}
