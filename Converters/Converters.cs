using System.Collections.Concurrent;
using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using SFTPQuickSync.Models;
using SFTPQuickSync.Services;
using MediaColor = System.Windows.Media.Color;
using MediaBrushes = System.Windows.Media.Brushes;
using WpfBinding = System.Windows.Data.Binding;

namespace SFTPQuickSync.Converters;

/// <summary>
/// L1 优化：所有值转换器的 Brush 统一走 Frozen 静态缓存（进程生命周期内只分配一次，且可跨线程安全读）。
/// 日志 10000 条场景下，原本会 new 上万次 SolidColorBrush → 现在 0 GC 压力。
/// </summary>
internal static class BrushCache
{
    private static readonly ConcurrentDictionary<int, SolidColorBrush> _rgb = new();

    /// <summary>拿一个 Frozen 的 SolidColorBrush（rgb 三元组唯一键）</summary>
    public static SolidColorBrush Get(byte r, byte g, byte b)
    {
        int key = (r << 16) | (g << 8) | b;
        if (_rgb.TryGetValue(key, out var found)) return found;

        var br = new SolidColorBrush(MediaColor.FromRgb(r, g, b));
        if (br.CanFreeze) br.Freeze();
        return _rgb.GetOrAdd(key, br);
    }
}

/// <summary>日志等级 → 前景色</summary>
public class LogLevelToBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is LogLevel level)
        {
            return level switch
            {
                LogLevel.Info   => BrushCache.Get(0x60, 0xa5, 0xfa),
                LogLevel.Upload => BrushCache.Get(0xc0, 0x84, 0xfc),
                LogLevel.Done   => BrushCache.Get(0x10, 0xb9, 0x81),
                LogLevel.Warn   => BrushCache.Get(0xf5, 0x9e, 0x0b),
                LogLevel.Error  => BrushCache.Get(0xef, 0x44, 0x44),
                LogLevel.Skip   => BrushCache.Get(0x8b, 0x90, 0xa0),
                _               => MediaBrushes.Gray
            };
        }
        return MediaBrushes.Gray;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotImplementedException();
}

/// <summary>Bool → Visibility（true=Visible, false=Collapsed）</summary>
public class BoolToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is bool b && b ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => value is Visibility v && v == Visibility.Visible;
}

/// <summary>Bool → Visibility（反向：true=Collapsed, false=Visible）</summary>
public class InverseBoolToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is bool b && b ? Visibility.Collapsed : Visibility.Visible;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => value is Visibility v && v != Visibility.Visible;
}

/// <summary>认证方式 → 可见性（参数 "password" 或 "key"）</summary>
public class AuthModeToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is AuthMode mode && parameter is string modeStr)
        {
            var wantKey = modeStr.Equals("key", StringComparison.OrdinalIgnoreCase);
            var isKey = mode == AuthMode.Key;
            return wantKey == isKey ? Visibility.Visible : Visibility.Collapsed;
        }
        return Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotImplementedException();
}

/// <summary>Bool → Brush（状态点脉冲颜色：running=紫色，idle=灰）</summary>
public class BoolToBrushConverter : IValueConverter
{
    private static readonly SolidColorBrush Running = BrushCache.Get(0x6d, 0x5e, 0xf8);
    private static readonly SolidColorBrush Idle    = BrushCache.Get(0x8b, 0x90, 0xa0);

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is bool b && b ? Running : Idle;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotImplementedException();
}

/// <summary>Bool → Brush（按钮/文字 running=橙色, idle=紫色）</summary>
public class RunningToBrushConverter : IValueConverter
{
    private static readonly SolidColorBrush Running = BrushCache.Get(0xf5, 0x9e, 0x0b);
    private static readonly SolidColorBrush Idle    = BrushCache.Get(0x6d, 0x5e, 0xf8);

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is bool b && b ? Running : Idle;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotImplementedException();
}

/// <summary>整数 → 字符串（线程数显示）</summary>
public class IntToStringConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value?.ToString() ?? "0";

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => int.TryParse(value as string, out var result) ? result : 4;
}

/// <summary>计数 → "N 条" 格式</summary>
public class LogCountConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is int count ? $"{count} 条" : "0 条";

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotImplementedException();
}

/// <summary>枚举 → 是否选中（单选按钮 IsChecked 绑定）</summary>
public class EnumToBoolConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value?.Equals(parameter) ?? false;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => value is bool b && b ? parameter : WpfBinding.DoNothing;
}

/// <summary>Bool → 任意文本（为真显示 parameter 文本，否则空）</summary>
public class BoolToTextConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is bool b && b ? parameter?.ToString() ?? "" : "";

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotImplementedException();
}
