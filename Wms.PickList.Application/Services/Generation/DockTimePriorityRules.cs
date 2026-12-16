using Wms.PickList.Application.Enums;

namespace Wms.PickList.Application.Services.Generation;

/// <summary>
/// DEMO-7: the dock and dispatch times of one route. Either may be unknown (null).
/// </summary>
public sealed record RouteTimes(DateTime? DockTime, DateTime? DispatchTime);

/// <summary>
/// DEMO-7: one item of a pick list as the dock-time rules see it: its SKU, its order and that order's delivery slot
/// end time (WmsOrder.DeliveryDateTime).
/// </summary>
public sealed record DockTimeLine(long SkuId, long OrderId, DateTime? DeliverySlotEnd);

/// <summary>
/// DEMO-7 (PRD "Combine Bin Allocation" section 6): pure dock-time priority rules for the three Combine Bin pick list
/// types. No EF and no Wms.Domain types, so the test project compiles this file directly.
/// <para>
/// Time comparison: a value whose <see cref="DateTime.Kind"/> is <see cref="DateTimeKind.Utc"/> or
/// <see cref="DateTimeKind.Local"/> is compared after <see cref="DateTime.ToUniversalTime"/>. A value whose Kind is
/// <see cref="DateTimeKind.Unspecified"/> (typical for values read by EF from a <c>timestamp without time zone</c>
/// column) is compared as it is, that is, it is assumed to already be in UTC.
/// </para>
/// </summary>
public static class DockTimePriorityRules
{
    /// <summary>
    /// PR-03 and Q9 for one route: route dock time, else route dispatch time, else the order's delivery slot end time.
    /// A null route (the order has no route, or the route's times are unknown) falls through to the slot end.
    /// </summary>
    public static DateTime? ResolveEffectiveTime(RouteTimes? route, DateTime? deliverySlotEnd) =>
        route?.DockTime ?? route?.DispatchTime ?? deliverySlotEnd;

    /// <summary>
    /// PR-03 across several routes of one order: the earliest effective route time. With no route, or none of the
    /// routes has a dock or dispatch time, the order's delivery slot end time.
    /// </summary>
    public static DateTime? ResolveOrderTime(IEnumerable<RouteTimes?> routes, DateTime? deliverySlotEnd)
    {
        var routeTime = Earliest(routes.Select(r => r?.DockTime ?? r?.DispatchTime));
        return routeTime ?? deliverySlotEnd;
    }

    /// <summary>The earliest non-null time, or null when every time is null (or the sequence is empty).</summary>
    public static DateTime? Earliest(IEnumerable<DateTime?> times)
    {
        DateTime? earliest = null;
        foreach (var time in times)
        {
            if (time is null)
                continue;

            if (earliest is null || Normalize(time.Value) < Normalize(earliest.Value))
                earliest = time;
        }

        return earliest;
    }

    /// <summary>
    /// PR-02, first half: SKU time = the earliest time among the routes (or orders) the SKU is in.
    /// Each entry is one (SKU, route/order time) pair; a SKU whose times are all null maps to null.
    /// </summary>
    public static IReadOnlyDictionary<TSku, DateTime?> SkuTimes<TSku>(IEnumerable<(TSku Sku, DateTime? Time)> entries)
        where TSku : notnull
    {
        var result = new Dictionary<TSku, DateTime?>();
        foreach (var (sku, time) in entries)
        {
            result[sku] = result.TryGetValue(sku, out var current) ? Earliest([current, time]) : time;
        }

        return result;
    }

    /// <summary>PR-02, second half (Bin to Cluster): pick list time = the earliest among its SKUs' times.</summary>
    public static DateTime? ForBinToCluster(IEnumerable<DateTime?> skuTimes) => Earliest(skuTimes);

    /// <summary>PR-04 (Cluster to Route): pick list time = the earliest time among the routes it drops to.</summary>
    public static DateTime? ForClusterToRoute(IEnumerable<DateTime?> dropRouteTimes) => Earliest(dropRouteTimes);

