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
/// All time rules are in <see cref="DockTimePriorityRules"/> (unit tested); this step only adapts entities to them.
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

        var rankable = context.PickLists
            .Where(p => DockTimePriorityRules.IsDockTimeType((PickListTypeEnum?)p.PickListType))
            .ToList();
        if (rankable.Count == 0)
            return;

        var orderByOrderItemId = OrderByOrderItemId(context);

        var routeIds = context.OrderRouteByOrderId.Values.Distinct().ToList();
        var routeTimes = routeIds.Count == 0
            ? new Dictionary<int, RouteTimes>()
            : await routeDockTimeProvider.GetRouteTimesAsync(routeIds, ct);

        var times = rankable
            .Select(p => DockTimePriorityRules.ForPickList(
                (PickListTypeEnum?)p.PickListType,
                LinesOf(p, orderByOrderItemId),
                context.OrderRouteByOrderId,
                routeTimes))
            .ToList();

        var ranks = DockTimePriorityRules.RankEarliestFirst(times);
        for (var i = 0; i < rankable.Count; i++)
        {
            rankable[i].Priority = ranks[i];
            rankable[i].ModifiedDate = context.Now;
        }
    }

    /// <summary>The (SKU, order, slot end) of each item on the pick list whose order item is known to this run.</summary>
    private static List<DockTimeLine> LinesOf(
        Wms.Domain.Entities.PickList pickList,
        IReadOnlyDictionary<long, WmsOrder> orderByOrderItemId)
    {
        var lines = new List<DockTimeLine>();
        foreach (var item in pickList.PickListItems)
        {
            if ((long?)item.OrderItemId is not long orderItemId || !orderByOrderItemId.TryGetValue(orderItemId, out var order))
                continue;

            lines.Add(new DockTimeLine((long?)item.SkuId ?? 0L, order.Id, (DateTime?)order.DeliveryDateTime));
        }

        return lines;
    }

    /// <summary>OrderItemId → order, from Step 1's drafts and Step 4's lines (a cluster allotment can re-point a line).</summary>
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
