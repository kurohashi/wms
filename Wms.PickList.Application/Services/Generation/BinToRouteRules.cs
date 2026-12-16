namespace Wms.PickList.Application.Services.Generation;

/// <summary>
/// DEMO-6: the fields of an allocation line that the Bin to Route rules read. Step 5 adapts each
/// PickListAllocationLineDraft to it, so the rules have no EF / domain dependency.
/// There is deliberately no weight or capacity member: Bin to Route ignores weight capacity (BR-02).
/// </summary>
internal interface IBinToRouteLine
{
    long OrderId { get; }

    long SkuId { get; }

    bool IsBulkPick { get; }

    /// <summary>Storage type of the From bin (Chiller/Freezer). Set means the line comes from a frozen bin.</summary>
    Guid? StorageTypeId { get; }

    /// <summary>The order's active route (Step 3), null when the order has none.</summary>
    int? RouteId { get; }

    /// <summary>The zone of the From bin, null when unknown.</summary>
    long? ZoneId { get; }
}

/// <summary>DEMO-6 (BR-02): one Bin to Route pick list = one route and zone combination.</summary>
internal sealed record BinToRouteGroup<T>(int RouteId, long? ZoneId, IReadOnlyList<T> Lines)
    where T : IBinToRouteLine;

/// <summary>DEMO-6 (BR-04): one frozen Bin to FrzCluster pick list = one zone, all of it into that zone's frozen bin.</summary>
internal sealed record FrozenClusterGroup<T>(long ZoneId, long FrozenClusterBinId, IReadOnlyList<T> Lines)
    where T : IBinToRouteLine;

/// <summary>DEMO-6: how the remaining lines of a Bin to Route run are split into pick lists.</summary>
/// <param name="RouteGroups">Bin to Route pick lists, one per (RouteId, ZoneId), in first-seen order.</param>
/// <param name="FrozenGroups">Frozen Bin to FrzCluster pick lists, one per zone, in first-seen order.</param>
/// <param name="Unrouted">Lines of orders with no route that are not frozen-cluster picked. They get no pick list.</param>
internal sealed record BinToRoutePartition<T>(
    IReadOnlyList<BinToRouteGroup<T>> RouteGroups,
    IReadOnlyList<FrozenClusterGroup<T>> FrozenGroups,
    IReadOnlyList<T> Unrouted)
    where T : IBinToRouteLine;

/// <summary>DEMO-6: a warehouse bin considered as a zone's frozen cluster bin (FrzCluster).</summary>
internal readonly record struct FrozenClusterBinCandidate(
    long ZoneId,
    long BinId,
    string? Code,
    bool IsClusterBased,
    bool HasStorageType);

/// <summary>
/// DEMO-6: pure rules of Combine Bin Allocation 5.3, Bin to Route and frozen Bin to FrzCluster picklists.
/// </summary>
internal static class BinToRouteRules
{
    /// <summary>
    /// SKUs that count as frozen: any of their lines comes from a bin with a storage type set
    /// (the same per-SKU meaning as CombineBinAllocationPlanner.IsFrozenOrFresh).
    /// </summary>
    public static HashSet<long> FrozenSkuIds<T>(IEnumerable<T> lines)
        where T : IBinToRouteLine =>
        lines.Where(l => l.StorageTypeId.HasValue).Select(l => l.SkuId).ToHashSet();

    /// <summary>
    /// BR-03 / AC-26: a line goes to Bin to Cluster only when its SKU is Bulk = 1 and not frozen.
    /// Frozen SKUs are picked by the Bin to Route run instead.
    /// </summary>
    public static bool IsEligibleForBinToCluster(IBinToRouteLine line, IReadOnlySet<long> frozenSkuIds) =>
        line.IsBulkPick && !frozenSkuIds.Contains(line.SkuId);

    /// <summary>
    /// Splits the remaining lines of a Bin to Route run:
    /// <list type="bullet">
    /// <item>Frozen lines (see <see cref="FrozenSkuIds"/>) whose zone has a frozen cluster bin in
    /// <paramref name="frozenClusterBinByZone"/> go to one frozen group per zone (BR-04 / AC-27).</item>
    /// <item>Every other line of a routed order goes to one route group per (RouteId, ZoneId), whatever its weight
    /// or number of SKUs (BR-02). Frozen lines of a zone with no frozen cluster bin land here too (BR-03 / AC-26).</item>
    /// <item>Lines with no route are returned as <see cref="BinToRoutePartition{T}.Unrouted"/>.</item>
    /// </list>
    /// Pass an empty map when frozen cluster picking is off.
    /// </summary>
    public static BinToRoutePartition<T> Partition<T>(
        IReadOnlyList<T> lines,
        IReadOnlyDictionary<long, long> frozenClusterBinByZone)
        where T : IBinToRouteLine
    {
        var frozenSkuIds = FrozenSkuIds(lines);

        var routeGroups = new List<(int RouteId, long? ZoneId, List<T> Lines)>();
        var frozenGroups = new List<(long ZoneId, long BinId, List<T> Lines)>();
        var unrouted = new List<T>();

        foreach (var line in lines)
        {
            if (frozenSkuIds.Contains(line.SkuId)
                && line.ZoneId is { } zoneId
                && frozenClusterBinByZone.TryGetValue(zoneId, out var frozenBinId))
            {
                var frozenIndex = frozenGroups.FindIndex(g => g.ZoneId == zoneId);
                if (frozenIndex < 0)
                    frozenGroups.Add((zoneId, frozenBinId, new List<T> { line }));
                else
                    frozenGroups[frozenIndex].Lines.Add(line);
                continue;
            }

            if (line.RouteId is not { } routeId)
            {
                unrouted.Add(line);
                continue;
            }

            var routeIndex = routeGroups.FindIndex(g => g.RouteId == routeId && g.ZoneId == line.ZoneId);
            if (routeIndex < 0)
                routeGroups.Add((routeId, line.ZoneId, new List<T> { line }));
            else
                routeGroups[routeIndex].Lines.Add(line);
        }

        return new BinToRoutePartition<T>(
            routeGroups.Select(g => new BinToRouteGroup<T>(g.RouteId, g.ZoneId, g.Lines)).ToList(),
            frozenGroups.Select(g => new FrozenClusterGroup<T>(g.ZoneId, g.BinId, g.Lines)).ToList(),
            unrouted);
    }

    /// <summary>
    /// The frozen cluster bin (FrzCluster) of each zone. The schema has no zone→FrzCluster mapping, so by
    /// convention it is a bin in that zone with IsClusterBased and a storage type set, lowest Bin.Code first
    /// (ties by bin id). A zone without such a bin is absent, so its frozen lines fall back to Bin to Route.
    /// </summary>
    public static IReadOnlyDictionary<long, long> FrozenClusterBinByZone(IEnumerable<FrozenClusterBinCandidate> bins) =>
        bins.Where(b => b.IsClusterBased && b.HasStorageType)
            .GroupBy(b => b.ZoneId)
            .ToDictionary(
                g => g.Key,
                g => g.OrderBy(b => b.Code ?? string.Empty, StringComparer.OrdinalIgnoreCase)
                      .ThenBy(b => b.BinId)
                      .First()
                      .BinId);
}
