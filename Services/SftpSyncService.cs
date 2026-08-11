using System.Collections.Concurrent;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Renci.SshNet;
using Renci.SshNet.Common;
using SFTPQuickSync.Models;

namespace SFTPQuickSync.Services;

public class SyncResult
{
    public int TotalFiles { get; set; }
    public int UploadedFiles { get; set; }
    public int SkippedFiles { get; set; }
    public int DeletedFiles { get; set; }
    public long TotalBytes { get; set; }
    public TimeSpan Elapsed { get; set; }
}

internal sealed class ProgressBox
{
    public int Uploaded;
    public int Skipped;
    public long Bytes;
}

/// <summary>
/// 内容哈希清单：记录每个文件上次同步时的 SHA256，用于判断内容是否真的变了。
/// 存储在 程序目录/manifests/{profileName}.json。
/// </summary>
internal sealed class HashManifest
{
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = false };

    private readonly ConcurrentDictionary<string, string> _entries = new();
    private readonly string _manifestPath;

    public HashManifest(string profileName)
    {
        var dir = Path.Combine(AppContext.BaseDirectory, "manifests");
        Directory.CreateDirectory(dir);
        var safeName = string.Join("_", profileName.Split(Path.GetInvalidFileNameChars()));
        _manifestPath = Path.Combine(dir, safeName + ".json");
    }

    public void Load()
    {
        try
        {
            if (!File.Exists(_manifestPath)) return;
            var dict = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(_manifestPath));
            if (dict == null) return;
            foreach (var kv in dict) _entries[kv.Key] = kv.Value;
        }
        catch { /* 损坏则当空清单，最坏全量重传 */ }
    }

    public bool TryGetHash(string relativePath, out string? hash)
        => _entries.TryGetValue(relativePath, out hash);

    public void Update(string relativePath, string hash)
        => _entries[relativePath] = hash;

    /// <summary>裁剪为只保留当前存在的条目，避免 manifest 无限增长</summary>
    public void TrimTo(IEnumerable<string> relativePaths)
    {
        var keep = new HashSet<string>(relativePaths);
        foreach (var k in _entries.Keys.Where(k => !keep.Contains(k)).ToList())
            _entries.TryRemove(k, out _);
    }

    /// <summary>原子写盘（tmp → replace）</summary>
    public void Save()
    {
        try
        {
            var tmpPath = _manifestPath + ".tmp";
            File.WriteAllText(tmpPath, JsonSerializer.Serialize(_entries, JsonOpts));
            if (File.Exists(_manifestPath))
                File.Replace(tmpPath, _manifestPath, null);
            else
                File.Move(tmpPath, _manifestPath);
        }
        catch { /* 写失败不影响同步结果 */ }
    }
}

/// <summary>
/// SFTP 同步引擎：多线程并发上传、SHA256 增量校验、远端清理、断点续传、DryRun。
/// </summary>
public class SftpSyncService
{
    private const int TailCheckWindow = 4096;

    private readonly Logger _logger;

    public SftpSyncService(Logger logger) => _logger = logger;

