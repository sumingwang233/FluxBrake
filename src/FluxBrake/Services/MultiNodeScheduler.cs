using System.IO;
using FluxBrake.Models;

namespace FluxBrake.Services;

public sealed class MultiNodeScheduler
{
    private readonly object _lock = new();
    private readonly List<QueueItem> _sharedPool;
    private readonly List<QueueItem> _localOnlyPool = [];

    public MultiNodeScheduler(IEnumerable<QueueItem> targets)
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

    public int RemainingSharedCount
    {
        get
        {
            lock (_lock)
                return _sharedPool.Count;
        }
    }

    public int RemainingLocalOnlyCount
    {
        get
        {
            lock (_lock)
                return _localOnlyPool.Count;
        }
    }

    public int RemainingTotalCount
    {
        get
        {
            lock (_lock)
                return _sharedPool.Count + _localOnlyPool.Count;
        }
    }

    public static int ComputeSpawnCount(int desiredWorkers, int activeWorkers, int remainingWork, bool stopRequested)
    {
        if (stopRequested || desiredWorkers <= 0 || remainingWork <= 0)
            return 0;
        var cap = Math.Min(desiredWorkers, activeWorkers + remainingWork);
        return Math.Max(0, cap - activeWorkers);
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
                item = _localOnlyPool[^1];
                _localOnlyPool.RemoveAt(_localOnlyPool.Count - 1);
                return true;
            }

            if (_sharedPool.Count > 0)
            {
                item = _sharedPool[^1];
                _sharedPool.RemoveAt(_sharedPool.Count - 1);
                return true;
            }

            item = null;
            return false;
        }
    }

    public bool TryTakeForRemote(Func<QueueItem, bool> canHandle, out QueueItem? item)
    {
        lock (_lock)
        {
            for (var i = 0; i < _sharedPool.Count; i++)
            {
                var candidate = _sharedPool[i];
                if (canHandle(candidate))
                {
                    _sharedPool.RemoveAt(i);
                    item = candidate;
                    return true;
                }
            }

            item = null;
            return false;
        }
    }

    public void ReturnToShared(QueueItem item)
    {
        lock (_lock)
            InsertSorted(_sharedPool, item);
    }

    public void ReturnToLocalOnly(QueueItem item)
    {
        lock (_lock)
            InsertSorted(_localOnlyPool, item);
    }

    public int EnqueueRange(IEnumerable<QueueItem> items)
    {
        var list = items.ToList();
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

        var added = 0;
        lock (_lock)
        {
            foreach (var item in list)
            {
                if (_sharedPool.Any(x => ReferenceEquals(x, item)) ||
                    _localOnlyPool.Any(x => ReferenceEquals(x, item)))
                    continue;
                InsertSorted(_sharedPool, item);
                added++;
            }
        }
        return added;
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
