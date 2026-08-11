using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Windows.Data;
using System.Windows.Input;
using Microsoft.Win32;
using Renci.SshNet;
using SFTPQuickSync.Models;
using SFTPQuickSync.Services;

namespace SFTPQuickSync.ViewModels;

/// <summary>
/// 主窗口 ViewModel：管理多方案、同步任务、连通性测试、日志。
/// </summary>
public class MainViewModel : INotifyPropertyChanged
{
    private readonly ProfileStorage _storage = new();
    private readonly SftpSyncService _syncService;
    private CancellationTokenSource? _cts;

    private SyncProfile? _current;
    private bool _isRunning;
    private bool _isTesting;
    private string _statusText = "空闲";
    private bool _statusRunning;
    private int _selectedProfileIndex = -1;

    public Logger Logger { get; }
    public ObservableCollection<SyncProfile> Profiles { get; }

    /// <summary>配置持久化（给 UI 层关窗时调 Flush + 订阅保存失败告警）</summary>
    internal ProfileStorage Storage => _storage;

    /// <summary>当前选中的方案（UI 双向绑定目标）</summary>
    public SyncProfile? Current
    {
        get => _current;
        set
        {
            if (_current != null)
                _current.PropertyChanged -= OnCurrentPropertyChanged;

            _current = value;

            if (_current != null)
                _current.PropertyChanged += OnCurrentPropertyChanged;

            OnPropertyChanged();
        }
    }

    /// <summary>下拉选中索引</summary>
    public int SelectedProfileIndex
    {
        get => _selectedProfileIndex;
        set
        {
            if (SetField(ref _selectedProfileIndex, value) && value >= 0 && value < Profiles.Count)
            {
                Current = Profiles[value];
            }
        }
    }

    /// <summary>是否正在同步</summary>
    public bool IsRunning
    {
        get => _isRunning;
        set
        {
            if (SetField(ref _isRunning, value))
            {
                StatusRunning = value;
                StatusText = value ? "同步中" : "空闲";
                OnPropertyChanged(nameof(StartButtonText));
                OnPropertyChanged(nameof(CanStart));
                OnPropertyChanged(nameof(CanStop));
            }
        }
    }

    /// <summary>是否正在测试连通性</summary>
    public bool IsTesting
    {
        get => _isTesting;
        set
        {
            if (SetField(ref _isTesting, value))
            {
                OnPropertyChanged(nameof(CanTest));
                OnPropertyChanged(nameof(TestButtonText));
            }
        }
    }

    public bool CanStart => !IsRunning;
    public bool CanStop => IsRunning;
    public bool CanTest => !IsRunning && !IsTesting;
    public string StartButtonText => IsRunning ? "同步中..." : "开始推送";
    public string TestButtonText => IsTesting ? "测试中..." : "测试连通";

    public string StatusText
    {
        get => _statusText;
        set => SetField(ref _statusText, value);
    }

    public bool StatusRunning
    {
        get => _statusRunning;
        set => SetField(ref _statusRunning, value);
    }

    public int LogCount => Logger.Count;

    // === Commands ===
    public ICommand NewSchemeCommand { get; }
    public ICommand DeleteSchemeCommand { get; }
    public ICommand StartSyncCommand { get; }
    public ICommand StopSyncCommand { get; }
    public ICommand TestConnectionCommand { get; }
    public ICommand ClearLogCommand { get; }
    public ICommand BrowseKeyCommand { get; }
    public ICommand BrowseDirCommand { get; }
    public ICommand IncrementThreadCommand { get; }
    public ICommand DecrementThreadCommand { get; }

    public MainViewModel()
    {
        Logger = new Logger();
        _syncService = new SftpSyncService(Logger);

        // 订阅配置持久化失败告警
        _storage.OnError = (msg, ex) => Logger.Error($"[配置] {msg}: {ex.Message}");

        Profiles = _storage.Load();

        // 首次运行时创建默认方案
        if (Profiles.Count == 0)
        {
            Profiles.Add(new SyncProfile { Name = "新方案" });
        }

        SelectedProfileIndex = 0;

        // 日志集合由 Logger 内部按 30ms 节流+UI 线程 AddRange（不再需要跨线程锁）
        Logger.Entries.CollectionChanged += (s, e) => OnPropertyChanged(nameof(LogCount));
        Logger.LogCleared += () => OnPropertyChanged(nameof(LogCount));

        NewSchemeCommand = new RelayCommand(NewScheme);
        DeleteSchemeCommand = new RelayCommand(DeleteScheme, () => Profiles.Count > 1);
        StartSyncCommand = new RelayCommand(StartSync, () => CanStart);
        StopSyncCommand = new RelayCommand(StopSync, () => CanStop);
        TestConnectionCommand = new RelayCommand(TestConnection, () => CanTest);
        ClearLogCommand = new RelayCommand(() => Logger.Clear());
        BrowseKeyCommand = new RelayCommand(BrowseKey);
        BrowseDirCommand = new RelayCommand(BrowseDir);
        IncrementThreadCommand = new RelayCommand(() => { if (Current != null) Current.Threads++; });
        DecrementThreadCommand = new RelayCommand(() => { if (Current != null) Current.Threads--; });
    }