    public async Task<SyncResult> SyncAsync(
        string host, int port, string user,
        string password, string keyPath, AuthMode auth,
        string localDir, string remoteDir, string profileName,
        int threads, bool dryRun,
        bool resumeUpload, bool resumeConservative, string ignorePatterns,
        CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var result = new SyncResult();

        // 切到线程池，避免后续同步 I/O 阻塞 UI
        await Task.Run(() => { }).ConfigureAwait(false);

        // 1. 校验本地目录
        if (!Directory.Exists(localDir))
        {
            _logger.Error($"本地目录不存在: {localDir}");
            throw new DirectoryNotFoundException($"本地目录不存在: {localDir}");
        }

        // 2. 解析忽略规则
        var ignore = new IgnoreMatcher(ignorePatterns);
        if (ignore.Count > 0)
            _logger.Info($"已加载 {ignore.Count} 条忽略规则");

        // 3. 探活连接 + ObjectPool
        _logger.Info($"正在连接到 {user}@{host}:{port} ...");
        using var probe = CreateSftpClient(host, port, user, password, keyPath, auth);
        try
        {
            probe.Connect();
        }
        catch (SshAuthenticationException ex) { _logger.Error($"认证失败: {ex.Message}"); throw; }
        catch (SshException ex) { _logger.Error($"连接失败: {ex.Message}"); throw; }
        catch (Exception ex) { _logger.Error($"连接异常: {ex.Message}"); throw; }

        if (!probe.IsConnected)
        {
            _logger.Error("无法建立 SFTP 连接");
            throw new InvalidOperationException("SFTP 连接失败");
        }

        _logger.Info("认证成功，已建立 SFTP 连接");
        ct.ThrowIfCancellationRequested();

        var poolSize = Math.Max(1, threads) + 1;
        using var pool = new SftpClientPool(poolSize,
            () => { var c = CreateSftpClient(host, port, user, password, keyPath, auth); c.Connect(); return c; });

        // 4. 扫描本地文件
        _logger.Info("开始递归扫描本地目录...");
        var localFiles = ScanLocalFiles(localDir, ignore);
        result.TotalFiles = localFiles.Count;
        _logger.Info($"扫描完成，共 {localFiles.Count} 个待同步文件" +
                     (ignore.Count > 0 ? $"（已按 {ignore.Count} 条忽略规则过滤）" : ""));

        if (localFiles.Count == 0)
            _logger.Warn("本地目录为空（或全部被忽略）");

        // 5. 确保远端根目录 + 加载 manifest + 扫描远端文件
        if (!dryRun)
            EnsureRemoteDir(probe, remoteDir);
        probe.Disconnect();

        // 始终加载 manifest：DryRun 也要读 manifest 才能判断"哪些会跳过"
        var manifest = new HashManifest(profileName);
        manifest.Load();
        _logger.Info($"已加载内容哈希清单: {profileName}");

        using var listRent = pool.Rent();
        var remoteFileMap = ScanRemoteFiles(listRent.Client, remoteDir);
        _logger.Info($"远端扫描完成，共 {remoteFileMap.Count} 个文件");

        // 6. 多线程上传
        var progress = new ProgressBox();
        var ensuredDirs = new ConcurrentDictionary<string, byte>();

        if (localFiles.Count > 0)
        {
            _logger.Info($"并发线程数: {threads}，{(dryRun ? "DryRun 模式（仅预览）" : "开始上传")}...");
            var actualConcurrency = Math.Max(1, Math.Min(threads, localFiles.Count));

            // 按大小降序 + 动态负载均衡分区
            localFiles = localFiles
                .Select(f => (path: f, len: new FileInfo(f).Length))
                .OrderByDescending(x => x.len)
                .Select(x => x.path)
                .ToList();

            var partitions = Partitioner.Create(localFiles, loadBalance: true)
                .GetPartitions(actualConcurrency);

            var workerTasks = partitions.Select(partition => Task.Run(async () =>
            {
                using var rent = pool.Rent();
                var client = rent.Client;

                while (partition.MoveNext())
                {
                    ct.ThrowIfCancellationRequested();
                    await UploadOneAsync(client, partition.Current, localDir, remoteDir,
                        dryRun, resumeUpload, resumeConservative,
                        manifest, remoteFileMap, ensuredDirs, progress, ct);
                }
            }, ct)).ToArray();

            try
            {
                await Task.WhenAll(workerTasks);
            }
            catch (OperationCanceledException)
            {
                manifest.Save();
                _logger.Warn($"任务已取消，已上传 {progress.Uploaded} 个文件");
                sw.Stop();
                result.UploadedFiles = progress.Uploaded;
                result.SkippedFiles = progress.Skipped;
                result.TotalBytes = progress.Bytes;
                result.Elapsed = sw.Elapsed;
                throw;
            }
        }

        // 7. manifest 清理 + 保存
        var currentRelativePaths = localFiles
            .Select(f => Path.GetRelativePath(localDir, f).Replace('\\', '/'))
            .ToHashSet();

        if (!dryRun)
        {
            manifest.TrimTo(currentRelativePaths);
            manifest.Save();
        }

        // 8. 远端清理：删除"远端有但本地没有"的文件 + 空目录
        var remoteOnlyFiles = remoteFileMap.Keys
            .Where(rel => !currentRelativePaths.Contains(rel))
            .ToList();

        if (remoteOnlyFiles.Count > 0)
        {
            if (dryRun)
            {
                foreach (var rel in remoteOnlyFiles)
                    _logger.Warn($"[DryRun] 将删除远端文件: {rel}");
                _logger.Info($"[DryRun] 共 {remoteOnlyFiles.Count} 个远端文件待删除");
            }
            else
            {
                using var cleanRent = pool.Rent();
                var cleanClient = cleanRent.Client;
                foreach (var rel in remoteOnlyFiles)
                {
                    ct.ThrowIfCancellationRequested();
                    var fullPath = $"{remoteDir.TrimEnd('/')}/{rel}";
                    try
                    {
                        cleanClient.DeleteFile(fullPath);
                        _logger.Warn($"已删除远端文件: {rel}");
                        result.DeletedFiles++;
                    }
                    catch (Exception ex)
                    {
                        _logger.Error($"删除远端文件失败: {rel} → {ex.Message}");
                    }
                }
                CleanEmptyRemoteDirs(cleanClient, remoteDir, isRoot: true);
            }
        }

        sw.Stop();

        result.UploadedFiles = progress.Uploaded;
        result.SkippedFiles = progress.Skipped;
        result.TotalBytes = progress.Bytes;
        result.Elapsed = sw.Elapsed;

        _logger.Done($"同步完成：上传 {progress.Uploaded} 个" +
                     (progress.Skipped > 0 ? $"，跳过 {progress.Skipped} 个" : "") +
                     (result.DeletedFiles > 0 ? $"，删除 {result.DeletedFiles} 个" : "") +
                     $"，耗时 {sw.Elapsed.TotalSeconds:F1}s");

        return result;
    }

