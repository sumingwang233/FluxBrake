using System.Collections.ObjectModel;
using FluxBrake.Models;

namespace FluxBrake.Services;

public static class QueueOrderingService
{
    public static int GetPriorityBucket(QueueItemState state) => state switch
    {
        QueueItemState.Failed => 0,
        QueueItemState.EncodingHw or
        QueueItemState.EncodingSw or
        QueueItemState.EncodingMac or
        QueueItemState.Probing or
        QueueItemState.Paused => 1,
        _ => 2
    };

    public static int CompareItems(QueueItem a, QueueItem b)
    {
        var bucketCmp = GetPriorityBucket(a.State).CompareTo(GetPriorityBucket(b.State));
        if (bucketCmp != 0)
            return bucketCmp;
        return a.QueueOrder.CompareTo(b.QueueOrder);
    }

    public static void MoveToSortedPosition(ObservableCollection<QueueItem> queue, QueueItem item)
    {
        var oldIdx = queue.IndexOf(item);
        if (oldIdx < 0)
            return;

        var targetIdx = 0;
        for (var i = 0; i < queue.Count; i++)
        {
            var other = queue[i];
            if (ReferenceEquals(other, item))
                continue;
            if (CompareItems(other, item) < 0)
                targetIdx++;
        }

        if (oldIdx != targetIdx)
            queue.Move(oldIdx, targetIdx);
    }

    public static void SortInPlace(ObservableCollection<QueueItem> queue)
    {
        var sorted = queue.OrderBy(i => GetPriorityBucket(i.State)).ThenBy(i => i.QueueOrder).ToList();
        for (var targetIdx = 0; targetIdx < sorted.Count; targetIdx++)
        {
            var currentIdx = queue.IndexOf(sorted[targetIdx]);
            if (currentIdx >= 0 && currentIdx != targetIdx)
                queue.Move(currentIdx, targetIdx);
        }
    }
}
