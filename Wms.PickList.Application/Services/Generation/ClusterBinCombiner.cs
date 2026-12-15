using Wms.PickList.Application.Enums;

namespace Wms.PickList.Application.Services.Generation;

/// <summary>
/// The fields of an allocation line that the Bin to Cluster combiner reads.
/// Implemented by <see cref="PickListAllocationLineDraft"/>; kept separate so the combiner has no EF / domain dependency.
/// </summary>
internal interface IClusterBinLine
{
    long OrderId { get; }

    long BinId { get; }

    long SkuId { get; }

    decimal AllocatedQty { get; }

    decimal? BinSequence { get; }
}

/// <summary>
/// DEMO-4: pure rules for combining a cluster's allocation lines into PickingToCluster pick lists.
/// No database access: Step 5 loads the inputs (stock on hand) and persists the result.
/// </summary>
internal static class ClusterBinCombiner
{
    /// <summary>
    /// BC-02. <see cref="BinAllocationModeEnum.AllBin"/> returns <paramref name="lines"/> unchanged.
    /// <see cref="BinAllocationModeEnum.FullBinOnly"/> keeps a (BinId, SkuId) group only when the sum of its
    /// AllocatedQty across all orders is &gt;= that pair's StockOnHand, i.e. the combined pick empties the bin.
    /// A pair with no StockOnHand entry cannot be proven full and is dropped.
    /// </summary>
    public static IReadOnlyList<T> FilterFullBins<T>(
        IReadOnlyList<T> lines,
        BinAllocationModeEnum mode,
        IReadOnlyDictionary<(long BinId, long SkuId), decimal> stockOnHand)
        where T : class, IClusterBinLine
    {
        if (mode == BinAllocationModeEnum.AllBin)
            return lines;

        var fullPairs = lines
            .GroupBy(l => (l.BinId, l.SkuId))
            .Where(g => stockOnHand.TryGetValue(g.Key, out var onHand)
                        && g.Sum(l => l.AllocatedQty) >= onHand)
            .Select(g => g.Key)
            .ToHashSet();

        return lines.Where(l => fullPairs.Contains((l.BinId, l.SkuId))).ToList();
    }

    /// <summary>
    /// Orders that own at least one line of <paramref name="allLines"/> that is not in <paramref name="keptLines"/>
    /// (compared by reference), i.e. orders the filter left only partly covered.
    /// </summary>
    public static HashSet<long> OrdersWithExcludedLines<T>(IReadOnlyList<T> allLines, IReadOnlyList<T> keptLines)
        where T : class, IClusterBinLine
    {
        var kept = new HashSet<T>(keptLines, ReferenceEqualityComparer.Instance);
        return allLines.Where(l => !kept.Contains(l)).Select(l => l.OrderId).ToHashSet();
    }

    /// <summary>
    /// Sorts lines by bin (sequence, then id), then SKU, then order, so one bin+SKU is picked once for all orders.
    /// </summary>
    public static IReadOnlyList<T> SortByBin<T>(IEnumerable<T> lines)
        where T : class, IClusterBinLine =>
        lines
            .OrderBy(l => l.BinSequence ?? decimal.MaxValue)
            .ThenBy(l => l.BinId)
            .ThenBy(l => l.SkuId)
            .ThenBy(l => l.OrderId)
            .ToList();

    /// <summary>
    /// CF-02. Splits lines into chunks of at most <paramref name="clusterCapacity"/> distinct orders each.
    /// Orders are taken in first-appearance order and an order's lines never span two chunks; line order inside a
    /// chunk is preserved. <paramref name="clusterCapacity"/> &lt;= 0 means no cap (one chunk).
    /// </summary>
    public static IReadOnlyList<IReadOnlyList<T>> ChunkByOrderCapacity<T>(IReadOnlyList<T> lines, int clusterCapacity)
        where T : class, IClusterBinLine
    {
        if (lines.Count == 0)
            return [];

        if (clusterCapacity <= 0)
            return [lines.ToList()];

        var chunkByOrder = new Dictionary<long, int>();
        foreach (var line in lines)
        {
            if (!chunkByOrder.ContainsKey(line.OrderId))
                chunkByOrder[line.OrderId] = chunkByOrder.Count / clusterCapacity;
        }

        return lines
            .GroupBy(l => chunkByOrder[l.OrderId])
            .OrderBy(g => g.Key)
            .Select(g => (IReadOnlyList<T>)g.ToList())
            .ToList();
    }
}
