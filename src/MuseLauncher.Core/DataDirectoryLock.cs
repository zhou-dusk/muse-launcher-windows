using System.Globalization;
using System.Text;

namespace MuseLauncher.Core;

/// <summary>
/// 数据目录文件锁：防止两个启动器实例（不同 Windows 会话/用户、更新重启竞态等，
/// 按用户互斥量覆盖不到的情形）同时打开同一份账号数据与 WebView2 Profile，
/// 避免 LevelDB / WebView2 用户数据目录被双写损坏。
///
/// 做法：目录下 .launcher.lock 以 FileShare.None 独占打开并持有到进程退出；
/// 占用者诊断（机器/用户/PID/启动时间/版本）写在旁边的 .launcher.lock.info，
/// 第二个实例拿不到锁时读它给出人话提示。锁文件本身不删除（避免删除竞态造出
/// 两把锁），干净退出时只删诊断文件；崩溃残留的诊断文件会在下次拿到锁时覆盖，
/// 且只在拿不到锁时才被读取，不会把已退出的占用者误报为正在运行之外的情形
/// （新占用者写入诊断前的毫秒级窗口内可能读到旧诊断，提示文案用「可能」措辞）。
/// </summary>
public sealed class DataDirectoryLock : IDisposable
{
    public const string LockFileName = ".launcher.lock";
    public const string InfoFileName = ".launcher.lock.info";

    private readonly FileStream stream;
    private readonly string infoPath;
    private bool disposed;

    private DataDirectoryLock(string directory, FileStream stream, string infoPath)
    {
        Directory = directory;
        this.stream = stream;
        this.infoPath = infoPath;
    }

    public string Directory { get; }

    /// <summary>占用者诊断信息。仅用于本机提示，不外传、不写日志全文。</summary>
    public sealed record HolderInfo(
        string MachineName,
        string UserName,
        int ProcessId,
        DateTimeOffset StartedAtUtc,
        string Version)
    {
        public static HolderInfo Current(string version) => new(
            Environment.MachineName,
            Environment.UserName,
            Environment.ProcessId,
            DateTimeOffset.UtcNow,
            version);

        internal string Serialize()
        {
            var sb = new StringBuilder();
            sb.Append("machine=").Append(Sanitize(MachineName)).Append('\n');
            sb.Append("user=").Append(Sanitize(UserName)).Append('\n');
            sb.Append("pid=").Append(ProcessId.ToString(CultureInfo.InvariantCulture)).Append('\n');
            sb.Append("startedUtc=")
                .Append(StartedAtUtc.ToString("o", CultureInfo.InvariantCulture)).Append('\n');
            sb.Append("version=").Append(Sanitize(Version)).Append('\n');
            return sb.ToString();
        }

        internal static HolderInfo? TryParse(string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            string machine = "", user = "", version = "";
            var pid = 0;
            var started = DateTimeOffset.MinValue;
            foreach (var line in text.Split('\n'))
            {
                var eq = line.IndexOf('=');
                if (eq <= 0) continue;
                var key = line[..eq].Trim();
                var value = Sanitize(line[(eq + 1)..].Trim());
                switch (key)
                {
                    case "machine": machine = value; break;
                    case "user": user = value; break;
                    case "version": version = value; break;
                    case "pid":
                        int.TryParse(value, NumberStyles.Integer,
                            CultureInfo.InvariantCulture, out pid);
                        break;
                    case "startedUtc":
                        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture,
                            DateTimeStyles.RoundtripKind, out started);
                        break;
                }
            }
            if (pid <= 0 && machine.Length == 0 && user.Length == 0) return null;
            return new HolderInfo(machine, user, pid, started, version);
        }

