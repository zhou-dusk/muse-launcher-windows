using System.IO;
using System.Text.RegularExpressions;

namespace MuseLauncher;

/// <summary>
/// 轻量文件日志（对应安卓 logcat 的 MusePerf / MuseAuth / MuseWebview tag）。
/// 写入 %LOCALAPPDATA%\MuseLauncher\log.txt，启动时超过 5MB 截断。
/// </summary>
public static class Log
{
    private static readonly object Gate = new();
    private static string? path;

    public static string FilePath
    {
        get
        {
            lock (Gate)
            {
                if (path == null)
                {
                    var dir = Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                        "MuseLauncher");
                    Directory.CreateDirectory(dir);
                    path = Path.Combine(dir, "log.txt");
                    try
                    {
                        var fi = new FileInfo(path);
                        if (fi.Exists && fi.Length > 5 * 1024 * 1024) fi.Delete();
                    }
                    catch
                    {
                        // 截断失败不影响使用
                    }
                }
                return path;
            }
        }
    }

    /// <summary>测试必须在创建任何浏览器或窗口前调用；仅接受临时目录的子目录，不探测正式日志。</summary>
    internal static void ConfigureDirectoryForTests(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        lock (Gate)
        {
            var target = Path.GetFullPath(directory);
            var relative = Path.GetRelativePath(Path.GetFullPath(Path.GetTempPath()), target);
            if (relative is "." or ".." || Path.IsPathRooted(relative)
                || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                throw new ArgumentException("测试日志目录必须位于临时目录内", nameof(directory));
            Directory.CreateDirectory(target);
            path = Path.Combine(target, "log.txt");
        }
    }

    // 日志脱敏：URL 账密、password/token/cookie/secret 等键值一律打码，
    // 防止代理密码、登录 Cookie、令牌经异常信息或 URL 写入日志文件。
    private static readonly Regex UrlUserInfo = new(@"(://)[^/@\s:]+:[^/@\s]+@", RegexOptions.Compiled);
    private static readonly Regex SecretKeyValue = new(
        @"(?i)\b(password|passwd|pwd|token|cookie|secret|authorization|api[_-]?key)\b\s*[:=]\s*[^\s,;']+",
        RegexOptions.Compiled);

    internal static string Redact(string msg)
    {
        if (string.IsNullOrEmpty(msg)) return msg;
        msg = UrlUserInfo.Replace(msg, "$1***:***@");
        msg = SecretKeyValue.Replace(msg, "$1=***");
        return msg;
    }

    public static void I(string tag, string msg)
    {
        var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{tag}] {Redact(msg)}";
        System.Diagnostics.Debug.WriteLine(line);
        try
        {
            lock (Gate) File.AppendAllText(FilePath, line + Environment.NewLine);
        }
        catch
        {
            // 日志尽力而为
        }
    }
}
