using System.IO;
using FluxBrake.Models;

namespace FluxBrake.Services;

public sealed class DualParallelScheduler
{
    private readonly object _lock = new();
    private readonly List<QueueItem> _sharedPool;
    private readonly List<QueueItem> _localOnlyPool = [];

    public DualParallelScheduler(IEnumerable<QueueItem> targets)
    {
        var list = targets.ToList();
        foreach (var item in list)
        {
            if (item.InputBytes <= 0 && !string.IsNullOrWhiteSpace(item.SourcePath))
            {
                try
                {
                    if (File.Exists(item.SourcePath))
                        item.InputBytes = new FileInfo(item.SourcePath).Length;
                }
                catch { }
            }
        }

        _sharedPool = list
            .OrderBy(SizeKey)
            .ThenBy(it => it.QueueOrder)
            .ToList();
    }

    public bool IsEmpty
    {
        get
        {
            lock (_lock)
                return _sharedPool.Count == 0 && _localOnlyPool.Count == 0;
        }
    }

    public bool TryTakeForLocal(out QueueItem? item)
    {
        lock (_lock)
        {
            if (_localOnlyPool.Count > 0 && _sharedPool.Count > 0)
            {
                var localTop = _localOnlyPool[^1];
                var sharedTop = _sharedPool[^1];
                if (Compare(localTop, sharedTop) >= 0)
                {
                    item = localTop;
                    _localOnlyPool.RemoveAt(_localOnlyPool.Count - 1);
                }
                else
                {
                    item = sharedTop;
                    _sharedPool.RemoveAt(_sharedPool.Count - 1);
                }
                return true;
            }

            if (_localOnlyPool.Count > 0)
            {
                var idx = _localOnlyPool.Count - 1;
                item = _localOnlyPool[idx];
                _localOnlyPool.RemoveAt(idx);
                return true;
            }

            if (_sharedPool.Count > 0)
            {
                var idx = _sharedPool.Count - 1;
                item = _sharedPool[idx];
                _sharedPool.RemoveAt(idx);
                return true;
            }

            item = null;
            return false;
        }
    }

    public bool TryTakeForMac(Func<QueueItem, bool> canMacHandle, out QueueItem? item)
    {
        lock (_lock)
        {
            var i = 0;
            while (i < _sharedPool.Count)
            {
                var candidate = _sharedPool[i];
                if (canMacHandle(candidate))
                {
                    _sharedPool.RemoveAt(i);
                    item = candidate;
                    return true;
                }

                _sharedPool.RemoveAt(i);
                InsertSorted(_localOnlyPool, candidate);
            }

            item = null;
            return false;
        }
    }

    public void ReturnToLocalOnly(QueueItem item)
    {
        lock (_lock)
            InsertSorted(_localOnlyPool, item);
    }

    private static long SizeKey(QueueItem it)
        => it.InputBytes > 0 ? it.InputBytes : long.MaxValue;

    private static int Compare(QueueItem a, QueueItem b)
    {
        var cmp = SizeKey(a).CompareTo(SizeKey(b));
        return cmp != 0 ? cmp : a.QueueOrder.CompareTo(b.QueueOrder);
    }

    private static void InsertSorted(List<QueueItem> pool, QueueItem item)
    {
        var idx = pool.FindIndex(existing => Compare(item, existing) < 0);
        if (idx < 0)
            pool.Add(item);
        else
            pool.Insert(idx, item);
    }
}
