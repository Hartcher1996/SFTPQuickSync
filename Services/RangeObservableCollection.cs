using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;

namespace SFTPQuickSync.Services;

/// <summary>
/// 带批量通知的 ObservableCollection：
///   · AddRange / ReplaceRange 只触发一次 Reset 级别的通知，UI 只重绘一次
///   · 严格留给 UI 线程调用（后台线程产出 List，UI 线程一次性 Apply）
///   · 支持滚动窗口容量上限，超量时从头丢弃
/// </summary>
public class RangeObservableCollection<T> : ObservableCollection<T>
{
    private int _capacity = int.MaxValue;

    /// <summary>最大容量；超过时从头 Trim（0 或负表示不限制）</summary>
    public int Capacity
    {
        get => _capacity;
        set
        {
            if (value <= 0) value = int.MaxValue;
            _capacity = value;
            if (Count > _capacity)
            {
                TrimHead(Count - _capacity);
            }
        }
    }

    public RangeObservableCollection() { }
    public RangeObservableCollection(int capacity) { _capacity = capacity > 0 ? capacity : int.MaxValue; }
    public RangeObservableCollection(IEnumerable<T> items) : base(items) { }

    /// <summary>
    /// 批量追加；超容量时先 Trim 头。仅发一次 Reset + Count 属性通知。
    /// </summary>
    public void AddRange(IEnumerable<T> items)
    {
        var list = items as IList<T> ?? items.ToList();
        if (list.Count == 0) return;

        CheckReentrancy();

        // 1) 先加入 Items（不触发细粒度通知）
        foreach (var item in list) Items.Add(item);

        // 2) 超容量时从头删
        if (Count > _capacity)
        {
            TrimHead(Count - _capacity);
        }

        // 3) 一次 Reset 通知
        OnCountChanged();
        OnIndexerChanged();
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }

    /// <summary>一次性替换全部内容（Clear + AddRange，只发一次通知）</summary>
    public void ReplaceRange(IEnumerable<T> items)
    {
        var list = items as IList<T> ?? items.ToList();
        CheckReentrancy();
        Items.Clear();
        foreach (var item in list) Items.Add(item);
        if (Count > _capacity) TrimHead(Count - _capacity);
        OnCountChanged();
        OnIndexerChanged();
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }

    private void TrimHead(int count)
    {
        if (count <= 0) return;
        if (count >= Count) { Items.Clear(); return; }
        for (int i = 0; i < count; i++) Items.RemoveAt(0);
    }

    private void OnCountChanged()
        => OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));

    private void OnIndexerChanged()
        => OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
}