    // ===================================================================
    // 连接
    // ===================================================================

    private SftpClient CreateSftpClient(string host, int port, string user,
        string password, string keyPath, AuthMode auth)
    {
        if (auth == AuthMode.Key && !string.IsNullOrWhiteSpace(keyPath) && File.Exists(keyPath))
        {
            var keyFile = new PrivateKeyFile(keyPath, password);
            return new SftpClient(new ConnectionInfo(host, port, user,
                new PrivateKeyAuthenticationMethod(user, keyFile)));
        }
        return new SftpClient(new ConnectionInfo(host, port, user,
            new PasswordAuthenticationMethod(user, password)));
    }

    // ===================================================================
    // 扫描
    // ===================================================================

    private Dictionary<string, long> ScanRemoteFiles(SftpClient client, string remoteDir)
    {
        var result = new Dictionary<string, long>();
        remoteDir = remoteDir.Replace('\\', '/').TrimEnd('/');
        ScanRemoteDir(client, remoteDir, remoteDir, result);
        return result;
    }

    private void ScanRemoteDir(SftpClient client, string root, string current, Dictionary<string, long> result)
    {
        try
        {
            foreach (var entry in client.ListDirectory(current))
            {
                if (entry.Name is "." or "..") continue;
                var fullPath = $"{current.TrimEnd('/')}/{entry.Name}";
                if (entry.IsDirectory)
                    ScanRemoteDir(client, root, fullPath, result);
                else if (entry.IsRegularFile)
                    result[Path.GetRelativePath(root, fullPath).Replace('\\', '/')] = entry.Length;
            }
        }
        catch (Exception ex)
        {
            _logger.Warn($"扫描远端目录失败: {current} → {ex.Message}");
        }
    }

