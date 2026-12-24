using MuseLauncher.Core;
using Xunit;

namespace MuseLauncher.Core.Tests;

public class QuotaHelperTest
{
    [Fact]
    public void Parse_ValidResult()
    {
        var id = new string('a', 40);
        var result = QuotaHelper.Parse(
            $$"""{"percentUsed":35,"resetsAt":1790000000,"extraLabel":"310亿","actionId":"{{id}}"}""");
        Assert.NotNull(result);
        Assert.Equal(35, result!.PercentUsed);
        Assert.Equal(1790000000, result.ResetsAt);
        Assert.Equal("310亿", result.ExtraLabel);
        Assert.Equal(id, result.ActionId);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("{}")]
    [InlineData("""{"percentUsed":101}""")]
    [InlineData("""{"percentUsed":-1}""")]
    [InlineData("not json")]
    public void Parse_InvalidReturnsNull(string? raw)
        => Assert.Null(QuotaHelper.Parse(raw));

    [Fact]
    public void Remaining_RoundsAndClamps()
    {
        var account = new Account(1, "墨墨") { QuotaPercentUsed = 35.4 };
        Assert.Equal(65, account.QuotaRemainingPercent);
        account.QuotaPercentUsed = 100;
        Assert.Equal(0, account.QuotaRemainingPercent);
        account.QuotaPercentUsed = null;
        Assert.Null(account.QuotaRemainingPercent);
        Assert.Equal("--", QuotaHelper.RemainingText(account));
    }

    [Fact]
    public void Codec_RoundTripsQuotaCache()
    {
        var account = new Account(1, "墨墨")
        {
            QuotaPercentUsed = 35,
            QuotaResetsAt = 1790000000,
            QuotaExtraLabel = "310亿",
            QuotaFetchedAt = 1790000000000,
        };
        var json = AccountJsonCodec.ToJson(new[] { account });
        var restored = AccountJsonCodec.FromJsonOrNull(json);
        Assert.NotNull(restored);
        Assert.Equal(35, restored![0].QuotaPercentUsed);
        Assert.Equal(1790000000, restored[0].QuotaResetsAt);
        Assert.Equal("310亿", restored[0].QuotaExtraLabel);
    }
}
