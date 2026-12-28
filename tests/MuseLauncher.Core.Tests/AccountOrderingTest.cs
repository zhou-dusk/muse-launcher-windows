using MuseLauncher.Core;
using Xunit;

namespace MuseLauncher.Core.Tests;

public class AccountOrderingTest
{
    private static long At(int day, int hour)
        => new DateTimeOffset(2026, 12, day, hour, 0, 0, TimeSpan.FromHours(8)).ToUnixTimeSeconds();

    [Fact]
    public void Default_PinnedFirst_ThenResetDay_RemainingDesc_NoQuotaLast()
    {
        var accounts = new List<Account>
        {
            new(1, "noQuota"),
            new(2, "laterDay") { QuotaPercentUsed = 10, QuotaResetsAt = At(30, 8) },
            new(3, "pinned") { Pinned = true },
            new(4, "sameDayLow") { QuotaPercentUsed = 80, QuotaResetsAt = At(29, 9) },
            new(5, "sameDayHigh") { QuotaPercentUsed = 20, QuotaResetsAt = At(29, 23) },
        };
        var ordered = AccountOrdering.DisplayOrder(accounts, AccountOrdering.ModeResetQuota);
        Assert.Equal(new long[] { 3, 5, 4, 2, 1 }, ordered.Select(a => a.Id).ToArray());
    }

    [Fact]
    public void Custom_PinnedFirst_RestOriginalOrder()
    {
        var accounts = new List<Account>
        {
            new(1, "a") { QuotaPercentUsed = 10, QuotaResetsAt = At(30, 8) },
            new(2, "pinned") { Pinned = true },
            new(3, "b"),
        };
        var ordered = AccountOrdering.DisplayOrder(accounts, AccountOrdering.ModeCustom);
        Assert.Equal(new long[] { 2, 1, 3 }, ordered.Select(a => a.Id).ToArray());
    }

    [Fact]
    public void Pinned_RoundTrips_ThroughLocalJsonAndConfig()
    {
        var accounts = new List<Account> { new(1, "Dusk") { Pinned = true }, new(2, "墨墨") };
        var restored = AccountJsonCodec.FromJsonOrNull(AccountJsonCodec.ToJson(accounts));
        Assert.NotNull(restored);
        Assert.True(restored![0].Pinned);
        Assert.False(restored[1].Pinned);

        var json = AccountConfigTransfer.ToJson(
            AccountConfigTransfer.BuildConfigBundle(accounts, null));
        Assert.Contains("\"pinned\": true", json);
        var parsed = AccountConfigTransfer.ParseJson(json);
        Assert.True(parsed.Accounts[0].Pinned);
        Assert.False(parsed.Accounts[1].Pinned);
    }
}
