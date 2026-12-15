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
