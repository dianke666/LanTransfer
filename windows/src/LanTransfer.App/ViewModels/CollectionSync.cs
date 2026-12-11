using System.Collections.ObjectModel;

namespace LanTransfer.App.ViewModels;

/// <summary>
/// 按目标顺序就地同步 ObservableCollection：只对新增、删除、换位的项发出集合变更通知，
/// 保留下来的项沿用原实例，界面上对应的元素不会重建（悬停、点击、选区等状态得以保留）。
/// </summary>
internal static class CollectionSync
{
    /// <summary>
    /// 同步完成后 <paramref name="target"/>[i] 与 <paramref name="source"/>[i] 的键一一对应，调用方随后逐项就地更新属性。
    /// 允许重复键（按出现次数匹配）。
    /// </summary>
    public static void Sync<TItem, TSource, TKey>(
        ObservableCollection<TItem> target,
        IReadOnlyList<TSource> source,
        Func<TSource, TKey> sourceKey,
        Func<TItem, TKey> itemKey,
        Func<TSource, TItem> create)
        where TKey : notnull
    {
        var cmp = EqualityComparer<TKey>.Default;
        if (source.Count == 0)
        {
            if (target.Count > 0)
            {
                target.Clear();
            }

            return;
        }

        // 快速路径：公共前缀之后只有追加或只有尾部删除（最常见：状态刷新、末尾新增）
        var prefix = 0;
        var limit = Math.Min(target.Count, source.Count);
        while (prefix < limit && cmp.Equals(itemKey(target[prefix]), sourceKey(source[prefix])))
        {
            prefix++;
        }

        if (prefix == target.Count)
        {
            for (var i = prefix; i < source.Count; i++)
            {
                target.Add(create(source[i]));
            }

            return;
        }

        if (prefix == source.Count)
        {
            for (var i = target.Count - 1; i >= prefix; i--)
            {
                target.RemoveAt(i);
            }

            return;
        }

        // 1. 删除前缀之后已不再出现的项（按键的出现次数计；前缀部分两边已一一对应，不参与计数）
        var remaining = new Dictionary<TKey, int>();
        for (var i = prefix; i < source.Count; i++)
        {
            var k = sourceKey(source[i]);
            remaining[k] = remaining.GetValueOrDefault(k) + 1;
        }

        var idx = prefix;
        while (idx < target.Count)
        {
            var k = itemKey(target[idx]);
            if (remaining.TryGetValue(k, out var n) && n > 0)
            {
                remaining[k] = n - 1;
                idx++;
            }
            else
            {
                target.RemoveAt(idx);
            }
        }

        // 2. 按目标顺序移动已有项或插入新项；此时 target 中的项都能在 source 中找到
        for (var i = prefix; i < source.Count; i++)
        {
            var key = sourceKey(source[i]);
            if (i < target.Count && cmp.Equals(itemKey(target[i]), key))
            {
                continue;
            }

            var found = -1;
            for (var j = i + 1; j < target.Count; j++)
            {
                if (cmp.Equals(itemKey(target[j]), key))
                {
                    found = j;
                    break;
                }
            }

            if (found >= 0)
            {
                target.Move(found, i);
            }
            else
            {
                target.Insert(i, create(source[i]));
            }
        }
    }
}