        private static string Sanitize(string? value)
        {
            if (string.IsNullOrEmpty(value)) return "";
            var cleaned = value.Replace('\r', ' ').Replace('\n', ' ').Trim();
            return cleaned.Length <= 128 ? cleaned : cleaned[..128];
        }
    }

    public enum AcquireStatus
    {
        Acquired,
        /// <summary>已被另一个实例占用（共享/锁定冲突）。</summary>
        AlreadyHeld,
        /// <summary>权限、磁盘等其他原因无法加锁；为防数据损坏同样不应继续打开。</summary>
        Failed,
    }

    public sealed record AcquireResult(
        AcquireStatus Status,
        DataDirectoryLock? Lock,
        HolderInfo? Holder,
        string? Directory,
        Exception? Error);

    /// <summary>
    /// 尝试锁定一个数据目录。冲突时短暂重试（覆盖旧实例正在退出的窗口），
    /// 仍冲突则返回占用者诊断（读不到时 Holder 为 null，调用方用通用文案）。
    /// </summary>
    public static AcquireResult TryAcquire(
        string directory, HolderInfo holder, int retries = 3, int retryDelayMs = 300)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        ArgumentNullException.ThrowIfNull(holder);
        var fullDir = Path.GetFullPath(directory);
        var lockPath = Path.Combine(fullDir, LockFileName);
        var infoPath = Path.Combine(fullDir, InfoFileName);

        for (var attempt = 0; ; attempt++)
        {
            try
            {
                System.IO.Directory.CreateDirectory(fullDir);
                var stream = new FileStream(lockPath, FileMode.OpenOrCreate,
                    FileAccess.ReadWrite, FileShare.None);
                var acquired = new DataDirectoryLock(fullDir, stream, infoPath);
                acquired.WriteHolderInfo(holder);
                return new AcquireResult(AcquireStatus.Acquired, acquired, holder, fullDir, null);
            }
            catch (Exception ex) when (IsSharingConflict(ex))
            {
                if (attempt < retries)
                {
                    Thread.Sleep(retryDelayMs);
                    continue;
                }
                return new AcquireResult(AcquireStatus.AlreadyHeld, null,
                    ReadHolderInfo(infoPath), fullDir, ex);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                       or NotSupportedException)
            {
                return new AcquireResult(AcquireStatus.Failed, null, null, fullDir, ex);
            }
        }
    }

    /// <summary>
    /// 按确定顺序锁定多个数据目录（漫游账号目录 + 本地 Profile 根目录）。
    /// 任一失败释放已拿到的锁，绝不带着半套锁继续运行。重复目录只锁一次。
    /// </summary>
    public static AcquireResult TryAcquireAll(
        IEnumerable<string> directories, HolderInfo holder,
        out IReadOnlyList<DataDirectoryLock> locks,
        int retries = 3, int retryDelayMs = 300)
    {
        ArgumentNullException.ThrowIfNull(directories);
        var distinct = directories
            .Where(d => !string.IsNullOrWhiteSpace(d))
            .Select(NormalizeDirectory)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(d => d, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var taken = new List<DataDirectoryLock>();
        foreach (var dir in distinct)
        {
            var result = TryAcquire(dir, holder, retries, retryDelayMs);
            if (result.Status != AcquireStatus.Acquired)
            {
                foreach (var held in taken) held.Dispose();
                locks = Array.Empty<DataDirectoryLock>();
                return result;
            }
            taken.Add(result.Lock!);
        }
        locks = taken;
        return new AcquireResult(AcquireStatus.Acquired, null, holder, null, null);
    }

    private static string NormalizeDirectory(string directory)
    {
        var full = Path.GetFullPath(directory);
        var trimmed = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return trimmed.Length > 0 ? trimmed : full;
    }

    private void WriteHolderInfo(HolderInfo holder)
    {
        // 诊断只是提示用，写失败不影响锁本身。临时文件 + 覆盖移动，读者不会读到半截。
        try
        {
            var tempPath = infoPath + "." + Environment.ProcessId + ".tmp";
            File.WriteAllText(tempPath, holder.Serialize(), new UTF8Encoding(false));
            File.Move(tempPath, infoPath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 忽略：第二个实例会退回通用提示文案。
        }
    }

    private static HolderInfo? ReadHolderInfo(string infoPath)
    {
        // 占用者刚拿到锁、诊断还没写完时短暂重试几次再放弃。
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                using var stream = new FileStream(infoPath, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream, Encoding.UTF8);
                var parsed = HolderInfo.TryParse(reader.ReadToEnd());
                if (parsed != null) return parsed;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 诊断文件不存在/不可读：退回通用文案。
            }
            if (attempt < 2) Thread.Sleep(150);
        }
        return null;
    }

    private static bool IsSharingConflict(Exception ex)
    {
        // Windows: ERROR_SHARING_VIOLATION 0x20 / ERROR_LOCK_VIOLATION 0x21。
        var code = ex.HResult & 0xFFFF;
        if (code is 0x20 or 0x21) return true;
        // Unix 上 .NET 以 IOException 报告 flock 冲突（EAGAIN/EWOULDBLOCK），
        // 与一般 IO 错误难以区分；锁文件场景下 IOException 基本都是被占用，
        // 权限问题走 UnauthorizedAccessException，单独归 Failed。
        return ex is IOException && !OperatingSystem.IsWindows();
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        // 先删诊断再放锁：下一个实例拿到锁时不会读到本实例的残留诊断。
        try { File.Delete(infoPath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        stream.Dispose();
    }
}