    private List<string> ScanLocalFiles(string root, IgnoreMatcher ignore)
    {
        var files = new List<string>();
        ScanDirectory(new DirectoryInfo(root), root, ignore, files);
        return files;
    }

    private void ScanDirectory(DirectoryInfo dir, string root, IgnoreMatcher ignore, List<string> files)
    {
        try
        {
            foreach (var sub in dir.GetDirectories())
            {
                var rel = Path.GetRelativePath(root, sub.FullName).Replace('\\', '/');
                if (ignore.IsIgnored(rel, true)) { _logger.Skip($"[忽略] {rel}/"); continue; }
                ScanDirectory(sub, root, ignore, files);
            }
            foreach (var file in dir.GetFiles())
            {
                var rel = Path.GetRelativePath(root, file.FullName).Replace('\\', '/');
                if (ignore.IsIgnored(rel, false)) { _logger.Skip($"[忽略] {rel}"); continue; }
                files.Add(file.FullName);
            }
        }
        catch (UnauthorizedAccessException ex) { _logger.Error($"扫描目录权限不足: {dir.FullName} → {ex.Message}"); }
        catch (Exception ex) { _logger.Error($"扫描目录异常: {dir.FullName} → {ex.Message}"); }
    }

    // ===================================================================
    // 远端目录操作
    // ===================================================================

    private void EnsureRemoteDir(SftpClient client, string remotePath)
    {
        remotePath = remotePath.Replace('\\', '/').TrimEnd('/');
        if (string.IsNullOrEmpty(remotePath)) return;

        var parts = remotePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var isAbsolute = remotePath.StartsWith("/");

        // BUG 6 修复：统一用单一哨兵 ""，避免 "." 与首段 part="." 混淆
        // 逐级累加：绝对路径以 / 起步，相对路径从首段起
        var current = isAbsolute ? "/" : "";
        foreach (var part in parts)
        {
            if (part == ".") continue; // 跳过当前目录标记

            if (current == "/")
                current = "/" + part;           // 绝对路径首段
            else if (current.Length == 0)
                current = part;                 // 相对路径首段
            else
                current = current + "/" + part; // 后续拼接

            try
            {
                if (!client.Exists(current)) client.CreateDirectory(current);
            }
            catch { /* 目录可能已被其他线程创建 */ }
        }
    }

    /// <summary>后序递归清理远端空目录，根目录不删</summary>
    private void CleanEmptyRemoteDirs(SftpClient client, string remoteDir, bool isRoot = false)
    {
        remoteDir = remoteDir.Replace('\\', '/').TrimEnd('/');
        try
        {
            var entries = client.ListDirectory(remoteDir)
                .Where(e => e.Name is not "." and not "..")
                .ToList();

            foreach (var entry in entries)
                if (entry.IsDirectory)
                    CleanEmptyRemoteDirs(client, $"{remoteDir}/{entry.Name}");

            if (isRoot) return;

            // 子目录递归后重新检查是否空了
            if (!client.ListDirectory(remoteDir).Any(e => e.Name is not "." and not ".."))
            {
                try { client.DeleteDirectory(remoteDir); }
                catch { /* 非空或无权限 */ }
            }
        }
        catch { /* 列目录失败 */ }
    }

    // ===================================================================
    // 单文件上传
    // ===================================================================

