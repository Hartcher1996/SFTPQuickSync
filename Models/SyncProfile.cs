using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;

namespace SFTPQuickSync.Models;

/// <summary>
/// 认证方式枚举
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum AuthMode
{
    Password,
    Key
}

/// <summary>
/// 单套 SFTP 同步方案配置（对应原型工具栏下拉中的每条方案）。
/// 实现 INotifyPropertyChanged 以支持 WPF 双向绑定。
/// </summary>
public class SyncProfile : INotifyPropertyChanged
{
    private string _name = "新方案";
    private string _host = "";
    private int _port = 22;
    private string _user = "";
    private AuthMode _auth = AuthMode.Password;
    private string _password = "";
    private string _keyPath = "";
    private string _localDir = "";
    private string _remoteDir = "";
    private int _threads = 4;
    private bool _dryRun = false;
    private bool _resumeUpload = false;
    private bool _resumeConservative = true;
    private string _ignorePatterns = "";

    /// <summary>方案名称</summary>
    public string Name { get => _name; set => SetField(ref _name, value); }

    /// <summary>主机 IP</summary>
    public string Host { get => _host; set => SetField(ref _host, value); }

    /// <summary>SSH 端口</summary>
    public int Port { get => _port; set => SetField(ref _port, value); }

    /// <summary>登录用户名</summary>
    public string User { get => _user; set => SetField(ref _user, value); }

    /// <summary>认证方式</summary>
    public AuthMode Auth { get => _auth; set => SetField(ref _auth, value); }

    /// <summary>密码（密码认证时使用）</summary>
    public string Password { get => _password; set => SetField(ref _password, value); }

    /// <summary>私钥文件路径（私钥认证时使用）</summary>
    public string KeyPath { get => _keyPath; set => SetField(ref _keyPath, value); }

    /// <summary>本地同步目录</summary>
    public string LocalDir { get => _localDir; set => SetField(ref _localDir, value); }

    /// <summary>远程目标目录</summary>
    public string RemoteDir { get => _remoteDir; set => SetField(ref _remoteDir, value); }

    /// <summary>并发线程数（1-32）</summary>
    public int Threads { get => _threads; set => SetField(ref _threads, Math.Clamp(value, 1, 32)); }

    /// <summary>DryRun 仅预览不上传</summary>
    public bool DryRun { get => _dryRun; set => SetField(ref _dryRun, value); }

    /// <summary>
    /// 断点续传：远端已存在部分内容时，从远端文件大小偏移继续追加写入。
    /// 仅对未禁用 OverwriteRemote 的覆盖场景生效，且远端大小 &lt; 本地大小。
    /// </summary>
    public bool ResumeUpload { get => _resumeUpload; set => SetField(ref _resumeUpload, value); }

    /// <summary>
    /// 续传保守模式（默认开）：续传前比对本地/远端远端位置前后 4KB 的 SHA256 指纹。
    /// 若不匹配则判定远端中间有损坏，退化为从头全量重传。
    /// </summary>
    public bool ResumeConservative { get => _resumeConservative; set => SetField(ref _resumeConservative, value); }

    /// <summary>
    /// 自定义忽略规则（每行一条，支持 glob 通配符）。
    /// 例如：*.log / tmp/ / .git / *.tmp / node_modules/
    /// </summary>
    public string IgnorePatterns { get => _ignorePatterns; set => SetField(ref _ignorePatterns, value); }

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

    /// <summary>创建深拷贝</summary>
    public SyncProfile Clone() => new()
    {
        Name = Name,
        Host = Host,
        Port = Port,
        User = User,
        Auth = Auth,
        Password = Password,
        KeyPath = KeyPath,
        LocalDir = LocalDir,
        RemoteDir = RemoteDir,
        Threads = Threads,
        DryRun = DryRun,
        ResumeUpload = ResumeUpload,
        ResumeConservative = ResumeConservative,
        IgnorePatterns = IgnorePatterns
    };
}
