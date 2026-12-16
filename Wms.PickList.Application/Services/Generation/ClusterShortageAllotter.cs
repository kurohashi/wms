using System.Collections;

namespace Wms.PickList.Application.Services.Generation;

/// <summary>
/// DEMO-5 (CR-05): one route order item's demand on a cluster bin's stock of one SKU.
/// <paramref name="Priority"/> is ascending-urgent (1 is served before 5).
/// </summary>
public sealed record RouteOrderDemand(
    long OrderId,
    long OrderItemId,
    long SkuId,
    int Priority,
    DateTime OrderDate,
    decimal Quantity);

/// <summary>DEMO-5: the quantity one order item receives from the cluster bin.</summary>
public sealed record ClusterAllotment(long OrderId, long OrderItemId, long SkuId, decimal AllottedQuantity);

/// <summary>DEMO-5: the quantity one order item could not receive because the cluster bin ran out.</summary>
public sealed record ClusterShortfall(long OrderId, long OrderItemId, long SkuId, decimal ShortQuantity);

/// <summary>
/// DEMO-5: the result of <see cref="ClusterShortageAllotter.Allot"/>. Enumerating it yields
/// <see cref="Allotments"/> (one per demand, in allotment order), so it can be read as a plain list of allotments.
/// </summary>
public sealed record ClusterAllotmentResult(
    IReadOnlyList<ClusterAllotment> Allotments,
    IReadOnlyList<ClusterShortfall> Shortfalls) : IEnumerable<ClusterAllotment>
{
    public IEnumerator<ClusterAllotment> GetEnumerator() => Allotments.GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}

/// <summary>
/// DEMO-5 Cluster to Route (CR-05 / AC-25): when the stock in a cluster bin is less than the total quantity its
/// route orders need, it is allotted in a deterministic waterfall: order priority ascending, then order creation
/// time (earliest first), then OrderId and OrderItemId ascending as tie-breakers. Each demand gets
/// <c>Math.Min(demand.Quantity, remaining)</c> until the stock runs out; whatever is not met is a shortfall.
/// Pure: no EF, no DI, so it is unit tested in isolation.
/// </summary>
public static class ClusterShortageAllotter
{
    /// <summary>The order in which demands are served.</summary>
    public static IReadOnlyList<RouteOrderDemand> OrderForAllotment(IEnumerable<RouteOrderDemand> demands)
    {
        ArgumentNullException.ThrowIfNull(demands);
        return demands
            .OrderBy(d => d.Priority)
            .ThenBy(d => d.OrderDate)
            .ThenBy(d => d.OrderId)
            .ThenBy(d => d.OrderItemId)
            .ToList();
    }

    /// <summary>
    /// Allots <paramref name="availableQty"/> of one SKU across <paramref name="demands"/>.
    /// Every demand appears once in <see cref="ClusterAllotmentResult.Allotments"/> (zero when nothing is left), in
    /// allotment order. Demands left short appear in <see cref="ClusterAllotmentResult.Shortfalls"/>.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">availableQty or a demand quantity is negative.</exception>
    /// <exception cref="ArgumentException">The demands are for more than one SKU.</exception>
    public static ClusterAllotmentResult Allot(decimal availableQty, IEnumerable<RouteOrderDemand> demands)
    {
        if (availableQty < 0)
            throw new ArgumentOutOfRangeException(nameof(availableQty), availableQty, "Available quantity cannot be negative.");

        var ordered = OrderForAllotment(demands);

        foreach (var demand in ordered)
        {
            if (demand.Quantity < 0)
                throw new ArgumentOutOfRangeException(
                    nameof(demands),
                    demand.Quantity,
                    $"Demand quantity cannot be negative (order item {demand.OrderItemId}).");
        }

        if (ordered.Select(d => d.SkuId).Distinct().Count() > 1)
            throw new ArgumentException("All demands allotted from one pool must be for the same SKU.", nameof(demands));

        var allotments = new List<ClusterAllotment>(ordered.Count);
        var shortfalls = new List<ClusterShortfall>();
        var remaining = availableQty;

        foreach (var demand in ordered)
        {
            var allotted = Math.Min(demand.Quantity, remaining);
            remaining -= allotted;
            allotments.Add(new ClusterAllotment(demand.OrderId, demand.OrderItemId, demand.SkuId, allotted));

            var shortQty = demand.Quantity - allotted;
            if (shortQty > 0)
                shortfalls.Add(new ClusterShortfall(demand.OrderId, demand.OrderItemId, demand.SkuId, shortQty));
        }

        return new ClusterAllotmentResult(allotments, shortfalls);
    }

    /// <summary>
    /// Hands the allotted quantities out of the pool's stock segments (for example the cluster bin's allocation
    /// rows), in pool order, so every allotment is backed by real stock. Returns one entry per
    /// (allotment, segment) pair that receives a positive quantity. Allotments are served in the given order.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">A segment quantity is negative.</exception>
    /// <exception cref="ArgumentException">The allotments add up to more than the pool holds.</exception>
    public static IReadOnlyList<(ClusterAllotment Allotment, TSegment Segment, decimal Quantity)> Distribute<TSegment>(
        IReadOnlyList<(TSegment Segment, decimal Quantity)> pool,
        IReadOnlyList<ClusterAllotment> allotments)
    {
        ArgumentNullException.ThrowIfNull(pool);
        ArgumentNullException.ThrowIfNull(allotments);

        if (pool.Any(p => p.Quantity < 0))
            throw new ArgumentOutOfRangeException(nameof(pool), "Pool segment quantity cannot be negative.");

        if (allotments.Sum(a => a.AllottedQuantity) > pool.Sum(p => p.Quantity))
            throw new ArgumentException("Allotments exceed the pool.", nameof(allotments));

        var result = new List<(ClusterAllotment, TSegment, decimal)>();
        var segmentIndex = 0;
        var segmentLeft = pool.Count > 0 ? pool[0].Quantity : 0m;

        foreach (var allotment in allotments)
        {
            var need = allotment.AllottedQuantity;
            while (need > 0)
            {
                while (segmentLeft == 0)
                {
                    segmentIndex++;
                    segmentLeft = pool[segmentIndex].Quantity;
                }

                var take = Math.Min(need, segmentLeft);
                result.Add((allotment, pool[segmentIndex].Segment, take));
                need -= take;
                segmentLeft -= take;
            }
        }

        return result;
    }
}

