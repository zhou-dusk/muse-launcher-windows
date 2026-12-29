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
    [InlineData("blob:https://muse.ai/9f2c", true)]
    [InlineData("blob:http://muse.ai/9f2c", false)]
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

    [Theory]
    // 同图仅签名参数轮换，视为同一候选。
    [InlineData("https://cdn.example.com/a.jpg?oh=1", "https://cdn.example.com/a.jpg?oh=2", true)]
    [InlineData("https://cdn.example.com/a.jpg", "https://cdn.example.com/a.jpg#x", true)]
    [InlineData("https://cdn.example.com/default.jpg", "https://cdn.example.com/real.jpg", false)]
    [InlineData("https://cdn.example.com/a.jpg", "https://other.example.com/a.jpg", false)]
    [InlineData("data:image/png;base64,AAA", "data:image/png;base64,AAA", true)]
    [InlineData("data:image/png;base64,AAA", "data:image/png;base64,BBB", false)]
    [InlineData(null, "https://cdn.example.com/a.jpg", false)]
    [InlineData("https://cdn.example.com/a.jpg", "", false)]
    public void SameAvatarCandidateUrl_IgnoresSignedQuery(string? a, string? b, bool expected)
        => Assert.Equal(expected, AvatarHelper.SameAvatarCandidateUrl(a, b));

    [Fact]
    public void ShouldApplyCandidate_WaitsForSettledAvatar()
    {
        const string def = "https://cdn.example.com/default.jpg";
        const string real = "https://cdn.example.com/real.jpg";
        // 早期扫到默认头像：不落盘，哪怕与上一轮相同。
        Assert.False(AvatarHelper.ShouldApplyCandidate(null, def, 1200, false));
        Assert.False(AvatarHelper.ShouldApplyCandidate(def, def, 3200, false));
        Assert.False(AvatarHelper.ShouldApplyCandidate(def, def, 6200, false));
        // 等满确认时间且候选稳定：落盘（真默认头像的账号也能存上）。
        Assert.True(AvatarHelper.ShouldApplyCandidate(def, def, 10200, false));
        // 真实头像刚换上：等下一轮确认。
        Assert.False(AvatarHelper.ShouldApplyCandidate(def, real, 10200, false));
        Assert.True(AvatarHelper.ShouldApplyCandidate(real, real, 14200, false));
        // 最后一轮取最新候选；无候选永不落盘。
        Assert.True(AvatarHelper.ShouldApplyCandidate(def, real, 26200, true));
        Assert.False(AvatarHelper.ShouldApplyCandidate(real, null, 26200, true));
    }

    [Fact]
    public void GifDecoder_DecodesFramesAndDelays()
    {
        // PIL 生成的 4x4 双帧 GIF：红帧 100ms、绿帧 200ms。
        var bytes = Convert.FromBase64String(
            "R0lGODlhBAAEAIEAAP8AAAAAAAAAAAAAACH/C05FVFNDQVBFMi4wAwEAAAAh+QQACgAAACwAAAAABAAEAAAICQABCBxIsCCAgAAh+QQBFAABACwAAAAABAAEAIEAyAAAAAAAAAAAAAAICQABCBxIsCCAgAA7");
        var animated = GifAnimationDecoder.TryDecode(bytes);
        Assert.NotNull(animated);
        Assert.Equal(4, animated!.Size);
        Assert.Equal(2, animated.Frames.Count);
        Assert.Equal(100, animated.Frames[0].DelayMs);
        Assert.Equal(200, animated.Frames[1].DelayMs);
        // BGRA：第一帧红、第二帧绿。
        Assert.Equal(255, animated.Frames[0].Bgra[2]);
        Assert.Equal(0, animated.Frames[0].Bgra[1]);
        Assert.Equal(200, animated.Frames[1].Bgra[1]);
        Assert.Equal(0, animated.Frames[1].Bgra[2]);
    }

    [Fact]
    public void GifDecoder_RejectsStaticAndGarbage()
    {
        Assert.Null(GifAnimationDecoder.TryDecode(new byte[] { 1, 2, 3 }));
        Assert.Null(GifAnimationDecoder.TryDecode(null));
    }

    [Fact]
    public void IsAnimatedWebP_DetectsAnimChunk()
    {
        // PIL 生成的 4x4 双帧动图 WebP。
        var bytes = Convert.FromBase64String(
            "UklGRsoAAABXRUJQVlA4WAoAAAACAAAAAwAAAwAAQU5JTQYAAAAAAAAAAABBTk1GSgAAAAAAAAAAAAMAAAMAAGQAAANWUDggMgAAADABAJ0BKgQABAABQCYloAADcAD+8ut///mwP/bz/wR6Af//0uD//pcH//S4P/SkAAAAQU5NRkwAAAAAAAAAAAABAAADAADIAAAAVlA4IDQAAAA0AQCdASoCAAQAAAAmJaAAA3AA/ukiH//3nz//ufP/+58/6M///yn7//I4//8jj/5QIAAA");
        Assert.True(AvatarHelper.IsWebP(bytes));
        Assert.True(AvatarHelper.IsAnimatedWebP(bytes));
        Assert.False(AvatarHelper.IsAnimatedWebP(new byte[] { 1, 2, 3, 4 }));
    }

    [Fact]
    public void WebPAnimation_SplitsFrames()
    {
        var bytes = Convert.FromBase64String(
            "UklGRsoAAABXRUJQVlA4WAoAAAACAAAAAwAAAwAAQU5JTQYAAAAAAAAAAABBTk1GSgAAAAAAAAAAAAMAAAMAAGQAAANWUDggMgAAADABAJ0BKgQABAABQCYloAADcAD+8ut///mwP/bz/wR6Af//0uD//pcH//S4P/SkAAAAQU5NRkwAAAAAAAAAAAABAAADAADIAAAAVlA4IDQAAAA0AQCdASoCAAQAAAAmJaAAA3AA/ukiH//3nz//ufP/+58/6M///yn7//I4//8jj/5QIAAA");
        var split = WebPAnimation.TrySplitFrames(bytes);
        Assert.NotNull(split);
        Assert.Equal(4, split!.CanvasWidth);
        Assert.Equal(2, split.Frames.Count);
        Assert.Equal(100, split.Frames[0].DelayMs);
        Assert.Equal(200, split.Frames[1].DelayMs);
        Assert.True(AvatarHelper.IsWebP(split.Frames[0].WebPBytes));
    }

    [Fact]
    public void AnimatedPng_RoundTrip()
    {
        // 8x8 红/绿 PNG（PIL 生成）。
        var red = Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAgAAAAICAIAAABLbSncAAAAEklEQVR4nGP8z4AdMOEQH6QSAM1BAQ/oQeJvAAAAAElFTkSuQmCC");
        var green = Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAgAAAAICAIAAABLbSncAAAAE0lEQVR4nGNkOMGAFTBhFx6sEgChuADYDZQqcQAAAABJRU5ErkJggg==");
        var apng = AnimatedPng.Encode(new[] { red, green }, 150);
        Assert.NotNull(apng);
        Assert.True(AnimatedPng.IsAnimatedPng(apng));
        var decoded = AnimatedPng.TryDecode(apng);
        Assert.NotNull(decoded);
        Assert.Equal(2, decoded!.Frames.Count);
        Assert.Equal(150, decoded.Frames[0].DelayMs);
    }

    [Fact]
    public void ScanScript_SkipsImagesStillLoading()
        => Assert.Contains("!img.complete", AvatarHelper.ScanScript);

    [Fact]
    public void BuildScanScript_InjectsIdentityAndEscapes()
    {
        var script = AvatarHelper.BuildScanScript("小舟\"x", " Zhou@Example.com ");
        Assert.DoesNotContain("__MY_NAME__", script);
        Assert.DoesNotContain("__MY_EMAIL__", script);
        Assert.Contains("小舟", script);
        Assert.Contains("zhou@example.com", script);
        // 空间图标排除与强锚定规则在脚本内。
        Assert.Contains("spaceLink", script);
        Assert.Contains("nameAnchor", script);
        Assert.Equal(80, AvatarHelper.MinScore);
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
