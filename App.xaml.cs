using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Threading;

namespace SFTPQuickSync;

/// <summary>
/// 全局 WPF 应用入口：注册三路未处理异常 → 写入 crashes/ 目录并（Dispatcher 级别）不崩溃。
/// </summary>
public partial class App : System.Windows.Application
{
    private static readonly string CrashDir = Path.Combine(AppContext.BaseDirectory, "crashes");
    private static readonly object CrashLock = new();

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // 1) WPF Dispatcher (UI 线程) 未捕获异常
        DispatcherUnhandledException += OnDispatcherUnhandled;

        // 2) 非 UI 线程 / 终结器线程 未捕获异常（Finalizable）
        AppDomain.CurrentDomain.UnhandledException += OnAppDomainUnhandled;

        // 3) Task / ValueTask 被 GC 时仍未观察到的异常
        TaskScheduler.UnobservedTaskException += OnUnobservedTask;
    }

    private void OnDispatcherUnhandled(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        string path = WriteCrashLog("Dispatcher", e.Exception);
        e.Handled = true; // 不让程序崩溃；致命异常用户可手动关闭

        try
        {
            System.Windows.MessageBox.Show(
                $"UI 线程发生未处理异常，已记录日志：\n{path}\n\n错误信息：{e.Exception.Message}",
                "SFTPQuickSync 运行时异常",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
        catch { /* MessageBox 自己抛就彻底放弃 */ }
    }

    private void OnAppDomainUnhandled(object sender, UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject is Exception ex)
        {
            WriteCrashLog(e.IsTerminating ? "AppDomain(Terminating)" : "AppDomain", ex);
        }
        else
        {
            WriteCrashLogRaw(e.IsTerminating ? "AppDomain(Terminating)" : "AppDomain",
                $"非 Exception 类型异常对象: {e.ExceptionObject}");
        }
        // IsTerminating=true 时进程一定会死，Handled=false 也没用
    }

    private void OnUnobservedTask(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        WriteCrashLog("UnobservedTask", e.Exception);
        e.SetObserved(); // 至少别让 Finalizer 线程把进程拉崩
    }

    // ===================== Crash 落盘 =====================

    private static string WriteCrashLog(string kind, Exception ex)
    {
        var sb = new StringBuilder();
        sb.Append("=== SFTPQuickSync Crash Report ===\n");
        sb.Append("Time      : ").Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff")).Append('\n');
        sb.Append("Kind      : ").Append(kind).Append('\n');
        sb.Append("OS        : ").Append(Environment.OSVersion).Append('\n');
        sb.Append("Processors: ").Append(Environment.ProcessorCount).Append('\n');
        sb.Append("64BitProc : ").Append(Environment.Is64BitProcess).Append('\n');
        sb.Append("GCMode    : ").Append(System.Runtime.GCSettings.IsServerGC ? "Server" : "Workstation").Append('\n');
        sb.Append("WorkingSet: ").Append(Environment.WorkingSet / 1024 / 1024).Append(" MB\n");
        sb.Append("\n-- Exception Details --\n");
        sb.Append(Flatten(ex));
        sb.Append("\n-- End --\n");
        return WriteCrashLogRaw(kind, sb.ToString());
    }

    private static string WriteCrashLogRaw(string kind, string text)
    {
        lock (CrashLock)
        {
            try { Directory.CreateDirectory(CrashDir); } catch { /* noop */ }
            string path = Path.Combine(CrashDir,
                $"crash_{DateTime.Now:yyyyMMdd_HHmmss_fff}_{kind}.log");
            try
            {
                File.AppendAllText(path, text);
                return path;
            }
            catch
            {
                // 连落盘都失败，就别再抛了
                try { File.AppendAllText(Path.Combine(AppContext.BaseDirectory, "crash_fallback.log"), text); } catch { }
                return path;
            }
        }
    }

    private static string Flatten(Exception ex, int depth = 0)
    {
        if (ex == null || depth > 8) return "";
        var sb = new StringBuilder();
        string pad = new(' ', depth * 2);
        sb.Append(pad).Append("Type      : ").Append(ex.GetType().FullName).Append('\n');
        sb.Append(pad).Append("Message   : ").Append(ex.Message).Append('\n');
        if (!string.IsNullOrEmpty(ex.Source))
            sb.Append(pad).Append("Source    : ").Append(ex.Source).Append('\n');
        if (ex.TargetSite != null)
            sb.Append(pad).Append("Target    : ").Append(ex.TargetSite).Append('\n');
        if (ex.StackTrace != null)
            sb.Append(pad).Append("Stack     :\n").Append(pad).Append("  ")
                .Append(ex.StackTrace.Replace("\n", "\n  " + pad)).Append('\n');

        if (ex is AggregateException ae)
        {
            int i = 0;
            foreach (var inner in ae.InnerExceptions)
            {
                sb.Append(pad).Append($"-- Inner[{i++}] --\n");
                sb.Append(Flatten(inner, depth + 1));
            }
        }
        else if (ex.InnerException != null)
        {
            sb.Append(pad).Append("-- Inner --\n");
            sb.Append(Flatten(ex.InnerException, depth + 1));
        }
        return sb.ToString();
    }
}