/// <summary>
/// The fields of an allocation line that decide whether Step 5 starts a new pick list.
/// <see cref="BinId"/> is the From location; in Cluster to Route mode (DEMO-5) it is the cluster bin.
/// </summary>
internal readonly record struct PickListSplitKey(
    long? DropLocationId,
    Guid? StorageTypeId,
    int Priority,
    long? SkillId,
    bool IsFromClusterBin,
    long BinId);

/// <summary>DEMO-5 (CR-04): one drop-off point of a Cluster to Route pick list and the quantity dropped there.</summary>
internal sealed record DropOffPoint(long? DropLocationId, decimal Quantity);

/// <summary>
/// DEMO-5 Cluster to Route: the pure rules Step 5 (Step5BreakIntoPickLists) applies. They have no EF or DI
/// dependencies, so they are unit tested in isolation together with <see cref="ClusterShortageAllotter"/>.
/// </summary>
internal static class ClusterToRouteRules
{
    /// <summary>
    /// CR-02 / AC-23: the orders of the pickwave that have no active route, in input order, each once. The user is
    /// nudged about them; they never block the run and get no ClusterToRoute pick list.
    /// </summary>
    internal static IReadOnlyList<long> OrdersWithoutRoute(IEnumerable<long> orderIds, IReadOnlySet<long> routedOrderIds)
    {
        ArgumentNullException.ThrowIfNull(orderIds);
        ArgumentNullException.ThrowIfNull(routedOrderIds);

        return orderIds.Where(id => !routedOrderIds.Contains(id)).Distinct().ToList();
    }

    /// <summary>
    /// Whether the line with key <paramref name="current"/> needs a new pick list after the line with key
    /// <paramref name="previous"/> (null = no pick list yet).
    /// <para>Default mode: any change of drop location, storage type, priority, skill or cluster flag starts a new
    /// pick list (the behaviour before DEMO-5).</para>
    /// <para>Cluster to Route (CR-03/CR-04): one pick list per cluster bin (From) that serves several drop-off
    /// points. A change of DropLocationId (route) or of order priority does NOT start a new pick list; a change of
    /// From bin, storage type, skill or cluster flag does.</para>
    /// </summary>
    internal static bool ShouldStartNewPickList(PickListSplitKey? previous, PickListSplitKey current, bool isClusterToRoute)
    {
        if (previous is not { } prev)
            return true;

        if (isClusterToRoute)
        {
            // DropLocationId and Priority are deliberately not compared: one pick list, several drop-off points.
            return prev.BinId != current.BinId
                   || prev.StorageTypeId != current.StorageTypeId
                   || prev.SkillId != current.SkillId
                   || prev.IsFromClusterBin != current.IsFromClusterBin;
        }

        return prev.DropLocationId != current.DropLocationId
               || prev.StorageTypeId != current.StorageTypeId
               || prev.Priority != current.Priority
               || prev.SkillId != current.SkillId
               || prev.IsFromClusterBin != current.IsFromClusterBin;
    }

    /// <summary>
    /// The full Step 5 split decision: <see cref="ShouldStartNewPickList(PickListSplitKey?, PickListSplitKey, bool)"/>
    /// plus the MaxUniqueSkus limit, which applies in both modes. <paramref name="uniqueSkusInCurrent"/> is the
    /// number of unique SKUs the current pick list would hold with the current line added. A new pick list starts
    /// when that number exceeds <paramref name="maxUniqueSkus"/> (0 or less = no limit).
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="uniqueSkusInCurrent"/> is negative.</exception>
    internal static bool ShouldStartNewPickList(
        PickListSplitKey? previous,
        PickListSplitKey current,
        int uniqueSkusInCurrent,
        int maxUniqueSkus,
        bool isClusterToRoute)
    {
        if (uniqueSkusInCurrent < 0)
            throw new ArgumentOutOfRangeException(nameof(uniqueSkusInCurrent), uniqueSkusInCurrent, "Unique SKU count cannot be negative.");

        return ShouldStartNewPickList(previous, current, isClusterToRoute)
               || (maxUniqueSkus > 0 && uniqueSkusInCurrent > maxUniqueSkus);
    }

    /// <summary>
    /// CR-04 / AC-24: the drop-off points of one pick list, with the quantity for each, in first-seen order.
    /// </summary>
    internal static IReadOnlyList<DropOffPoint> SummarizeDropOffPoints(IEnumerable<(long? DropLocationId, decimal Quantity)> lines) =>
        lines
            .GroupBy(l => l.DropLocationId)
            .Select(g => new DropOffPoint(g.Key, g.Sum(l => l.Quantity)))
            .ToList();
}
