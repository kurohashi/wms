using Microsoft.EntityFrameworkCore;
using Wms.Domain.Entities;
using Wms.Domain.Enums;
using Wms.Persistence.DbContexts;
using Wms.PickList.Application.Dto;
using Wms.PickList.Application.Enums;
using PickListEntity = Wms.Domain.Entities.PickList;
using Task = System.Threading.Tasks.Task;

namespace Wms.PickList.Application.Services.Generation;

/// <summary>
/// Step 5: Break sorted allocation lines into pick lists and link existing InventoryAllocation rows to PickListItems.
/// </summary>
internal sealed class Step5BreakIntoPickLists(WmsDbContextWrite dbContext)
    : PickListGenerationStepBase(dbContext)
{
    protected override async Task ExecuteCoreAsync(PickListGenerationContext context, CancellationToken ct)
    {
        if (context.AllocationLines.Count == 0)
            return;

        if (context.CombineAcrossOrders)
        {
            await ExecuteCombinedAsync(context, ct);
            return;
        }

        if (context.IsClusterToRoute)
        {
            await ExecuteClusterToRouteAsync(context, ct);
            return;
        }

        // DEMO-6: Bin to Route (PRD 5.3). Cluster to Route wins when both are on.
        if (context.IsBinToRoute)
        {
            await ExecuteBinToRouteAsync(context, ct);
            return;
        }

        var pickListDrafts = BuildPickListDrafts(context.AllocationLines, context.MaxUniqueSkus);
        var allocationIds = context.AllocationLines
            .Select(l => l.InventoryAllocationId)
            .Distinct()
            .ToList();

        var allocationsById = await DbContext.InventoryAllocations
            .Include(a => a.BinInventoryReservations)
            .Where(a => allocationIds.Contains(a.Id))
            .ToDictionaryAsync(a => a.Id, ct);

        foreach (var draft in pickListDrafts)
        {
            await PersistPickListAsync(context, draft, allocationsById, ct);
        }

        if (context.ShortPickOrderItems is null && context.PickLists.Count > 0)
        {
            var allocatedOrderItemIds = context.PickLists
                .SelectMany(p => p.PickListItems)
                .Select(i => i.OrderItemId)
                .Where(id => id.HasValue)
                .Select(id => id!.Value)
                .ToHashSet();

            var isClusterGeneration = pickListDrafts.Any(d => d.IsFromClusterBin)
                || context.AllocationLines.Any(l => l.DropLocationId.HasValue && !l.IsFromClusterBin && context.OrderItemDrafts.Any(d => d.IsBulkPick && d.DropLocationId == l.DropLocationId));

            foreach (var order in context.Orders)
            {
                var allItemsAllocated = order.WmsOrderItems.All(i => allocatedOrderItemIds.Contains(i.Id));
                var anyItemAllocated = order.WmsOrderItems.Any(i => allocatedOrderItemIds.Contains(i.Id));

                if (!anyItemAllocated)
                    continue;

                order.IsPicklistCreated = true;
                order.UpdatedAt = context.Now;
                // For full generation or when all items are allocated, mark created.
                // If some items were skipped (e.g. non-bulk items during cluster run), do not mark until route generation.
                if (allItemsAllocated || !isClusterGeneration)
                {
                    context.Counters.OrdersMarkedGenerated++;
                }
            }
        }
    }

    /// <summary>
    /// DEMO-4 Bin to Cluster: combine the lines of every order in the run into shared PickingToCluster pick lists.
    /// Only Bulk = 1 items (BC-03). Full Bin Only drops bin+SKU groups the run does not empty (BC-02).
    /// Each full bin becomes its own pick list (BC-04). Partial-bin lines are combined, sorted by bin, and then split
    /// by skill (zone) and skill weight capacity through the existing <see cref="BuildPickListDrafts"/> (BC-05).
    /// Both are chunked to at most context.ClusterCapacity distinct orders per pick list (CF-02).
    /// One PickListItem is still created per order item, so every allocation stays traceable to its order.
    /// </summary>
    private async Task ExecuteCombinedAsync(PickListGenerationContext context, CancellationToken ct)
    {
        // DEMO-6 (BR-03 / AC-26): frozen SKUs never go to Bin to Cluster, even when Bulk = 1. Their allocations stay
        // unlinked (PickListItemId == null), so the Bin to Route run picks them up.
        var frozenSkuIds = BinToRouteRules.FrozenSkuIds(context.AllocationLines.Select(l => new RouteLine(context, l)));

        var allLines = context.AllocationLines.Select(l => new CombinedLine(l)).ToList();
        var bulkLines = allLines
            .Where(l => BinToRouteRules.IsEligibleForBinToCluster(new RouteLine(context, l.Draft), frozenSkuIds))
            .ToList();

        // Stock on hand is needed in both modes: Full Bin Only filters on it, and both modes use it to tell a
        // full bin (own pick list) from a partial one (combined).
        var stockOnHand = await LoadStockOnHandAsync(context.WarehouseId, bulkLines.Select(l => l.Draft).ToList(), ct);

        var keptLines = ClusterBinCombiner.FilterFullBins(bulkLines, context.BinAllocationMode, stockOnHand);

        foreach (var orderId in ClusterBinCombiner.OrdersWithExcludedLines(allLines, keptLines))
            context.OrdersWithExcludedLines.Add(orderId);

        if (keptLines.Count == 0)
            return;

        var allocationIds = keptLines
            .Select(l => l.Draft.InventoryAllocationId)
            .Distinct()
            .ToList();

        var allocationsById = await DbContext.InventoryAllocations
            .Include(a => a.BinInventoryReservations)
            .Where(a => allocationIds.Contains(a.Id))
            .ToDictionaryAsync(a => a.Id, ct);

        var (fullBins, partialLines) = ClusterBinCombiner.SplitFullAndPartialBins(keptLines, stockOnHand);

        // BC-04: one full bin = one pick list (per capacity chunk). No weight split: the bin is taken whole.
        foreach (var fullBin in fullBins)
        {
            foreach (var chunk in ClusterBinCombiner.ChunkByOrderCapacity(fullBin, context.ClusterCapacity))
            {
                var draft = NewCombinedDraft(chunk);
                draft.Lines.AddRange(CombinedLines(chunk));
                await PersistClusterPickListAsync(context, draft, allocationsById, ct);
            }
        }

        // BC-05: partial bins are combined, then split by zone (skill) and picker weight capacity.
        var partialChunks = ClusterBinCombiner.ChunkByOrderCapacity(
            ClusterBinCombiner.SortByBin(partialLines),
            context.ClusterCapacity);

        foreach (var chunk in partialChunks)
        {
            foreach (var draft in BuildPickListDrafts(CombinedLines(chunk), context.MaxUniqueSkus))
                await PersistClusterPickListAsync(context, draft, allocationsById, ct);
        }

        if (context.ShortPickOrderItems is not null || context.PickLists.Count == 0)
            return;

        var allocatedOrderItemIds = context.PickLists
            .SelectMany(p => p.PickListItems)
            .Select(i => i.OrderItemId)
            .Where(id => id.HasValue)
            .Select(id => id!.Value)
            .ToHashSet();

        // An order with items left out of this run (not allocated, not bulk, or a partial bin under Full Bin Only)
        // is only partly covered: OrdersToMarkPicklistCreated adds it to OrdersWithExcludedLines and leaves it open,
        // so a later run can pick up the rest.
        var ordersToMark = ClusterBinCombiner.OrdersToMarkPicklistCreated(
            context.Orders.Select(o => (o.Id, (IReadOnlyCollection<long>)o.WmsOrderItems.Select(i => i.Id).ToList())),
            allocatedOrderItemIds,
            context.OrdersWithExcludedLines).ToHashSet();

        foreach (var order in context.Orders)
        {
            if (!ordersToMark.Contains(order.Id) || context.OrdersWithExcludedLines.Contains(order.Id))
                continue;

            order.IsPicklistCreated = true;
            order.UpdatedAt = context.Now;
            context.Counters.OrdersMarkedGenerated++;
        }
    }

    /// <summary>
    /// DEMO-5 Cluster to Route (PRD "Combine Bin Allocation" 5.2). Only cluster-bin lines of orders that have a route
    /// are used (CR-02/CR-03). When a cluster bin holds less of a SKU than its route orders need, the stock is allotted
    /// by order priority, then creation time (CR-05). One pick list is built per cluster bin (From), with every route it
    /// feeds as a drop-off point (CR-03/CR-04); MaxUniqueSkus and weight limits still split it.
    /// <see cref="PersistPickListAsync"/> stamps every pick list <see cref="PickListTypeEnum.ClusterToRoute"/>.
    /// </summary>
    private async Task ExecuteClusterToRouteAsync(PickListGenerationContext context, CancellationToken ct)
    {
        // CR-02: every order in the pickwave should have a route (same RouteOrders rule as Step3SelectDropZone).
        // Orders without one are only recorded (the user is nudged); they never block the run and get no pick list.
        var orderIds = context.Orders.Select(o => o.Id).ToList();
        var routedOrderIds = (await DbContext.RouteOrders
                .AsNoTracking()
                .Where(ro => ro.OrderId != null
                             && orderIds.Contains(ro.OrderId.Value)
                             && ro.IsActive == true
                             && ro.IsDeleted == false
                             && ro.Status != "COMPLETED")
                .Select(ro => ro.OrderId!.Value)
                .Distinct()
                .ToListAsync(ct))
            .ToHashSet();

        foreach (var orderId in ClusterToRouteRules.OrdersWithoutRoute(orderIds, routedOrderIds))
            context.OrdersWithoutRoute.Add(orderId);

        var routeLines = context.AllocationLines
            .Where(l => l.IsFromClusterBin
                        && l.DropLocationId.HasValue
                        && !context.OrdersWithoutRoute.Contains(l.Order.Id))
            .ToList();

        if (routeLines.Count == 0)
            return;

        var sortedLines = AllotClusterShortages(context, routeLines)
            .OrderBy(l => l.BinId)
            .ThenBy(l => l.StorageTypeId ?? Guid.Empty)
            .ThenBy(l => l.SkillId ?? long.MaxValue)
            .ThenBy(l => l.Priority)
            .ThenBy(l => l.DropLocationId)
            .ThenBy(l => l.SkuId)
            .ToList();

        var allocationIds = sortedLines
            .Select(l => l.InventoryAllocationId)
            .Distinct()
            .ToList();

        var allocationsById = await DbContext.InventoryAllocations
            .Include(a => a.BinInventoryReservations)
            .Where(a => allocationIds.Contains(a.Id))
            .ToDictionaryAsync(a => a.Id, ct);

        foreach (var draft in BuildPickListDrafts(sortedLines, context.MaxUniqueSkus, isClusterToRoute: true))
        {
            var pickList = await PersistPickListAsync(context, draft, allocationsById, ct);
            if (pickList is null)
                continue;

            context.ClusterToRouteDropOffPoints[pickList.PickListUuid] =
                SummarizeDropOffPoints(draft.Lines.Select(l => (l.DropLocationId, l.AllocatedQty)));
        }

        if (context.ShortPickOrderItems is not null || context.PickLists.Count == 0)
            return;

        var allocatedOrderItemIds = context.PickLists
            .SelectMany(p => p.PickListItems)
            .Select(i => i.OrderItemId)
            .Where(id => id.HasValue)
            .Select(id => id!.Value)
            .ToHashSet();

        // An order only partly covered (items outside a cluster bin, or left short) stays open for a later run.
        var ordersToMark = ClusterBinCombiner.OrdersToMarkPicklistCreated(
            context.Orders.Select(o => (o.Id, (IReadOnlyCollection<long>)o.WmsOrderItems.Select(i => i.Id).ToList())),
            allocatedOrderItemIds,
            context.OrdersWithExcludedLines).ToHashSet();

        foreach (var order in context.Orders)
        {
            if (!ordersToMark.Contains(order.Id))
                continue;

            order.IsPicklistCreated = true;
            order.UpdatedAt = context.Now;
            context.Counters.OrdersMarkedGenerated++;
        }
    }

    /// <summary>
    /// DEMO-6 Bin to Route (PRD "Combine Bin Allocation" 5.3). The remaining unlinked lines of routed orders become
    /// exactly one PickingToRoute pick list per (RouteId, ZoneId): no MaxUniqueSkus or weight split (BR-02). Step 1
    /// only loads allocations with PickListItemId == null, so only the quantity other pick lists have not already
    /// covered is used (BR-01 / Q8). Frozen lines are picked here, never in Bin to Cluster (BR-03). With frozen cluster
    /// picking on, frozen lines of a zone that has a frozen cluster bin become one PickingToFrozenCluster pick list per
    /// zone, every line dropped into that bin (BR-04); otherwise they stay on the route+zone pick list.
    /// </summary>
    private async Task ExecuteBinToRouteAsync(PickListGenerationContext context, CancellationToken ct)
    {
        var frozenBins = context.EnableFrozenClusterPicking
            ? context.FrozenClusterBinByZoneId
            : new Dictionary<long, long>();

        var partition = BinToRouteRules.Partition(
            context.AllocationLines.Select(l => new RouteLine(context, l)).ToList(),
            frozenBins);

        // Orders with no route get no Bin to Route pick list (nudge only, same as Cluster to Route CR-02).
        foreach (var line in partition.Unrouted)
            context.OrdersWithoutRoute.Add(line.OrderId);

        var allocationIds = partition.RouteGroups.SelectMany(g => g.Lines)
            .Concat(partition.FrozenGroups.SelectMany(g => g.Lines))
            .Select(l => l.Draft.InventoryAllocationId)
            .Distinct()
            .ToList();

        if (allocationIds.Count == 0)
            return;

        var allocationsById = await DbContext.InventoryAllocations
            .Include(a => a.BinInventoryReservations)
            .Where(a => allocationIds.Contains(a.Id))
            .ToDictionaryAsync(a => a.Id, ct);

        foreach (var group in partition.RouteGroups)
        {
            // Each line keeps the route drop bin Step 3 gave it; the header takes the first line's drop.
            var lines = group.Lines.Select(l => l.Draft).ToList();
            var draft = NewSingleGroupDraft(lines, lines[0].DropLocationId);
            draft.Lines.AddRange(lines);

            var pickList = await PersistPickListAsync(context, draft, allocationsById, ct);
            if (pickList is not null)
                pickList.PickListType = PickListTypeEnum.PickingToRoute;
        }

        foreach (var group in partition.FrozenGroups)
        {
            // BR-04: all of the zone's frozen lines go into that zone's frozen cluster bin.
            var lines = group.Lines
                .Select(l => WithCombinedKey(l.Draft, group.FrozenClusterBinId, l.Draft.Priority))
                .ToList();
            var draft = NewSingleGroupDraft(lines, group.FrozenClusterBinId);
            draft.Lines.AddRange(lines);

            var pickList = await PersistPickListAsync(context, draft, allocationsById, ct);
            if (pickList is not null)
                pickList.PickListType = PickListTypeEnum.PickingToFrozenCluster;
        }

        if (context.ShortPickOrderItems is not null || context.PickLists.Count == 0)
            return;

        var allocatedOrderItemIds = context.PickLists
            .SelectMany(p => p.PickListItems)
            .Select(i => i.OrderItemId)
            .Where(id => id.HasValue)
            .Select(id => id!.Value)
            .ToHashSet();

        var ordersToMark = ClusterBinCombiner.OrdersToMarkPicklistCreated(
            context.Orders.Select(o => (o.Id, (IReadOnlyCollection<long>)o.WmsOrderItems.Select(i => i.Id).ToList())),
            allocatedOrderItemIds,
            context.OrdersWithExcludedLines).ToHashSet();

        foreach (var order in context.Orders)
        {
            if (!ordersToMark.Contains(order.Id))
                continue;

            order.IsPicklistCreated = true;
            order.UpdatedAt = context.Now;
            context.Counters.OrdersMarkedGenerated++;
        }
    }

    /// <summary>
    /// DEMO-6: the header of a pick list built from one whole group (no splitting): the given drop location, the most
    /// urgent priority of its lines, and storage type, skill and cluster flag from the first line.
    /// </summary>
    private static PickListDraft NewSingleGroupDraft(IReadOnlyList<PickListAllocationLineDraft> lines, long? dropLocationId)
    {
        var first = lines[0];
        return new PickListDraft
        {
            DropLocationId = dropLocationId,
            StorageTypeId = first.StorageTypeId,
            Priority = lines.Min(l => l.Priority),
            SkillId = first.SkillId,
            IsFromClusterBin = first.IsFromClusterBin
        };
    }

    /// <summary>
    /// DEMO-5 (CR-05 / AC-25): per cluster bin and SKU, when the stock the run holds there is less than what its route
    /// orders still need, re-allots that stock with <see cref="ClusterShortageAllotter"/> (priority, then creation
    /// time, earliest first) and hands it out of the existing allocation rows. Unmet quantities go to
    /// context.ClusterShortfalls. Groups with enough stock are returned unchanged.
    /// </summary>
    private static List<PickListAllocationLineDraft> AllotClusterShortages(
        PickListGenerationContext context,
        IReadOnlyList<PickListAllocationLineDraft> routeLines)
    {
        var result = new List<PickListAllocationLineDraft>(routeLines.Count);

        foreach (var group in routeLines.GroupBy(l => (l.BinId, l.SkuId)))
        {
            var groupLines = group.ToList();
            var available = groupLines.Sum(l => l.AllocatedQty);

            var lineByOrderItem = groupLines
                .GroupBy(l => l.OrderItem.Id)
                .ToDictionary(g => g.Key, g => g.First());

            // What each order item still needs from this cluster bin: its requested quantity less what it gets from
            // other bins in this run.
            var demands = lineByOrderItem.Values
                .Select(l =>
                {
                    var fromElsewhere = context.AllocationLines
                        .Where(o => o.OrderItem.Id == l.OrderItem.Id
                                    && (o.BinId != group.Key.BinId || o.SkuId != group.Key.SkuId))
                        .Sum(o => o.AllocatedQty);

                    return new RouteOrderDemand(
                        l.Order.Id,
                        l.OrderItem.Id,
                        l.SkuId,
                        l.Priority,
                        OrderCreatedAt(l.Order),
                        Math.Max(0m, l.RequestedQty - fromElsewhere));
                })
                .ToList();

            if (available >= demands.Sum(d => d.Quantity))
            {
                result.AddRange(groupLines);
                continue;
            }

            var allotment = ClusterShortageAllotter.Allot(available, demands);
            context.ClusterShortfalls.AddRange(allotment.Shortfalls);

            var pool = groupLines.Select(l => (l, l.AllocatedQty)).ToList();
            foreach (var (allotted, segment, qty) in ClusterShortageAllotter.Distribute(pool, allotment.Allotments))
            {
                var recipient = lineByOrderItem[allotted.OrderItemId];
                result.Add(new PickListAllocationLineDraft
                {
                    Order = recipient.Order,
                    OrderItem = recipient.OrderItem,
                    SkuId = segment.SkuId,
                    RequestedQty = recipient.RequestedQty,
                    AllocatedQty = qty,
                    Priority = recipient.Priority,
                    DropLocationId = recipient.DropLocationId,
                    StorageTypeId = segment.StorageTypeId,
                    IsFromClusterBin = segment.IsFromClusterBin,
                    InventoryAllocationId = segment.InventoryAllocationId,
                    LocationBatchId = segment.LocationBatchId,
                    BinId = segment.BinId,
                    BatchId = segment.BatchId,
                    InventoryStockId = segment.InventoryStockId,
                    SkillId = segment.SkillId,
                    SkillCapacity = segment.SkillCapacity,
                    BinSequence = segment.BinSequence,
                    ItemStatus = recipient.ItemStatus,
                    IsBulkPick = recipient.IsBulkPick,
                    ZoneId = segment.ZoneId,
                    ZoneCode = segment.ZoneCode
                });
            }
        }

        return result;
    }

    /// <summary>
    /// DEMO-5 (CR-05): order creation time, the second allotment key. Read from WmsOrder.CreatedAt (the twin of the
    /// WmsOrder.UpdatedAt this step already writes); a missing value sorts last.
    /// </summary>
    private static DateTime OrderCreatedAt(WmsOrder order) => (DateTime?)order.CreatedAt ?? DateTime.MaxValue;

    /// <summary>
    /// A combined pick list draft for one chunk: one cluster drop location (null when none was free, BC-08) and the
    /// most urgent priority of its orders. Storage type, skill and cluster flag come from the chunk's first line.
    /// </summary>
    private static PickListDraft NewCombinedDraft(IReadOnlyList<CombinedLine> chunk)
    {
        var first = chunk[0].Draft;
        return new PickListDraft
        {
            DropLocationId = ClusterBinCombiner.ResolveDropLocation(chunk),
            StorageTypeId = first.StorageTypeId,
            Priority = ClusterBinCombiner.ResolvePriority(chunk),
            SkillId = first.SkillId,
            IsFromClusterBin = first.IsFromClusterBin
        };
    }

    /// <summary>
    /// The chunk's lines re-keyed to the chunk's single drop location and priority, so the existing splitter keeps
    /// different orders together instead of splitting on their per-order drop location / priority.
    /// </summary>
    private static List<PickListAllocationLineDraft> CombinedLines(IReadOnlyList<CombinedLine> chunk)
    {
        var dropLocationId = ClusterBinCombiner.ResolveDropLocation(chunk);
        var priority = ClusterBinCombiner.ResolvePriority(chunk);
        return chunk.Select(l => WithCombinedKey(l.Draft, dropLocationId, priority)).ToList();
    }

    /// <summary>
    /// Persists a combined draft. Every pick list the combined branch creates is a PickingToCluster pick list.
    /// </summary>
    private async Task PersistClusterPickListAsync(
        PickListGenerationContext context,
        PickListDraft draft,
        IReadOnlyDictionary<long, InventoryAllocation> allocationsById,
        CancellationToken ct)
    {
        var pickList = await PersistPickListAsync(context, draft, allocationsById, ct);
        if (pickList is not null)
            pickList.PickListType = PickListTypeEnum.PickingToCluster;
    }

    /// <summary>
    /// StockOnHand per (BinId, SkuId), summed over the batch rows of get_bin_available_stock_by_sku_list.
    /// </summary>
    private async Task<Dictionary<(long BinId, long SkuId), decimal>> LoadStockOnHandAsync(
        long warehouseId,
        IReadOnlyList<PickListAllocationLineDraft> lines,
        CancellationToken ct)
    {
        var skuIdsArray = lines.Select(l => l.SkuId).Distinct().ToArray();
        if (skuIdsArray.Length == 0)
            return [];

        var rows = await DbContext.Database
            .SqlQuery<BinAvailableStockDetailDto>($"SELECT * FROM get_bin_available_stock_by_sku_list({skuIdsArray}, {warehouseId}, NULL::bigint[], false)")
            .ToListAsync(ct);

        return rows
            .GroupBy(r => (r.BinId, r.SkuId))
            .ToDictionary(g => g.Key, g => (decimal)g.Sum(r => r.StockOnHand));
    }

    /// <summary>
    /// Adapts a <see cref="PickListAllocationLineDraft"/> to <see cref="IClusterBinLine"/> so the pure
    /// <see cref="ClusterBinCombiner"/> can read it without depending on the domain types.
    /// </summary>
    private sealed class CombinedLine(PickListAllocationLineDraft draft) : IClusterBinLine
    {
        public PickListAllocationLineDraft Draft { get; } = draft;

        public long OrderId => Draft.Order.Id;

        public long BinId => Draft.BinId;

        public long SkuId => Draft.SkuId;

        public decimal AllocatedQty => Draft.AllocatedQty;

        public decimal? BinSequence => Draft.BinSequence;

        public long? DropLocationId => Draft.DropLocationId;

        public int Priority => Draft.Priority;
    }

    /// <summary>
    /// DEMO-6: adapts a <see cref="PickListAllocationLineDraft"/> to <see cref="IBinToRouteLine"/> for the pure
    /// <see cref="BinToRouteRules"/>. The route comes from Step 3's OrderId → RouteId map.
    /// </summary>
    private sealed class RouteLine(PickListGenerationContext context, PickListAllocationLineDraft draft) : IBinToRouteLine
    {
        public PickListAllocationLineDraft Draft { get; } = draft;

        public long OrderId => Draft.Order.Id;

        public long SkuId => Draft.SkuId;

        public bool IsBulkPick => Draft.IsBulkPick;

        public Guid? StorageTypeId => Draft.StorageTypeId;

        public int? RouteId => context.OrderRouteByOrderId.TryGetValue(Draft.Order.Id, out var routeId) ? routeId : null;

        public long? ZoneId => Draft.ZoneId;
    }

    private static PickListAllocationLineDraft WithCombinedKey(
        PickListAllocationLineDraft line,
        long? dropLocationId,
        int priority) => new()
    {
        Order = line.Order,
        OrderItem = line.OrderItem,
        SkuId = line.SkuId,
        RequestedQty = line.RequestedQty,
        AllocatedQty = line.AllocatedQty,
        Priority = priority,
        DropLocationId = dropLocationId,
        StorageTypeId = line.StorageTypeId,
        IsFromClusterBin = line.IsFromClusterBin,
        InventoryAllocationId = line.InventoryAllocationId,
        LocationBatchId = line.LocationBatchId,
        BinId = line.BinId,
        BatchId = line.BatchId,
        InventoryStockId = line.InventoryStockId,
        SkillId = line.SkillId,
        SkillCapacity = line.SkillCapacity,
        BinSequence = line.BinSequence,
        ItemStatus = line.ItemStatus,
        IsBulkPick = line.IsBulkPick,
        ZoneId = line.ZoneId,
        ZoneCode = line.ZoneCode
    };

    /// <summary>
    /// Persists one pick list draft: creates the PickList and its PickListItems and links (or splits) the
    /// existing InventoryAllocation / BinInventoryReservation rows. Returns null for an empty draft.
    /// </summary>
    private async Task<PickListEntity?> PersistPickListAsync(
        PickListGenerationContext context,
        PickListDraft draft,
        IReadOnlyDictionary<long, InventoryAllocation> allocationsById,
        CancellationToken ct)
    {
        if (draft.Lines.Count == 0)
            return null;

        var pickListNumber = await DbContext.Database
            .SqlQuery<string>($"""
                SELECT GeneratePicklistNumberWH({context.WarehouseId}) AS "Value"
            """)
            .FirstAsync(ct);

        var firstLine = draft.Lines[0];
        var pickList = new PickListEntity
        {
            PickListUuid = Guid.NewGuid(),
            PickListNumber = pickListNumber,
            WarehouseId = context.WarehouseId,
            //StorageTypeId = draft.StorageTypeId,
            DropLocationId = draft.DropLocationId,
            Priority = draft.Priority,
            Status = nameof(PickListStatus.PENDING),
            IsActive = true,
            IsDeleted = false,
            CreatedDate = context.Now,
            CreatedBy = "picklist-generator"
        };

        // DEMO-5: every pick list created in Cluster to Route mode is a ClusterToRoute pick list.
        if (context.IsClusterToRoute)
            pickList.PickListType = PickListTypeEnum.ClusterToRoute;

        foreach (var itemGroup in draft.Lines.GroupBy(l => l.OrderItem.Id))
        {
            var firstItemLine = itemGroup.First();
            var pickListItem = new PickListItem
            {
                PickListItemUuid = Guid.NewGuid(),
                SkuId = firstItemLine.SkuId,
                OrderItemId = firstItemLine.OrderItem.Id,
                RequestedQty = firstItemLine.RequestedQty,
                AllocatedQty = itemGroup.Sum(l => l.AllocatedQty),
                PickedQty = 0m,
                Uom = firstItemLine.OrderItem.Unit,
                Status = firstItemLine.ItemStatus ?? PickListItemStatus.INVENTORY_ASSIGNED.ToString(),
                IsActive = true,
                IsDeleted = false,
                CreatedDate = context.Now
            };

            var sequence = 1;
            foreach (var line in itemGroup)
            {
                if (!allocationsById.TryGetValue(line.InventoryAllocationId, out var allocation))
                    continue;

                if (allocation.PickListItem == null)
                {
                    // First chunk assigned to a picklist: update original allocation
                    allocation.PickListItem = pickListItem;
                    // DEMO-5 (CR-05): a cluster shortage allotment can hand this stock to another order item.
                    // Without an allotment the line's order item is always the allocation's own.
                    allocation.OrderItemId = line.OrderItem.Id;
                    allocation.AllocatedQty = (int)line.AllocatedQty;
                    allocation.Sequence = sequence++;
                    allocation.ModifiedDate = context.Now;
                    pickListItem.InventoryAllocations.Add(allocation);

                    var reservation = allocation.BinInventoryReservations.FirstOrDefault();
                    if (reservation != null)
                    {
                        reservation.OrderItemId = line.OrderItem.Id;
                        reservation.ReservedQty = (int)line.AllocatedQty;
                        reservation.PickedQty = (int)line.AllocatedQty;
                        reservation.UpdatedAt = context.Now;
                    }
                }
                else
                {
                    // Split chunk: create a new InventoryAllocation and BinInventoryReservation row
                    var splitAllocation = new InventoryAllocation
                    {
                        OrderItemId = line.OrderItem.Id,
                        FromBin = allocation.FromBin,
                        LocationBatchId = allocation.LocationBatchId,
                        BatchId = allocation.BatchId,
                        AllocatedQty = (int)line.AllocatedQty,
                        InventoryStockId = allocation.InventoryStockId,
                        StrategyUsed = allocation.StrategyUsed,
                        Sequence = sequence++,
                        IsActive = true,
                        IsDeleted = false,
                        CreatedDate = context.Now,
                        IsPickable = allocation.IsPickable,
                        PickListItem = pickListItem
                    };
                    DbContext.InventoryAllocations.Add(splitAllocation);
                    pickListItem.InventoryAllocations.Add(splitAllocation);

                    var originalRes = allocation.BinInventoryReservations.FirstOrDefault();
                    if (originalRes != null)
                    {
                        var splitReservation = new BinInventoryReservation
                        {
                            InventoryAllocation = splitAllocation,
                            LocationInventoryBatchId = originalRes.LocationInventoryBatchId,
                            Status = nameof(InventoryStatus.RESERVED),
                            BinId = originalRes.BinId,
                            ReservedQty = (int)line.AllocatedQty,
                            PickedQty = (int)line.AllocatedQty,
                            Skuid = originalRes.Skuid,
                            OrderItemId = line.OrderItem.Id,
                            CreatedAt = context.Now,
                            IsSold = false
                        };
                        DbContext.BinInventoryReservations.Add(splitReservation);
                    }
                }
            }

            pickList.PickListItems.Add(pickListItem);
        }

        DbContext.PickLists.Add(pickList);
        context.PickLists.Add(pickList);
        context.Counters.PickListsCreated++;
        return pickList;
    }

    /// <summary>
    /// Whether the line with key <paramref name="current"/> needs a new pick list after the line with key
    /// <paramref name="previous"/> (null = no pick list yet).
    /// <para>Default mode: any change of drop location, storage type, priority, skill or cluster flag starts a new
    /// pick list (the behaviour before DEMO-5).</para>
    /// <para>DEMO-5 Cluster to Route (CR-03/CR-04): one pick list per cluster bin (From) that serves several drop-off
    /// points. A change of DropLocationId (route) or of order priority does NOT start a new pick list; a change of
    /// From bin, storage type, skill or cluster flag does.</para>
    /// In both modes a new pick list also starts when <paramref name="uniqueSkusInCurrent"/> (unique SKUs with this
    /// line added) exceeds <paramref name="maxUniqueSkus"/>. Weight limits are applied by <see cref="BuildPickListDrafts"/>.
    /// </summary>
    internal static bool ShouldStartNewPickList(
        PickListSplitKey? previous,
        PickListSplitKey current,
        int uniqueSkusInCurrent,
        int maxUniqueSkus,
        bool isClusterToRoute) =>
        ClusterToRouteRules.ShouldStartNewPickList(previous, current, uniqueSkusInCurrent, maxUniqueSkus, isClusterToRoute);

    /// <summary>
    /// DEMO-5 (CR-04 / AC-24): the drop-off points of one pick list, with the quantity for each, in first-seen order.
    /// </summary>
    internal static IReadOnlyList<DropOffPoint> SummarizeDropOffPoints(IEnumerable<(long? DropLocationId, decimal Quantity)> lines) =>
        ClusterToRouteRules.SummarizeDropOffPoints(lines);

    private static PickListSplitKey SplitKeyOf(PickListAllocationLineDraft line) => new(
        line.DropLocationId,
        line.StorageTypeId,
        line.Priority,
        line.SkillId,
        line.IsFromClusterBin,
        line.BinId);

    /// <param name="isClusterToRoute">DEMO-5: split per cluster bin instead of per drop location, so one pick list
    /// can serve several drop-off points (see <see cref="ShouldStartNewPickList"/>).</param>
    private static List<PickListDraft> BuildPickListDrafts(
        IReadOnlyList<PickListAllocationLineDraft> sortedLines,
        int maxUniqueSkus,
        bool isClusterToRoute = false)
    {
        var drafts = new List<PickListDraft>();
        PickListDraft? current = null;
        var currentUniqueSkus = new HashSet<long>();

        PickListSplitKey? currentKey = null;

        var effectiveMaxSkus = maxUniqueSkus > 0 ? maxUniqueSkus : 30;

        foreach (var line in sortedLines)
        {
            var remainingQty = line.AllocatedQty;

            // #PicklistWeight_New: Get item's unit weight (defaults to 0 if missing)
            var unitWeight = line.UnitWeight;

            while (remainingQty > 0)
            {
                // DEMO-5: one rule decides the split (key change or MaxUniqueSkus reached) in both modes.
                var uniqueSkusWithLine = currentUniqueSkus.Count + (currentUniqueSkus.Contains(line.SkuId) ? 0 : 1);
                var needNewPickList = current is null
                                      || ShouldStartNewPickList(currentKey, SplitKeyOf(line), uniqueSkusWithLine, effectiveMaxSkus, isClusterToRoute);

                var capacity = line.SkillCapacity;

                // #PicklistWeight_Old: Total quantity check
                // var currentTotalQty = current?.Lines.Sum(l => l.AllocatedQty) ?? 0;

                // #PicklistWeight_New: Total accumulated weight check
                var currentTotalWeight = current?.Lines.Sum(l => l.TotalWeight) ?? 0m;

                if (needNewPickList)
                {
                    current = new PickListDraft
                    {
                        DropLocationId = line.DropLocationId,
                        StorageTypeId = line.StorageTypeId,
                        Priority = line.Priority,
                        SkillId = line.SkillId,
                        IsFromClusterBin = line.IsFromClusterBin
                    };
                    drafts.Add(current);
                    currentUniqueSkus.Clear();
                    currentKey = SplitKeyOf(line);

                    // #PicklistWeight_Old:
                    // currentTotalQty = 0;

                    // #PicklistWeight_New:
                    currentTotalWeight = 0m;
                }

                decimal take;

                // #PicklistWeight_Old: Capacity check based on total quantity
                /*
                if (capacity > 0)
                {
                    var remainingCapacity = Math.Max(0, capacity - currentTotalQty);
                    if (remainingCapacity == 0)
                    {
                        current = new PickListDraft
                        {
                            DropLocationId = line.DropLocationId,
                            StorageTypeId = line.StorageTypeId,
                            Priority = line.Priority,
                            SkillId = line.SkillId,
                            IsFromClusterBin = line.IsFromClusterBin
                        };
                        drafts.Add(current);
                        currentUniqueSkus.Clear();
                        currentDrop = line.DropLocationId;
                        currentStorage = line.StorageTypeId;
                        currentPriority = line.Priority;
                        currentSkill = line.SkillId;
                        currentIsFromCluster = line.IsFromClusterBin;
                        remainingCapacity = capacity;
                    }

                    take = Math.Min(remainingQty, remainingCapacity);
                }
                else
                {
                    take = remainingQty;
                }
                */

                // #PicklistWeight_New: Capacity check based on total product weight (unitWeight = 0 skips weight constraint)
                if (capacity > 0 && unitWeight > 0)
                {
                    var remainingWeightCapacity = Math.Max(0m, capacity - currentTotalWeight);
                    var maxUnitsFit = Math.Floor(remainingWeightCapacity / unitWeight);

                    if (maxUnitsFit == 0 && current is not null && current.Lines.Count > 0)
                    {
                        current = new PickListDraft
                        {
                            DropLocationId = line.DropLocationId,
                            StorageTypeId = line.StorageTypeId,
                            Priority = line.Priority,
                            SkillId = line.SkillId,
                            IsFromClusterBin = line.IsFromClusterBin
                        };
                        drafts.Add(current);
                        currentUniqueSkus.Clear();
                        currentKey = SplitKeyOf(line);

                        remainingWeightCapacity = capacity;
                        maxUnitsFit = Math.Floor(remainingWeightCapacity / unitWeight);
                    }

                    var allowedUnits = Math.Max(1m, maxUnitsFit);
                    take = Math.Min(remainingQty, allowedUnits);
                }
                else
                {
                    take = remainingQty;
                }

                currentUniqueSkus.Add(line.SkuId);

                var chunkLine = new PickListAllocationLineDraft
                {
                    Order = line.Order,
                    OrderItem = line.OrderItem,
                    SkuId = line.SkuId,
                    RequestedQty = line.RequestedQty,
                    AllocatedQty = take,
                    Priority = line.Priority,
                    DropLocationId = line.DropLocationId,
                    StorageTypeId = line.StorageTypeId,
                    IsFromClusterBin = line.IsFromClusterBin,
                    InventoryAllocationId = line.InventoryAllocationId,
                    LocationBatchId = line.LocationBatchId,
                    BinId = line.BinId,
                    BatchId = line.BatchId,
                    InventoryStockId = line.InventoryStockId,
                    SkillId = line.SkillId,
                    SkillCapacity = line.SkillCapacity,
                    BinSequence = line.BinSequence,
                    ItemStatus = line.ItemStatus,
                    IsBulkPick = line.IsBulkPick,
                    ZoneId = line.ZoneId,
                    ZoneCode = line.ZoneCode
                };
                current!.Lines.Add(chunkLine);

                remainingQty -= take;
            }
        }

        return drafts;
    }
}
