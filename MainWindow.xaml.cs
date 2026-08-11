using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using SFTPQuickSync.ViewModels;

namespace SFTPQuickSync;

/// <summary>
/// 主窗口代码后台：窗口控制、PasswordBox 桥接、弹窗调度、日志自动滚动。
/// </summary>
public partial class MainWindow : Window
{
    private MainViewModel _vm;
    private bool _pwdUpdating;

    public MainWindow()
    {
        InitializeComponent();
        _vm = new MainViewModel();
        DataContext = _vm;

        // 监听 Current 变化以同步 PasswordBox
        _vm.PropertyChanged += Vm_PropertyChanged;

        // 初次加载密码
        SyncPasswordFromCurrent();

        // 日志集合变化时自动滚动到底部
        _vm.Logger.Entries.CollectionChanged += (s, e) =>
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                var scrollViewer = FindScrollViewer(LogList);
                if (scrollViewer != null)
                {
                    scrollViewer.ScrollToBottom();
                }
            }));
        };

        // 窗口关闭时强制刷新配置文件（确保防抖队列里的内容一定落盘）
        Closing += (s, e) => _vm.Storage.Flush();
    }

    /// <summary>ViewModel 属性变化时同步 PasswordBox</summary>
    private void Vm_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.Current))
        {
            SyncPasswordFromCurrent();
        }
    }

    /// <summary>从 Current 同步密码到 PasswordBox</summary>
    private void SyncPasswordFromCurrent()
    {
        if (_vm.Current != null)
        {
            _pwdUpdating = true;
            PwdBox.Password = _vm.Current.Password;
            _pwdUpdating = false;
        }
    }

    /// <summary>PasswordBox 变化时回写到 Current</summary>
    private void PwdBox_PasswordChanged(object sender, RoutedEventArgs e)
    {
        if (!_pwdUpdating && _vm.Current != null)
        {
            _vm.Current.Password = PwdBox.Password;
        }
    }

    // === 窗口控制 ===

    private void TitleBar_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 1)
        {
            DragMove();
        }
    }

    private void BtnMinimize_Click(object sender, RoutedEventArgs e)
    {
        WindowState = WindowState.Minimized;
    }

    private void BtnMaximize_Click(object sender, RoutedEventArgs e)
    {
        WindowState = WindowState == WindowState.Maximized
            ? WindowState.Normal
            : WindowState.Maximized;
    }

    private void BtnClose_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }

    // === 辅助方法 ===

    /// <summary>查找 ItemsControl 内的 ScrollViewer</summary>
    private System.Windows.Controls.ScrollViewer? FindScrollViewer(DependencyObject parent)
    {
        for (int i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(parent, i);
            if (child is System.Windows.Controls.ScrollViewer sv)
                return sv;
            var result = FindScrollViewer(child);
            if (result != null) return result;
        }
        return null;
    }
}
