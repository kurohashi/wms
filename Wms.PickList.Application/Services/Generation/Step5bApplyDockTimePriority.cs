using Wms.Domain.Entities;
using Wms.PickList.Application.Enums;
using Wms.Persistence.DbContexts;
using Task = System.Threading.Tasks.Task;

namespace Wms.PickList.Application.Services.Generation;

/// <summary>
/// DEMO-7 Step 5b (PRD "Combine Bin Allocation" section 6): after Step 5 has built the pick lists, overwrite the
/// Priority of every Bin to Cluster (PickingToCluster), Cluster to Route (ClusterToRoute) and Bin to Route
/// (PickingToRoute) pick list with a dense, earliest-first dock-time rank (PR-01). It only rewrites Priority, so it
/// never changes how lines were split and never adds pick lists. Only chained when
/// <c>PickListSettings.EnableDockTimePriority</c> is true. Short-pick and sort-item runs, default (non-Combine) runs and
/// other pick list types (for example PickingToFrozenCluster) are left untouched. Ranks are per run.
/// </summary>
internal sealed class Step5bApplyDockTimePriority(WmsDbContextWrite dbContext, IRouteDockTimeProvider routeDockTimeProvider)
    : PickListGenerationStepBase(dbContext)
{
    protected override async Task ExecuteCoreAsync(PickListGenerationContext context, CancellationToken ct)
    {
        if (context.ShortPickOrderItems is not null || context.SortOrderItems is not null)
            return;

        if (!context.CombineAcrossOrders && !context.IsClusterToRoute && !context.IsBinToRoute)
            return;

        var rankable = context.PickLists.Where(p => IsDockTimeType((PickListTypeEnum?)p.PickListType)).ToList();
        if (rankable.Count == 0)
            return;

        var orderByOrderItemId = OrderByOrderItemId(context);

        var routeIds = context.OrderRouteByOrderId.Values.Distinct().ToList();
        var routeTimes = routeIds.Count == 0
            ? new Dictionary<int, RouteTimes>()
            : await routeDockTimeProvider.GetRouteTimesAsync(routeIds, ct);

        var times = rankable
            .Select(p => PickListTime(context, p, orderByOrderItemId, routeTimes))
            .ToList();

        var ranks = DockTimePriorityRules.RankEarliestFirst(times);
        for (var i = 0; i < rankable.Count; i++)
        {
            rankable[i].Priority = ranks[i];
            rankable[i].ModifiedDate = context.Now;
        }
    }

    private static bool IsDockTimeType(PickListTypeEnum? type) =>
        type is PickListTypeEnum.PickingToCluster or PickListTypeEnum.ClusterToRoute or PickListTypeEnum.PickingToRoute;

    private static DateTime? PickListTime(
        PickListGenerationContext context,
        Wms.Domain.Entities.PickList pickList,
        IReadOnlyDictionary<long, WmsOrder> orderByOrderItemId,
        IReadOnlyDictionary<int, RouteTimes> routeTimes)
    {
        // (SKU, order) pairs on this pick list.
        var entries = pickList.PickListItems
            .Select(i => (OrderItemId: (long?)i.OrderItemId, SkuId: (long?)i.SkuId))
            .Where(e => e.OrderItemId is not null && orderByOrderItemId.ContainsKey(e.OrderItemId.Value))
            .Select(e => (Sku: e.SkuId ?? 0L, Order: orderByOrderItemId[e.OrderItemId!.Value]))
            .ToList();

        if (entries.Count == 0)
            return null;

        switch ((PickListTypeEnum?)pickList.PickListType)
        {
            case PickListTypeEnum.PickingToCluster:
                // PR-02: SKU time = earliest among the routes (orders) it is in; pick list time = earliest SKU time.
                var skuTimes = DockTimePriorityRules.SkuTimes(entries.Select(e => (e.Sku, OrderTime(context, e.Order, routeTimes))));
                return DockTimePriorityRules.ForBinToCluster(skuTimes.Values);

            case PickListTypeEnum.ClusterToRoute:
                // PR-04: earliest among the routes it drops to.
                return DockTimePriorityRules.ForClusterToRoute(
                    entries.Select(e => e.Order).Distinct().Select(o => OrderTime(context, o, routeTimes)));

            case PickListTypeEnum.PickingToRoute:
            {
                // PR-05: the route's dock time. All orders of a Bin to Route pick list share one route.
                var order = entries
                    .Select(e => e.Order)
                    .OrderBy(o => (DateTime?)o.DeliveryDateTime ?? DateTime.MaxValue)
                    .First();
                return DockTimePriorityRules.ForBinToRoute(RouteOf(context, order, routeTimes), (DateTime?)order.DeliveryDateTime);
            }

            default:
                return null;
        }
    }

    /// <summary>PR-03 for one order: its route's dock time, else dispatch time, else its delivery slot end.</summary>
    private static DateTime? OrderTime(PickListGenerationContext context, WmsOrder order, IReadOnlyDictionary<int, RouteTimes> routeTimes) =>
        DockTimePriorityRules.ResolveEffectiveTime(RouteOf(context, order, routeTimes), (DateTime?)order.DeliveryDateTime);

    private static RouteTimes? RouteOf(PickListGenerationContext context, WmsOrder order, IReadOnlyDictionary<int, RouteTimes> routeTimes) =>
        context.OrderRouteByOrderId.TryGetValue(order.Id, out var routeId) && routeTimes.TryGetValue(routeId, out var times)
            ? times
            : null;

    private static Dictionary<long, WmsOrder> OrderByOrderItemId(PickListGenerationContext context)
    {
        var map = new Dictionary<long, WmsOrder>();
        foreach (var draft in context.OrderItemDrafts)
            map.TryAdd(draft.OrderItem.Id, draft.Order);
        foreach (var line in context.AllocationLines)
            map.TryAdd(line.OrderItem.Id, line.Order);
        return map;
    }
}
