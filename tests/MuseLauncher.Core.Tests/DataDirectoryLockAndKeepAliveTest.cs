using MuseLauncher.Core;
using Xunit;

namespace MuseLauncher.Core.Tests;

/// <summary>
/// v2.0.8：数据目录文件锁防多开 + 内存保活分档（活跃/闲置/深度挂起）。
/// </summary>
public class DataDirectoryLockAndKeepAliveTest : IDisposable
{
    private readonly string root = Path.Combine(
        Path.GetTempPath(), "muse-launcher-lock-test-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(root, recursive: true); } catch { }
    }

    private string Dir(string name) => Path.Combine(root, name);

    private static DataDirectoryLock.HolderInfo Holder(int pid = 4242) => new(
        "TEST-PC", "tester", pid,
        new DateTimeOffset(2026, 12, 29, 15, 0, 0, TimeSpan.Zero), "2.0.8");

    [Fact]
    public void SecondAcquire_SameDirectory_IsAlreadyHeldWithHolderDiagnostics()
    {
        var first = DataDirectoryLock.TryAcquire(Dir("data"), Holder(), retries: 0);
        Assert.Equal(DataDirectoryLock.AcquireStatus.Acquired, first.Status);
        using var held = first.Lock!;

        var second = DataDirectoryLock.TryAcquire(Dir("data"), Holder(9999), retries: 0);
        Assert.Equal(DataDirectoryLock.AcquireStatus.AlreadyHeld, second.Status);
        Assert.Null(second.Lock);
        Assert.NotNull(second.Holder);
        Assert.Equal(4242, second.Holder!.ProcessId);
        Assert.Equal("TEST-PC", second.Holder.MachineName);
        Assert.Equal("2.0.8", second.Holder.Version);
    }

    [Fact]
    public void AfterDispose_DirectoryCanBeLockedAgain_AndInfoRemoved()
    {
        var dir = Dir("data");
        var first = DataDirectoryLock.TryAcquire(dir, Holder(), retries: 0);
        Assert.Equal(DataDirectoryLock.AcquireStatus.Acquired, first.Status);
        Assert.True(File.Exists(Path.Combine(dir, DataDirectoryLock.InfoFileName)));
        first.Lock!.Dispose();
        Assert.False(File.Exists(Path.Combine(dir, DataDirectoryLock.InfoFileName)));

        var second = DataDirectoryLock.TryAcquire(dir, Holder(777), retries: 0);
        Assert.Equal(DataDirectoryLock.AcquireStatus.Acquired, second.Status);
        second.Lock!.Dispose();
    }

    [Fact]
    public void StaleInfoFromCrashedInstance_DoesNotBlockAcquire()
    {
        var dir = Dir("data");
        Directory.CreateDirectory(dir);
        // 上次崩溃残留的诊断文件、锁已释放：应能拿到锁并覆盖诊断。
        File.WriteAllText(Path.Combine(dir, DataDirectoryLock.InfoFileName),
            "machine=OLD-PC\nuser=ghost\npid=111\nversion=2.0.7\n");
        var result = DataDirectoryLock.TryAcquire(dir, Holder(), retries: 0);
        Assert.Equal(DataDirectoryLock.AcquireStatus.Acquired, result.Status);
        using var held = result.Lock!;
        var conflict = DataDirectoryLock.TryAcquire(dir, Holder(9999), retries: 0);
        Assert.Equal(4242, conflict.Holder!.ProcessId);
    }

    [Fact]
    public void AcquireAll_ConflictOnSecondDirectory_ReleasesFirst()
    {
        var a = Dir("a-roaming");
        var b = Dir("b-local");
        var blocker = DataDirectoryLock.TryAcquire(b, Holder(), retries: 0);
        Assert.Equal(DataDirectoryLock.AcquireStatus.Acquired, blocker.Status);
        using var heldB = blocker.Lock!;

        var result = DataDirectoryLock.TryAcquireAll(
            new[] { a, b }, Holder(9999), out var locks, retries: 0, retryDelayMs: 0);
        Assert.Equal(DataDirectoryLock.AcquireStatus.AlreadyHeld, result.Status);
        Assert.Empty(locks);

        // 第一把锁必须已释放，不留半套锁。
        var retryA = DataDirectoryLock.TryAcquire(a, Holder(555), retries: 0);
        Assert.Equal(DataDirectoryLock.AcquireStatus.Acquired, retryA.Status);
        retryA.Lock!.Dispose();
    }

