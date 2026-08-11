using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json;
using System.Threading;
using SFTPQuickSync.Models;

namespace SFTPQuickSync.Services;

/// <summary>
/// 方案配置持久化服务：
///   · 防抖合并写（200ms 内连续变更合并一次落盘）
///   · 原子写（.tmp + Move Replace），崩溃不损坏主文件
///   · 保留最近 3 份 .bak 回滚副本
///   · 修改参数自动保存，程序启动自动加载
///   · 失败不吞，记录到 Logger（注入可选）
/// </summary>
public class ProfileStorage
{
    private static readonly string BaseDir = AppContext.BaseDirectory;
    private static readonly string ConfigPath = Path.Combine(BaseDir, "profiles.json");
    private static readonly string BakPattern = "profiles.json.bak*";

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private const int DebounceMs = 200;
    private const int MaxBakCount = 3;

    // 防抖定时器（懒创建，System.Threading.Timer 线程池回调）
    private System.Threading.Timer? _debounceTimer;
    // 待写快照
    private List<SyncProfile>? _pendingSnapshot;
    // 防重入锁
    private readonly object _writeLock = new();

    /// <summary>失败日志回调（可选，不设置则静默 Debug.WriteLine）</summary>
    public Action<string, Exception>? OnError { get; set; }

    private void TraceError(string msg, Exception ex)
    {
        try { OnError?.Invoke(msg, ex); }
        catch { /* 回调本身也不能抛 */ }
        System.Diagnostics.Debug.WriteLine($"[ProfileStorage] {msg}: {ex}");
    }

    // ============================================================
    // 加载（无防抖，直接读；坏文件尝试 bak 回滚）
    // ============================================================
    public ObservableCollection<SyncProfile> Load()
    {
        // 1) 优先主文件
        if (File.Exists(ConfigPath))
        {
            try
            {
                var json = File.ReadAllText(ConfigPath);
                if (TryDeserialize(json, out var list))
                    return new ObservableCollection<SyncProfile>(list!);
            }
            catch (Exception ex)
            {
                TraceError($"读取 profiles.json 失败，尝试回滚 .bak", ex);
            }
        }

        // 2) 主文件坏了，尝试从 .bak 恢复
        var bak = GetLatestBak();
        if (bak != null)
        {
            try
            {
                var json = File.ReadAllText(bak);
                if (TryDeserialize(json, out var list))
                {
                    // 把好的 bak 写回主文件，用户下次启动不丢
                    File.Copy(bak, ConfigPath, true);
                    return new ObservableCollection<SyncProfile>(list!);
                }
            }
            catch (Exception ex)
            {
                TraceError($"回滚 {bak} 也失败", ex);
            }
        }

        return new ObservableCollection<SyncProfile>();
    }

    private static bool TryDeserialize(string json, out List<SyncProfile>? list)
    {
        try
        {
            list = JsonSerializer.Deserialize<List<SyncProfile>>(json, JsonOpts);
            return list != null;
        }
        catch
        {
            list = null;
            return false;
        }
    }

    // ============================================================
    // 保存：防抖 + 快照 + 原子写 + 滚动备份
    // ============================================================
    public void Save(IEnumerable<SyncProfile> profiles)
    {
        // 1) 立刻制作深快照（Copy），防抖期间原集合再变不会影响下次
        var snapshot = profiles.Select(p => p.Clone()).ToList();
        _pendingSnapshot = snapshot;

        // 2) (re)启动防抖定时器
        lock (_writeLock)
        {
            if (_debounceTimer == null)
            {
                _debounceTimer = new System.Threading.Timer(OnDebounceTick, null, DebounceMs, Timeout.Infinite);
            }
            else
            {
                _debounceTimer.Change(DebounceMs, Timeout.Infinite);
            }
        }
    }

    private void OnDebounceTick(object? _)
    {
        List<SyncProfile>? snapshot;
        lock (_writeLock)
        {
            snapshot = _pendingSnapshot;
            _pendingSnapshot = null;
        }
        if (snapshot == null) return;

        try
        {
            FlushInternal(snapshot);
        }
        catch (Exception ex)
        {
            TraceError("静默保存失败", ex);
        }
    }

    /// <summary>立即强制落盘（关闭窗口时调用）</summary>
    public void Flush()
    {
        List<SyncProfile>? snapshot;
        lock (_writeLock)
        {
            snapshot = _pendingSnapshot;
            _pendingSnapshot = null;
        }
        if (snapshot != null)
        {
            try { FlushInternal(snapshot); }
            catch (Exception ex) { TraceError("强制保存失败", ex); }
        }
    }

    private void FlushInternal(List<SyncProfile> snapshot)
    {
        string json = JsonSerializer.Serialize(snapshot, JsonOpts);
        string tmpPath = ConfigPath + ".tmp";

        // 1) 写临时文件
        File.WriteAllText(tmpPath, json);

        // 2) 主文件存在 → 先归档为 .bak 再替换
        if (File.Exists(ConfigPath))
        {
            try
            {
                RotateBak();
                File.Replace(tmpPath, ConfigPath, ConfigPath + ".bak0");
            }
            catch
            {
                // Replace 失败（跨卷/权限等）退化为 Move 覆盖
                File.Move(tmpPath, ConfigPath, true);
            }
        }
        else
        {
            File.Move(tmpPath, ConfigPath, true);
        }

        // 3) 确保最多 MaxBakCount 份 .bak
        TrimBaks();
    }

    /// <summary>bak 滚动：bak0→bak1，bak1→bak2，旧 bak2 删除</summary>
    private static void RotateBak()
    {
        for (int i = MaxBakCount - 1; i >= 0; i--)
        {
            var from = i == 0 ? ConfigPath + ".bak0" : ConfigPath + $".bak{i - 1}";
            var to = ConfigPath + $".bak{i}";
            if (i == MaxBakCount - 1 && File.Exists(to))
            {
                File.Delete(to);
            }
            if (File.Exists(from))
            {
                File.Move(from, to, true);
            }
        }
    }

    private static string? GetLatestBak()
    {
        try
        {
            var dir = Path.GetDirectoryName(ConfigPath) ?? ".";
            return Directory.EnumerateFiles(dir, BakPattern, SearchOption.TopDirectoryOnly)
                .OrderByDescending(f => File.GetLastWriteTimeUtc(f))
                .FirstOrDefault();
        }
        catch { return null; }
    }

    private static void TrimBaks()
    {
        try
        {
            var dir = Path.GetDirectoryName(ConfigPath) ?? ".";
            var files = Directory.EnumerateFiles(dir, BakPattern, SearchOption.TopDirectoryOnly)
                .OrderByDescending(f => File.GetLastWriteTimeUtc(f))
                .Skip(MaxBakCount);
            foreach (var f in files) File.Delete(f);
        }
        catch { /* 清理失败无妨 */ }
    }
}
