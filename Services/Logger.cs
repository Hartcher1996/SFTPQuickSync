using System.Collections.Specialized;
using System.Windows.Threading;

namespace SFTPQuickSync.Services;

/// <summary>
/// 日志等级（对应原型中日志分级标签颜色）
/// </summary>
public enum LogLevel
{
    Info,
    Upload,
    Done,
    Warn,
    Error,
    Skip
}

/// <summary>
/// 单条日志记录
/// </summary>
public class LogEntry
{
    public DateTime Time { get; set; }
    public LogLevel Level { get; set; }
    public string Message { get; set; } = "";
    public string LevelText => Level.ToString().ToUpper();
}

/// <summary>
/// 高性能日志服务（H1 优化版）：
///   · 后台线程只入队 List（零 UI 相关）
///   · UI 线程 30ms 节流批量 <code>AddRange</code>，单次 Reset 通知
///   · 最大 10000 条滚替（避免长时间同步内存膨胀）
///   · 跨线程安全：Dispatcher 回 UI 统一写 <see cref="Entries"/>
/// </summary>
public class Logger
{
    public const int DefaultCapacity = 10000;
    private const int ThrottleMs = 30;

    // 待出队缓冲（后台线程写，Dispatcher 线程一次性读）
    private readonly object _pendingLock = new();
    private readonly List<LogEntry> _pending = new();

    // 一次性出队时用的两个缓冲（互相交换指针；都不能 readonly 因为 tuple 解构会赋值）
    private List<LogEntry> _swapA = new();
    private List<LogEntry> _swapB = new();
    private List<LogEntry> _activeSwap; // 指向当前"空闲"的那个列表
    private DispatcherTimer _flushTimer; // 不能 readonly：构造后 Start() 会修改内部状态

    /// <summary>UI 绑定集合 — 只在 UI 线程读写。</summary>
    public RangeObservableCollection<LogEntry> Entries { get; }

    /// <summary>同步锁（兼容 WPF BindingOperations.EnableCollectionSynchronization；这里一般不再需要，但保留防止老代码用）</summary>
    public object SyncRoot { get; } = new();

    public int Count => Entries.Count;

    public event Action? LogCleared;

    public Logger()
    {
        Entries = new RangeObservableCollection<LogEntry>(DefaultCapacity);
        _activeSwap = _swapA; // 初始活动槽指向 A

        // UI 线程 DispatcherTimer：每 30ms 把 pending 合并 Append 到 Entries
        _flushTimer = new DispatcherTimer(
            TimeSpan.FromMilliseconds(ThrottleMs),
            DispatcherPriority.Background,
            OnFlushTick,
            Dispatcher.CurrentDispatcher);
        _flushTimer.Stop();
    }

    // ===================== 日志入口（后台线程友好） =====================

    private void Log(LogLevel level, string message)
    {
        var entry = new LogEntry
        {
            Time = DateTime.Now,
            Level = level,
            Message = message
        };

        bool needStart;
        lock (_pendingLock)
        {
            _pending.Add(entry);
            needStart = _pending.Count == 1;
        }

        // 第一条进入时启动计时器；后续 timer tick 会把它们一起 Flush
        if (needStart)
        {
            try { _flushTimer.Start(); }
            catch
            {
                // 极端情况下跨线程访问 timer（虽然 DispatcherTimer 是 UI 关联），失败就直接 Flush（同步一次）
                TryFlush();
            }
        }
    }

    public void Info(string msg) => Log(LogLevel.Info, msg);
    public void Upload(string msg) => Log(LogLevel.Upload, msg);
    public void Done(string msg) => Log(LogLevel.Done, msg);
    public void Warn(string msg) => Log(LogLevel.Warn, msg);
    public void Error(string msg) => Log(LogLevel.Error, msg);
    public void Skip(string msg) => Log(LogLevel.Skip, msg);

    // ===================== 节流 Flush =====================

    private void OnFlushTick(object? sender, EventArgs e)
    {
        bool hasWork = TryFlush();
        if (!hasWork) _flushTimer.Stop();
    }

    /// <summary>尝试把 pending 合并到 Entries；有工作返回 true</summary>
    private bool TryFlush()
    {
        // 1) 锁内：_pending 的内容移动到活动 swap 缓冲
        lock (_pendingLock)
        {
            if (_pending.Count == 0) return false;
            _activeSwap.AddRange(_pending);
            _pending.Clear();
        }

        // 2) 一次性 AddRange；然后 swap 翻转到另一个缓冲（避免下次写的时候同一个正在 Clear）
        Entries.AddRange(_activeSwap);
        _activeSwap.Clear();
        _activeSwap = ReferenceEquals(_activeSwap, _swapA) ? _swapB : _swapA;
        return true;
    }

    /// <summary>清空全部日志（UI 线程调用）</summary>
    public void Clear()
    {
        lock (_pendingLock) _pending.Clear();
        Entries.Clear();
        LogCleared?.Invoke();
    }
}