    /// <summary>
    /// PR-05 (Bin to Route): pick list time = the route's dock time (with the PR-03 fallback to dispatch time, then
    /// the order's delivery slot end).
    /// </summary>
    public static DateTime? ForBinToRoute(RouteTimes? route, DateTime? deliverySlotEnd) =>
        ResolveEffectiveTime(route, deliverySlotEnd);

    /// <summary>
    /// PR-01: dense, earliest-first ranks. The earliest time gets rank 1, equal times share a rank, and every null
    /// time gets (highest rank + 1), so pick lists with no known time come last. Output order matches input order.
    /// </summary>
    public static int[] RankEarliestFirst(IReadOnlyList<DateTime?> times)
    {
        var distinct = times
            .Where(t => t.HasValue)
            .Select(t => Normalize(t!.Value))
            .Distinct()
            .OrderBy(t => t)
            .ToList();

        var rankByTicks = new Dictionary<long, int>(distinct.Count);
        for (var i = 0; i < distinct.Count; i++)
            rankByTicks[distinct[i]] = i + 1;

        var nullRank = distinct.Count + 1;
        var ranks = new int[times.Count];
        for (var i = 0; i < times.Count; i++)
            ranks[i] = times[i] is { } time ? rankByTicks[Normalize(time)] : nullRank;

        return ranks;
    }

    /// <summary>
    /// The pick list types that get a dock-time rank: Bin to Cluster (PickingToCluster), Cluster to Route
    /// (ClusterToRoute) and Bin to Route (PickingToRoute). Every other type keeps the priority Step 5 gave it.
    /// </summary>
    public static bool IsDockTimeType(PickListTypeEnum? type) =>
        type is PickListTypeEnum.PickingToCluster or PickListTypeEnum.ClusterToRoute or PickListTypeEnum.PickingToRoute;

    /// <summary>
    /// The dock time of one pick list. Each order's time is PR-03: its route's dock time, else that route's dispatch
    /// time, else the order's delivery slot end (an order with no route, or a route the provider does not know, uses
    /// the slot end). Then, by type: PR-02 (Bin to Cluster), PR-04 (Cluster to Route) or PR-05 (Bin to Route).
    /// Returns null for other types, for a pick list with no lines, or when no time is known at all.
    /// </summary>
    public static DateTime? ForPickList(
        PickListTypeEnum? type,
        IReadOnlyCollection<DockTimeLine> lines,
        IReadOnlyDictionary<long, int> routeByOrderId,
        IReadOnlyDictionary<int, RouteTimes> routeTimes)
    {
        if (lines.Count == 0 || !IsDockTimeType(type))
            return null;

        RouteTimes? RouteOf(long orderId) =>
            routeByOrderId.TryGetValue(orderId, out var routeId) && routeTimes.TryGetValue(routeId, out var times)
                ? times
                : null;

        DateTime? OrderTime(DockTimeLine line) => ResolveEffectiveTime(RouteOf(line.OrderId), line.DeliverySlotEnd);

        switch (type)
        {
            case PickListTypeEnum.PickingToCluster:
                return ForBinToCluster(SkuTimes(lines.Select(l => (l.SkuId, OrderTime(l)))).Values);

            case PickListTypeEnum.ClusterToRoute:
                return ForClusterToRoute(lines.Select(OrderTime));

            default: // PickListTypeEnum.PickingToRoute: every order on it shares one route (one pick list per route+zone).
                var routed = lines.FirstOrDefault(l => RouteOf(l.OrderId) is not null);
                return ForBinToRoute(routed is null ? null : RouteOf(routed.OrderId), Earliest(lines.Select(l => l.DeliverySlotEnd)));
        }
    }

    private static long Normalize(DateTime time) =>
        time.Kind == DateTimeKind.Unspecified ? time.Ticks : time.ToUniversalTime().Ticks;
}
