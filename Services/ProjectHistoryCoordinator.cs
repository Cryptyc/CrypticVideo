namespace CrypticVideo.Services;

/// <summary>The common ordering and retention contract. Payload validation
/// and replay remain owned by each history domain.</summary>
internal interface IProjectHistory
{
    long EstimatedBytes { get; }
    long Order(bool redo);
    long OldestOrder(bool redo);
    long TakeEviction(bool redo);
    void DiscardBeyond(bool redo, long order);
    void EvictOldest(bool redo);
    void ClearRedo();
}

internal static class ProjectHistoryCoordinator
{
    internal static (string? Id, THistory? History, long Order) Next<THistory>(
        IEnumerable<(string? Id, THistory History)> histories, bool redo)
        where THistory : class, IProjectHistory
    {
        (string? Id, THistory? History, long Order) best = (null, null, 0);
        foreach (var item in histories)
        {
            var order = item.History.Order(redo);
            if (EditHistoryOrder.Prefer(order, best.Order, redo))
                best = (item.Id, item.History, order);
        }
        return best;
    }

    internal static void ClearRedo(IEnumerable<IProjectHistory> histories)
    {
        foreach (var history in histories) history.ClearRedo();
    }

    internal static void Trim(IReadOnlyList<IProjectHistory> histories, long budget)
    {
        foreach (var redo in new[] { false, true })
        {
            long boundary = 0;
            foreach (var history in histories)
            {
                var order = history.TakeEviction(redo);
                if (EditHistoryOrder.Prefer(order, boundary, redo)) boundary = order;
            }
            if (boundary == 0) continue;
            foreach (var history in histories) history.DiscardBeyond(redo, boundary);
        }

        while (histories.Sum(h => h.EstimatedBytes) > budget)
        {
            var redo = !histories.Any(h => h.Order(false) > 0);
            IProjectHistory? target = null;
            long order = 0;
            foreach (var history in histories)
            {
                var candidate = history.OldestOrder(redo);
                if (candidate > 0 && (order == 0 || (redo ? candidate > order : candidate < order)))
                { order = candidate; target = history; }
            }
            if (target is null) break;
            target.EvictOldest(redo);
        }
    }
}
