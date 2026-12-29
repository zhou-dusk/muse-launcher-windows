using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Windows;
using Microsoft.Web.WebView2.Core;
using MuseLauncher.Core;

namespace MuseLauncher;

public partial class App : Application
{
    private Mutex? singleInstanceMutex;
    private bool ownsMutex;
    private IReadOnlyList<DataDirectoryLock> dataDirectoryLocks = Array.Empty<DataDirectoryLock>();
    private CancellationTokenSource? pipeCts;
    private Task? pipeTask;
    private string pipeName = "";
    private readonly List<string[]> pendingInputs = new();

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        ProxySecretDpapi.Install();
        InstallCrashLogging();
        Strings.SetLanguage(LanguageHelper.System);
        try
        {
            var identity = WindowsIdentity.GetCurrent().User?.Value
                ?? throw new InvalidOperationException(Strings.AppNoUser);
            var suffix = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)))[..24];
            pipeName = "MuseLauncher.Args." + suffix + "." + Process.GetCurrentProcess().SessionId;
            singleInstanceMutex = new Mutex(false, "Local\\MuseLauncher." + suffix);
            try { ownsMutex = singleInstanceMutex.WaitOne(0); }
            catch (AbandonedMutexException) { ownsMutex = true; }
            if (!ownsMutex)
            {
                if (!TryForwardArgs(e.Args))
                    MessageBox.Show(Strings.AppAlreadyRunning, Strings.AppName);
                Shutdown(0);
                return;
            }

            // 数据目录文件锁：按用户互斥量只覆盖同一会话，跨会话/跨用户同开同一份
            // 账号数据与 WebView2 Profile 会双写损坏 LevelDB。锁漫游账号目录与
            // 本地 Profile 根目录两处，拿到锁才建主窗口；拿不到给人话提示并退出，
            // 绝不静默双开。锁持有到进程退出（OnExit 释放）。
            var lockResult = DataDirectoryLock.TryAcquireAll(
                new[]
                {
                    Path.Combine(Environment.GetFolderPath(
                        Environment.SpecialFolder.ApplicationData), "MuseLauncher"),
                    Path.Combine(Environment.GetFolderPath(
                        Environment.SpecialFolder.LocalApplicationData), "MuseLauncher"),
                },
                DataDirectoryLock.HolderInfo.Current(UpdateService.CurrentVersion),
                out var locks);
            if (lockResult.Status != DataDirectoryLock.AcquireStatus.Acquired)
            {
                Log.I("App", "data directory lock not acquired: " + lockResult.Status
                    + " error=" + (lockResult.Error?.GetType().Name ?? "none"));
                MessageBox.Show(
                    lockResult.Status == DataDirectoryLock.AcquireStatus.AlreadyHeld
                        ? Strings.F(nameof(Strings.AppDataDirLockedFmt),
                            DescribeLockHolder(lockResult.Holder))
                        : Strings.AppDataDirLockFailed,
                    Strings.AppName, MessageBoxButton.OK, MessageBoxImage.Warning);
                Shutdown(0);
                return;
            }
            dataDirectoryLocks = locks;

            if (!IsWebView2RuntimeAvailable())
            {
                ShowRuntimeDialog();
                Shutdown(1);
                return;
            }
            var window = new MainWindow();
            MainWindow = window;
            window.Show();
            StartPipeServer();
            if (e.Args.Length > 0) pendingInputs.Add(e.Args);
            foreach (var input in pendingInputs) DispatchInput(input);
            pendingInputs.Clear();
        }
        catch (Exception ex)
        {
            Log.I("App", "startup failed: " + ex.GetType().Name);
            MessageBox.Show(Strings.AppStartupFailedPrefix + ex.Message, Strings.AppName,
                MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    /// <summary>未处理异常写入日志文件（只记类型与堆栈，堆栈经 Log 脱敏）。</summary>
    private void InstallCrashLogging()
    {
        DispatcherUnhandledException += (_, args) =>
        {
            Log.I("Crash", $"dispatcher unhandled: {args.Exception.GetType().FullName}\n{args.Exception.StackTrace}");
            args.Handled = true; // 记录后不让单个窗口异常拖垮整个应用
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            var ex = args.ExceptionObject as Exception;
            Log.I("Crash", $"appdomain unhandled terminating={args.IsTerminating}: {ex?.GetType().FullName}\n{ex?.StackTrace}");
        };
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            Log.I("Crash", $"unobserved task: {args.Exception.GetType().FullName}\n{args.Exception.StackTrace}");
            args.SetObserved();
        };
    }

    private static string DescribeLockHolder(DataDirectoryLock.HolderInfo? holder)
    {
        if (holder == null || holder.ProcessId <= 0)
            return Strings.AppDataDirLockHolderUnknown;
        var where = holder.MachineName.Length > 0 ? holder.MachineName : "-";
        var started = holder.StartedAtUtc == DateTimeOffset.MinValue
            ? "-"
            : holder.StartedAtUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
        return Strings.F(nameof(Strings.AppDataDirLockHolderFmt),
            holder.ProcessId, where, started);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        pipeCts?.Cancel();
        foreach (var dataLock in dataDirectoryLocks) dataLock.Dispose();
        dataDirectoryLocks = Array.Empty<DataDirectoryLock>();
        if (ownsMutex)
        {
            try { singleInstanceMutex?.ReleaseMutex(); } catch (ApplicationException) { }
        }
        singleInstanceMutex?.Dispose();
        base.OnExit(e);
    }

    private static bool IsWebView2RuntimeAvailable()
    {
        try { return !string.IsNullOrEmpty(CoreWebView2Environment.GetAvailableBrowserVersionString()); }
        catch { return false; }
    }

    private static void ShowRuntimeDialog()
    {
        if (MessageBox.Show(Strings.RuntimeNeedMsg, Strings.RuntimeNeedTitle,
            MessageBoxButton.OKCancel, MessageBoxImage.Warning) == MessageBoxResult.OK)
            TryOpenUrl("https://go.microsoft.com/fwlink/p/?LinkId=2124703");
    }

    public static void TryOpenUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")) return;
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception ex) { Log.I("App", "open URL failed: " + ex.GetType().Name); }
    }

    private bool TryForwardArgs(string[] args)
    {
        try
        {
            var payload = LaunchArgumentsCodec.Encode(args);
            using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.Out,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            client.Connect(2000);
            var header = new byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(header, payload.Length);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            client.WriteAsync(header, timeout.Token).AsTask().GetAwaiter().GetResult();
            client.WriteAsync(payload, timeout.Token).AsTask().GetAwaiter().GetResult();
            return true;
        }
        catch (Exception ex)
        {
            Log.I("App", "input forwarding failed: " + ex.GetType().Name);
            return false;
        }
    }

    private void StartPipeServer()
    {
        pipeCts = new CancellationTokenSource();
        pipeTask = Task.Run(() => ListenAsync(pipeCts.Token));
    }

    private async Task ListenAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await using var server = new NamedPipeServerStream(pipeName, PipeDirection.In, 1,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await server.WaitForConnectionAsync(cancellationToken);
                using var readTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                readTimeout.CancelAfter(TimeSpan.FromSeconds(5));
                var header = new byte[4];
                await server.ReadExactlyAsync(header, readTimeout.Token);
                var length = BinaryPrimitives.ReadInt32LittleEndian(header);
                if (length <= 0 || length > LaunchArgumentsCodec.MaxPayloadBytes)
                    throw new InvalidDataException("无效的输入长度");
                var payload = new byte[length];
                await server.ReadExactlyAsync(payload, readTimeout.Token);
                var args = LaunchArgumentsCodec.Decode(payload);
                await Dispatcher.InvokeAsync(() => DispatchInput(args));
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                if (cancellationToken.IsCancellationRequested) return;
                Log.I("App", "input receiver failed: " + ex.GetType().Name);
                try { await Task.Delay(100, cancellationToken); }
                catch (OperationCanceledException) { return; }
            }
        }
    }

    private void DispatchInput(string[] args)
    {
        Dispatcher.VerifyAccess();
        if (MainWindow is not MainWindow window) return;
        if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
        window.Activate();
        window.HandleLaunchCommands(args);
    }
}
