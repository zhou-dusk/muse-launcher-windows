namespace MuseLauncher.Core;

/// <summary>账号列表显示顺序（与 Muse Pods 一致）：置顶区在前（手动顺序）；
/// 默认模式其余按重置日近→远、同日剩余额度高→低、同日再按重置时刻，无额度数据排最后保持原序；
/// 自定义模式其余保持手动顺序。</summary>
public static class AccountOrdering
{
    public const string ModeResetQuota = "resetQuota";
    public const string ModeCustom = "custom";

    public static string NormalizeMode(string? value)
        => value?.Trim() == ModeCustom ? ModeCustom : ModeResetQuota;

    public static IReadOnlyList<Account> DisplayOrder(IReadOnlyList<Account> accounts, string? mode)
    {
        var pinned = accounts.Where(a => a.Pinned).ToList();
        var rest = accounts.Where(a => !a.Pinned).ToList();
        if (NormalizeMode(mode) == ModeCustom)
            return pinned.Concat(rest).ToList();
        var sorted = rest
            .Select((account, index) => (account, index))
            .OrderBy(x => x.account.QuotaResetsAt <= 0)
            .ThenBy(x => x.account.QuotaResetsAt <= 0
                ? long.MaxValue
                : DateTimeOffset.FromUnixTimeSeconds(x.account.QuotaResetsAt).ToLocalTime().Date.Ticks)
            .ThenByDescending(x => x.account.QuotaRemainingPercent ?? -1)
            .ThenBy(x => x.account.QuotaResetsAt <= 0 ? long.MaxValue : x.account.QuotaResetsAt)
            .ThenBy(x => x.index)
            .Select(x => x.account);
        return pinned.Concat(sorted).ToList();
    }
}