    [Fact]
    public void AcquireAll_DedupesSameDirectory()
    {
        var dir = Dir("data");
        var result = DataDirectoryLock.TryAcquireAll(
            new[] { dir, dir + Path.DirectorySeparatorChar }, Holder(),
            out var locks, retries: 0, retryDelayMs: 0);
        Assert.Equal(DataDirectoryLock.AcquireStatus.Acquired, result.Status);
        Assert.Single(locks);
        foreach (var l in locks) l.Dispose();
    }

    [Fact]
    public void HolderInfo_SanitizesNewlinesAndCapsLength()
    {
        var evil = new DataDirectoryLock.HolderInfo(
            "PC\npid=1", new string('x', 500), 42, DateTimeOffset.UtcNow, "2.0.8\r\npid=2");
        var dir = Dir("data");
        var result = DataDirectoryLock.TryAcquire(dir, evil, retries: 0);
        Assert.Equal(DataDirectoryLock.AcquireStatus.Acquired, result.Status);
        using var held = result.Lock!;
        var conflict = DataDirectoryLock.TryAcquire(dir, Holder(9), retries: 0);
        Assert.NotNull(conflict.Holder);
        Assert.Equal(42, conflict.Holder!.ProcessId);
        Assert.True(conflict.Holder.UserName.Length <= 128);
        Assert.DoesNotContain("\n", conflict.Holder.MachineName);
    }

    // ---------- 内存保活分档 ----------

    private static IdleSuspendPolicy.SessionActivity Activity(
        bool current = false, bool busy = false, bool suspended = false,
        long lastActiveMs = 0) =>
        new(1, current, suspended, busy, lastActiveMs);

    [Fact]
    public void KeepAlive_CurrentAccountAlwaysActive()
    {
        var now = 10_000_000L;
        Assert.Equal(IdleSuspendPolicy.KeepAliveTier.Active,
            IdleSuspendPolicy.DecideTier(Activity(current: true, lastActiveMs: 1), now));
    }

    [Fact]
    public void KeepAlive_WarmWindowStaysActive_ThenIdle_ThenDeepSuspended()
    {
        var start = 1_000_000L;
        Assert.Equal(IdleSuspendPolicy.KeepAliveTier.Active,
            IdleSuspendPolicy.DecideTier(Activity(lastActiveMs: start), start + 59_999));
        Assert.Equal(IdleSuspendPolicy.KeepAliveTier.Idle,
            IdleSuspendPolicy.DecideTier(Activity(lastActiveMs: start), start + 60_000));
        Assert.Equal(IdleSuspendPolicy.KeepAliveTier.Idle,
            IdleSuspendPolicy.DecideTier(Activity(lastActiveMs: start), start + 179_999));
        Assert.Equal(IdleSuspendPolicy.KeepAliveTier.DeepSuspended,
            IdleSuspendPolicy.DecideTier(Activity(lastActiveMs: start), start + 180_000));
    }

    [Fact]
    public void KeepAlive_BusyNeverDeepSuspends_SoQuotaAndAvatarProbesSurvive()
    {
        var start = 1_000_000L;
        // 探针/下载/音频忙碌时再久也只停闲置档（Low 不挂起，脚本可执行）。
        Assert.Equal(IdleSuspendPolicy.KeepAliveTier.Idle,
            IdleSuspendPolicy.DecideTier(
                Activity(busy: true, lastActiveMs: start), start + 3_600_000));
    }

    [Fact]
    public void KeepAlive_UnknownOrSkewedActivityStaysActive()
    {
        Assert.Equal(IdleSuspendPolicy.KeepAliveTier.Active,
            IdleSuspendPolicy.DecideTier(Activity(lastActiveMs: 0), 5_000_000));
        Assert.Equal(IdleSuspendPolicy.KeepAliveTier.Active,
            IdleSuspendPolicy.DecideTier(Activity(lastActiveMs: 5_000_000), 4_000_000));
    }

    [Fact]
    public void SelectAccountsToSuspend_OnlyDeepTierNotAlreadySuspended()
    {
        var now = 2_000_000L;
        var sessions = new[]
        {
            new IdleSuspendPolicy.SessionActivity(1, true, false, false, now - 900_000),
            new IdleSuspendPolicy.SessionActivity(2, false, true, false, now - 900_000),
            new IdleSuspendPolicy.SessionActivity(3, false, false, true, now - 900_000),
            new IdleSuspendPolicy.SessionActivity(4, false, false, false, now - 90_000),
            new IdleSuspendPolicy.SessionActivity(5, false, false, false, now - 200_000),
        };
        Assert.Equal(new long[] { 5 },
            IdleSuspendPolicy.SelectAccountsToSuspend(sessions, now));
    }
}