    private async Task UploadOneAsync(
        SftpClient client, string file, string localDir, string remoteDir,
        bool dryRun,
        bool resumeUpload, bool resumeConservative,
        HashManifest manifest, Dictionary<string, long> remoteFileMap,
        ConcurrentDictionary<string, byte> ensuredDirs, ProgressBox progress,
        CancellationToken ct)
    {
        try
        {
            var relativePath = Path.GetRelativePath(localDir, file).Replace('\\', '/');
            var remotePath = $"{remoteDir.TrimEnd('/')}/{relativePath}";
            var fileInfo = new FileInfo(file);
            var sizeStr = FormatSize(fileInfo.Length);

            // 计算本地 SHA256（DryRun 也需要，用于判断内容是否变了）
            string localHash;
            using (var fs = File.OpenRead(file))
            using (var sha = SHA256.Create())
                localHash = BitConverter.ToString(sha.ComputeHash(fs)).Replace("-", "").ToLowerInvariant();

            // 用预扫描的 remoteFileMap 查远端状态（0 RTT）
            bool remoteExists = remoteFileMap.TryGetValue(relativePath, out long remoteSize);

            // 内容未变 + 远端完整 → 跳过
            if (manifest.TryGetHash(relativePath, out var oldHash) && oldHash == localHash)
            {
                if (remoteExists && remoteSize == fileInfo.Length)
                {
                    _logger.Skip($"跳过（内容未变）: {relativePath}");
                    Interlocked.Increment(ref progress.Skipped);
                    return;
                }
                _logger.Warn($"内容未变但远端缺失，重新上传: {relativePath}");
            }

            // DryRun：到这里说明内容变了或远端缺失，需要上传
            if (dryRun)
            {
                _logger.Upload($"[DryRun] {relativePath} → {sizeStr}");
                Interlocked.Increment(ref progress.Uploaded);
                return;
            }

            // 确保远程子目录存在（跨 worker 去重）
            var remoteSubDir = Path.GetDirectoryName(remotePath)?.Replace('\\', '/');
            if (!string.IsNullOrEmpty(remoteSubDir) && ensuredDirs.TryAdd(remoteSubDir, 0))
                EnsureRemoteDir(client, remoteSubDir);

            // 断点续传
            if (resumeUpload && remoteExists && remoteSize > 0 && remoteSize < fileInfo.Length)
            {
                bool tailMatch = !resumeConservative || remoteSize < TailCheckWindow ||
                    CheckTailMatch(client, remotePath, file, remoteSize);

                if (!tailMatch)
                    _logger.Warn($"远端尾部不一致，放弃续传（从头上传）: {relativePath}");
                else
                {
                    var resumePct = remoteSize * 100.0 / fileInfo.Length;
                    _logger.Upload($"续传 {relativePath} → {sizeStr}（从 {remoteSize:N0} 字节续，已完成 {resumePct:F1}%）");
                    using var fs = File.OpenRead(file);
                    fs.Seek(remoteSize, SeekOrigin.Begin);
                    using var remoteStream = client.Open(remotePath, FileMode.Append, FileAccess.Write);
                    await fs.CopyToAsync(remoteStream, 81920, ct).ConfigureAwait(false);
                    _logger.Done($"续传完成: {relativePath}");
                    Interlocked.Increment(ref progress.Uploaded);
                    Interlocked.Add(ref progress.Bytes, fileInfo.Length - remoteSize);
                    manifest.Update(relativePath, localHash);
                    return;
                }
            }

            if (resumeUpload && remoteExists && remoteSize > fileInfo.Length)
                _logger.Warn($"远端文件大于本地（{remoteSize:N0} > {fileInfo.Length:N0}），重新上传: {relativePath}");

            // 全量上传
            _logger.Upload($"{relativePath} → {sizeStr}");
            using (var fsFull = File.OpenRead(file))
            using (var remoteStream = client.Open(remotePath, FileMode.Create, FileAccess.Write))
                await fsFull.CopyToAsync(remoteStream, 81920, ct).ConfigureAwait(false);
            _logger.Done($"已完成: {relativePath}");

            Interlocked.Increment(ref progress.Uploaded);
            Interlocked.Add(ref progress.Bytes, fileInfo.Length);
            manifest.Update(relativePath, localHash);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger.Error($"上传失败: {file} → {ex.Message}");
        }
    }

