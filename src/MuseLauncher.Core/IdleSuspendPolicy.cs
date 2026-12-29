namespace MuseLauncher.Core;

/// <summary>
/// 后台账号内存保活分档策略（对应 WebView2 MemoryUsageTargetLevel 与 TrySuspendAsync）。
///
/// 三档：
/// - Active（活跃）：当前账号，或刚切走的保活窗口内。内存目标 Normal，不挂起，
///   切回来即时可用，额度/头像脚本抓取不受影响。
/// - Idle（闲置）：切走超过闲置阈值。内存目标 Low（WebView2 自行回收缓存/释放
///   可丢弃内存），但不挂起，脚本仍可执行，额度/头像探针照常工作。
/// - DeepSuspended（深度挂起）：切走超过深度阈值且不忙。Low + TrySuspendAsync，
///   渲染进程挂起省内存/CPU；切回时 Resume。挂起期间脚本不执行，所以忙碌
///   （下载/音频/额度头像探针进行中）的会话绝不进这一档。
/// </summary>
public static class IdleSuspendPolicy
{
    /// <summary>深度挂起阈值（沿用原闲置挂起的 3 分钟，不回退省内存效果）。</summary>
    public const long DefaultIdleThresholdMs = 3L * 60L * 1000L;

    /// <summary>闲置档阈值：切走 1 分钟后先降内存目标，深度挂起前先回收一轮。</summary>
    public const long IdleTierThresholdMs = 60L * 1000L;

    public enum KeepAliveTier
    {
        Active,
        Idle,
        DeepSuspended,
    }

    public readonly record struct SessionActivity(
        long AccountId,
        bool IsCurrent,
        bool IsSuspended,
        bool IsBusy,
        long LastActiveAtMs);

    /// <summary>决定单个会话应处档位。IsBusy 含下载/音频与额度、头像探针进行中。</summary>
    public static KeepAliveTier DecideTier(
        SessionActivity session,
        long nowMs,
        long idleTierThresholdMs = IdleTierThresholdMs,
        long deepSuspendThresholdMs = DefaultIdleThresholdMs)
    {
        if (session.IsCurrent) return KeepAliveTier.Active;
        // 活跃时间未知或时钟回拨：不冒险挂起，保持活跃档等下一轮有真实时间再判。
        if (session.LastActiveAtMs <= 0 || nowMs < session.LastActiveAtMs)
            return KeepAliveTier.Active;
        var idleMs = nowMs - session.LastActiveAtMs;
        if (idleMs < idleTierThresholdMs) return KeepAliveTier.Active;
        if (session.IsBusy) return KeepAliveTier.Idle;
        return idleMs >= deepSuspendThresholdMs
            ? KeepAliveTier.DeepSuspended
            : KeepAliveTier.Idle;
    }

    public static IReadOnlyList<long> SelectAccountsToSuspend(
        IEnumerable<SessionActivity> sessions,
        long nowMs,
        long idleThresholdMs = DefaultIdleThresholdMs)
    {
        var result = new List<long>();
        foreach (var s in sessions)
        {
            if (s.IsSuspended) continue;
            if (DecideTier(s, nowMs, IdleTierThresholdMs, idleThresholdMs)
                == KeepAliveTier.DeepSuspended)
                result.Add(s.AccountId);
        }
        return result;
    }
}