    /// <summary>当前方案属性变化 → 自动保存</summary>
    private void OnCurrentPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        AutoSave();
        // 切换认证方式时触发 UI 刷新
        if (e.PropertyName == nameof(SyncProfile.Auth))
        {
            OnPropertyChanged(nameof(Current));
        }
    }

    private void AutoSave() => _storage.Save(Profiles);

    // === 方案管理 ===

    private void NewScheme()
    {
        var profile = new SyncProfile { Name = $"新方案 {Profiles.Count + 1}" };
        Profiles.Add(profile);
        SelectedProfileIndex = Profiles.Count - 1;
        Logger.Info($"已创建新方案: {profile.Name}");
        AutoSave();
    }

    private void DeleteScheme()
    {
        if (Current == null || Profiles.Count <= 1) return;
        var name = Current.Name;
        var idx = SelectedProfileIndex;
        Profiles.RemoveAt(idx);
        SelectedProfileIndex = Math.Max(0, idx - 1);
        Logger.Warn($"方案 '{name}' 已删除");
        AutoSave();
    }

    // === 文件浏览 ===

    private void BrowseKey()
    {
        if (Current == null) return;
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择私钥文件",
            Filter = "所有文件 (*.*)|*.*|私钥文件 (*.pem;*.key;id_*)|*.pem;*.key;id_*",
            CheckFileExists = false
        };
        if (dlg.ShowDialog() == true)
        {
            Current.KeyPath = dlg.FileName;
        }
    }

    private void BrowseDir()
    {
        if (Current == null) return;
        using var dlg = new System.Windows.Forms.FolderBrowserDialog
        {
            Description = "选择本地同步目录",
            ShowNewFolderButton = true
        };
        if (dlg.ShowDialog() == System.Windows.Forms.DialogResult.OK)
        {
            Current.LocalDir = dlg.SelectedPath;
        }
    }

    // === 连通性测试 ===

    private async void TestConnection()
    {
        if (Current == null || IsTesting) return;

        if (string.IsNullOrWhiteSpace(Current.Host))
        {
            Logger.Error("主机地址不能为空");
            return;
        }
        if (string.IsNullOrWhiteSpace(Current.User))
        {
            Logger.Error("用户名不能为空");
            return;
        }

        IsTesting = true;
        Logger.Info($"正在测试连通性 {Current.User}@{Current.Host}:{Current.Port} ...");

        try
        {
            await Task.Run(() =>
            {
                using var client = CreateSftpClient(Current);
                client.ConnectionInfo.Timeout = TimeSpan.FromSeconds(10);
                client.Connect();

                if (client.IsConnected)
                {
                    Logger.Done($"连通性测试通过：{Current.User}@{Current.Host}:{Current.Port}");
                }
                else
                {
                    Logger.Error("连接失败：未建立连接");
                }
                client.Disconnect();
            });
        }
        catch (Renci.SshNet.Common.SshAuthenticationException ex)
        {
            Logger.Error($"认证失败: {ex.Message}");
        }
        catch (Renci.SshNet.Common.SshException ex)
        {
            Logger.Error($"连接失败: {ex.Message}");
        }
        catch (Exception ex)
        {
            Logger.Error($"连接异常: {ex.Message}");
        }
        finally
        {
            IsTesting = false;
        }
    }

    /// <summary>创建 SFTP 客户端（私钥优先，密码回退）</summary>
    private static SftpClient CreateSftpClient(SyncProfile p)
    {
        if (p.Auth == AuthMode.Key && !string.IsNullOrWhiteSpace(p.KeyPath) && File.Exists(p.KeyPath))
        {
            var keyFile = new PrivateKeyFile(p.KeyPath, p.Password);
            var keyAuth = new PrivateKeyAuthenticationMethod(p.User, keyFile);
            return new SftpClient(new ConnectionInfo(p.Host, p.Port, p.User, keyAuth));
        }

        var passAuth = new PasswordAuthenticationMethod(p.User, p.Password);
        return new SftpClient(new ConnectionInfo(p.Host, p.Port, p.User, passAuth));
    }

    // === 同步控制 ===

    private async void StartSync()
    {
        if (Current == null || IsRunning) return;

        // 参数校验
        if (string.IsNullOrWhiteSpace(Current.Host))
        {
            Logger.Error("主机地址不能为空");
            return;
        }
        if (string.IsNullOrWhiteSpace(Current.LocalDir) || !Directory.Exists(Current.LocalDir))
        {
            Logger.Error("本地目录不存在或未设置");
            return;
        }
        if (string.IsNullOrWhiteSpace(Current.RemoteDir))
        {
            Logger.Error("远程目录不能为空");
            return;
        }

        IsRunning = true;
        _cts = new CancellationTokenSource();

        try
        {
            await _syncService.SyncAsync(
                Current.Host, Current.Port, Current.User,
                Current.Password, Current.KeyPath, Current.Auth,
                Current.LocalDir, Current.RemoteDir, Current.Name,
                Current.Threads, Current.DryRun,
                Current.ResumeUpload, Current.ResumeConservative, Current.IgnorePatterns,
                _cts.Token);
        }
        catch (OperationCanceledException)
        {
            // 已在服务层记录日志
        }
        catch (Exception ex)
        {
            Logger.Error($"同步失败: {ex.Message}");
        }
        finally
        {
            IsRunning = false;
            _cts?.Dispose();
            _cts = null;
        }
    }

    private void StopSync()
    {
        if (_cts == null) return;
        _cts.Cancel();
        Logger.Warn("正在取消任务...");
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    protected void OnPropertyChanged([CallerMemberName] string? prop = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(prop));

    protected bool SetField<T>(ref T field, T value, [CallerMemberName] string? prop = null)
    {
        if (Equals(field, value)) return false;
        field = value;
        OnPropertyChanged(prop);
        return true;
    }
}