    // ===================================================================
    // 续传尾部校验
    // ===================================================================

    /// <summary>对比远端和本地文件尾部 4KB 的 SHA256，一致才允许续传</summary>
    private static bool CheckTailMatch(SftpClient client, string remotePath, string localFile, long remoteSize)
    {
        if (remoteSize < TailCheckWindow) return true;

        try
        {
            byte[] localHash;
            using (var fs = File.OpenRead(localFile))
                localHash = HashTail(fs, remoteSize);

            byte[] remoteHash;
            using (var rs = client.OpenRead(remotePath))
                remoteHash = HashTail(rs, remoteSize);

            return localHash.AsSpan().SequenceEqual(remoteHash.AsSpan());
        }
        catch { return false; }
    }

    /// <summary>读取流尾部 4KB 并计算 SHA256</summary>
    private static byte[] HashTail(Stream stream, long remoteSize)
    {
        stream.Seek(remoteSize - TailCheckWindow, SeekOrigin.Begin);
        var window = new byte[TailCheckWindow];
        var read = 0;
        while (read < TailCheckWindow)
        {
            var n = stream.Read(window, read, TailCheckWindow - read);
            if (n <= 0) break;
            read += n;
        }
        using var sha = SHA256.Create();
        return sha.ComputeHash(window, 0, read);
    }

    // ===================================================================
    // 工具
    // ===================================================================

    private static string FormatSize(long bytes)
    {
        var kb = (bytes + 1023) / 1024.0;
        return kb >= 1024 ? $"{kb / 1024:F1} MB" : $"{kb:F1} KB";
    }

    // ===================================================================
    // SftpClient ObjectPool
    // ===================================================================

    private sealed class SftpClientRent : IDisposable
    {
        private readonly SftpClientPool _pool;
        private bool _returned;
        public SftpClient Client { get; }

        public SftpClientRent(SftpClient client, SftpClientPool pool)
        { Client = client; _pool = pool; }

        public void Dispose()
        {
            if (_returned) return;
            _returned = true;
            _pool.Return(Client);
        }
    }

    private sealed class SftpClientPool : IDisposable
    {
        private readonly ConcurrentStack<SftpClient> _stack = new();
        private readonly Func<SftpClient> _factory;
        private readonly int _maxCapacity;
        private readonly object _returnLock = new();
        private int _createdCount;

        public SftpClientPool(int maxCapacity, Func<SftpClient> factory)
        { _maxCapacity = maxCapacity; _factory = factory; }

        public SftpClientRent Rent()
        {
            if (_stack.TryPop(out var existing))
                return new SftpClientRent(existing, this);

            // CAS 占坑，超上限不修改计数
            int oldCount = _createdCount;
            while (oldCount < _maxCapacity)
            {
                if (Interlocked.CompareExchange(ref _createdCount, oldCount + 1, oldCount) == oldCount)
                {
                    try { return new SftpClientRent(_factory(), this); }
                    catch { Interlocked.Decrement(ref _createdCount); throw; }
                }
                oldCount = _createdCount;
            }

            // 超上限：临时新建，归还时直接释放
            return new SftpClientRent(_factory(), this);
        }

        internal void Return(SftpClient client)
        {
            if (client == null) return;
            if (!client.IsConnected) { SafeDisconnect(client); return; }

            // BUG 5 修复：Count 检查与 Push 必须原子，否则多线程并发归还会突破 _maxCapacity
            bool returned = false;
            lock (_returnLock)
            {
                if (_stack.Count < _maxCapacity)
                {
                    _stack.Push(client);
                    returned = true;
                }
            }
            if (!returned) SafeDisconnect(client);
        }

        private static void SafeDisconnect(SftpClient c)
        {
            try { c.Disconnect(); } catch { }
            try { c.Dispose(); } catch { }
        }

        public void Dispose()
        {
            foreach (var c in _stack) SafeDisconnect(c);
            _stack.Clear();
        }
    }
}
