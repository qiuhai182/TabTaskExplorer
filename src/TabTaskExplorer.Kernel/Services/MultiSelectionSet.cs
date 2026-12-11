using System;
using System.Collections.Generic;

namespace TabTaskExplorer.Kernel.Services;

/// <summary>
/// 与具体界面无关的多选集合：支持 Ctrl 加选、Shift 区间选择和刷新后清理不可见项。
/// 调用方提供当前可见行的稳定键（进程建议使用 PID+启动时间，服务使用服务名，连接使用五元组），
/// 桌面与网页只需把各自的修饰键状态传入，选择规则保持一致。
/// </summary>
/// <typeparam name="T">稳定行键类型。</typeparam>
public sealed class MultiSelectionSet<T> where T : notnull
{
    /// <summary>当前选中的键。</summary>
    private readonly HashSet<T> selected = new HashSet<T>();

    /// <summary>最近一次普通单击的锚点；Shift 区间从这里开始。</summary>
    private T? anchor;

    /// <summary>获取当前选中键的快照。</summary>
    /// <returns>选中键数组。</returns>
    public T[] GetSelected()
    {
        T[] result = new T[this.selected.Count];
        this.selected.CopyTo(result);
        return result;
    }

    /// <summary>当前选中数量。</summary>
    public int Count
    {
        get { return this.selected.Count; }
    }

    /// <summary>判断指定键是否选中。</summary>
    /// <param name="key">行键。</param>
    /// <returns>选中为 true。</returns>
    public bool Contains(T key)
    {
        return this.selected.Contains(key);
    }

    /// <summary>加入一个键，不改变当前锚点。</summary>
    /// <param name="key">行键。</param>
    public void Add(T key)
    {
        this.selected.Add(key);
    }

    /// <summary>移除一个键。</summary>
    /// <param name="key">行键。</param>
    public void Remove(T key)
    {
        this.selected.Remove(key);
    }

    /// <summary>清空选择与锚点。</summary>
    public void Clear()
    {
        this.selected.Clear();
        this.anchor = default(T);
    }

    /// <summary>普通单击：只选中该行；Ctrl 单击切换该行；Shift 单击选择锚点到目标的区间。</summary>
    /// <param name="visibleKeys">当前可见行（已应用搜索、筛选与折叠）。</param>
    /// <param name="targetIndex">目标行下标。</param>
    /// <param name="additive">是否按住 Ctrl。</param>
    /// <param name="range">是否按住 Shift。</param>
    public void Click(IList<T> visibleKeys, int targetIndex, bool additive, bool range)
    {
        if (visibleKeys == null || targetIndex < 0 || targetIndex >= visibleKeys.Count)
        {
            return;
        }
        T target = visibleKeys[targetIndex];
        if (range && this.anchor != null)
        {
            int anchorIndex = -1;
            for (int index = 0; index < visibleKeys.Count; index++)
            {
                if (EqualityComparer<T>.Default.Equals(visibleKeys[index], this.anchor))
                {
                    anchorIndex = index;
                    break;
                }
            }
            if (anchorIndex >= 0)
            {
                if (!additive)
                {
                    this.selected.Clear();
                }
                int start = Math.Min(anchorIndex, targetIndex);
                int end = Math.Max(anchorIndex, targetIndex);
                for (int index = start; index <= end; index++)
                {
                    this.selected.Add(visibleKeys[index]);
                }
                return;
            }
        }
        if (additive)
        {
            if (!this.selected.Remove(target))
            {
                this.selected.Add(target);
            }
        }
        else
        {
            this.selected.Clear();
            this.selected.Add(target);
        }
        this.anchor = target;
    }

    /// <summary>Ctrl+A 选择当前可见的全部行。</summary>
    /// <param name="visibleKeys">可见行键。</param>
    public void SelectAll(IEnumerable<T> visibleKeys)
    {
        if (visibleKeys == null)
        {
            return;
        }
        foreach (T key in visibleKeys)
        {
            this.selected.Add(key);
            if (this.anchor == null)
            {
                this.anchor = key;
            }
        }
    }

    /// <summary>刷新、搜索或折叠后移除已不可见的选择，避免批量操作作用于用户看不到的条目。</summary>
    /// <param name="visibleKeys">当前可见行键。</param>
    public void PruneToVisible(ISet<T> visibleKeys)
    {
        if (visibleKeys == null)
        {
            this.selected.Clear();
            return;
        }
        this.selected.RemoveWhere(delegate(T key) { return !visibleKeys.Contains(key); });
        if (this.anchor != null && !visibleKeys.Contains(this.anchor))
        {
            this.anchor = default(T);
        }
    }
}
