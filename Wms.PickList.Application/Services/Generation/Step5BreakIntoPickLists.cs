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
    /// Only Bulk = 1 items (BC-03). Full Bin Only drops bin+SKU groups the run does not empty (BC-02). Lines are
    /// sorted by bin, chunked by cluster capacity (max distinct orders per pick list), then split by skill (zone)
    /// and skill weight capacity through the existing <see cref="BuildPickListDrafts"/> (BC-05).
    /// One PickListItem is still created per order item, so every allocation stays traceable to its order.
    /// </summary>
    private async Task ExecuteCombinedAsync(PickListGenerationContext context, CancellationToken ct)
    {
        var bulkOrderItemIds = context.OrderItemDrafts
            .Where(d => d.IsBulkPick)
            .Select(d => d.OrderItem.Id)
            .ToHashSet();

        var allLines = context.AllocationLines.Select(l => new CombinedLine(l)).ToList();
        var bulkLines = allLines.Where(l => bulkOrderItemIds.Contains(l.Draft.OrderItem.Id)).ToList();

        var stockOnHand = context.BinAllocationMode == BinAllocationModeEnum.FullBinOnly
            ? await LoadStockOnHandAsync(context.WarehouseId, bulkLines.Select(l => l.Draft).ToList(), ct)
            : new Dictionary<(long BinId, long SkuId), decimal>();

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

        var chunks = ClusterBinCombiner.ChunkByOrderCapacity(
            ClusterBinCombiner.SortByBin(keptLines),
            context.ClusterCapacity);

        foreach (var chunk in chunks)
        {
            // One combined pick list per chunk: one cluster drop location (the first cluster bin Step 3 chose for
            // the chunk, null when none was free - BC-08) and the most urgent priority of its orders.
            var dropLocationId = chunk.Select(l => l.Draft.DropLocationId).FirstOrDefault(d => d.HasValue);
            var priority = chunk.Min(l => l.Draft.Priority);
            var combinedLines = chunk.Select(l => WithCombinedKey(l.Draft, dropLocationId, priority)).ToList();

            foreach (var draft in BuildPickListDrafts(combinedLines, context.MaxUniqueSkus))
            {
                var pickList = await PersistPickListAsync(context, draft, allocationsById, ct);
                if (pickList is not null)
                    pickList.PickListType = PickListTypeEnum.PickingToCluster;
            }
        }

        if (context.ShortPickOrderItems is not null || context.PickLists.Count == 0)
            return;

        var allocatedOrderItemIds = context.PickLists
            .SelectMany(p => p.PickListItems)
            .Select(i => i.OrderItemId)
            .Where(id => id.HasValue)
            .Select(id => id!.Value)
            .ToHashSet();

        foreach (var order in context.Orders)
        {
            if (!order.WmsOrderItems.Any(i => allocatedOrderItemIds.Contains(i.Id)))
                continue;

            // An order with items left out of this run (not allocated, not bulk, or a partial bin under
            // Full Bin Only) is only partly covered: leave it open so a later run can pick up the rest.
            if (!order.WmsOrderItems.All(i => allocatedOrderItemIds.Contains(i.Id)))
                context.OrdersWithExcludedLines.Add(order.Id);

            if (context.OrdersWithExcludedLines.Contains(order.Id))
                continue;

            order.IsPicklistCreated = true;
            order.UpdatedAt = context.Now;
            context.Counters.OrdersMarkedGenerated++;
        }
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
        ItemStatus = line.ItemStatus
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
                    allocation.AllocatedQty = (int)line.AllocatedQty;
                    allocation.Sequence = sequence++;
                    allocation.ModifiedDate = context.Now;
                    pickListItem.InventoryAllocations.Add(allocation);

                    var reservation = allocation.BinInventoryReservations.FirstOrDefault();
                    if (reservation != null)
                    {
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
                        OrderItemId = allocation.OrderItemId,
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
                            OrderItemId = originalRes.OrderItemId,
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

    private static List<PickListDraft> BuildPickListDrafts(IReadOnlyList<PickListAllocationLineDraft> sortedLines, int maxUniqueSkus)
    {
        var drafts = new List<PickListDraft>();
        PickListDraft? current = null;
        var currentUniqueSkus = new HashSet<long>();

        long? currentDrop = null;
        Guid? currentStorage = null;
        int? currentPriority = null;
        long? currentSkill = null;
        bool? currentIsFromCluster = null;

        var effectiveMaxSkus = maxUniqueSkus > 0 ? maxUniqueSkus : 30;

        foreach (var line in sortedLines)
        {
            var remainingQty = line.AllocatedQty;

            // #PicklistWeight_New: Get item's unit weight (defaults to 0 if missing)
            var unitWeight = line.UnitWeight;

            while (remainingQty > 0)
            {
                var keyChanged = current is null
                                 || line.DropLocationId != currentDrop
                                 || line.StorageTypeId != currentStorage
                                 || line.Priority != currentPriority
                                 || line.SkillId != currentSkill
                                 || line.IsFromClusterBin != currentIsFromCluster;

                var skuLimitExceeded = current is not null
                                      && !currentUniqueSkus.Contains(line.SkuId)
                                      && currentUniqueSkus.Count >= effectiveMaxSkus;

                var capacity = line.SkillCapacity;

                // #PicklistWeight_Old: Total quantity check
                // var currentTotalQty = current?.Lines.Sum(l => l.AllocatedQty) ?? 0;

                // #PicklistWeight_New: Total accumulated weight check
                var currentTotalWeight = current?.Lines.Sum(l => l.TotalWeight) ?? 0m;

                var needNewPickList = keyChanged || skuLimitExceeded;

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
                    currentDrop = line.DropLocationId;
                    currentStorage = line.StorageTypeId;
                    currentPriority = line.Priority;
                    currentSkill = line.SkillId;
                    currentIsFromCluster = line.IsFromClusterBin;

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
                        currentDrop = line.DropLocationId;
                        currentStorage = line.StorageTypeId;
                        currentPriority = line.Priority;
                        currentSkill = line.SkillId;
                        currentIsFromCluster = line.IsFromClusterBin;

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
                    ItemStatus = line.ItemStatus
                };
                current!.Lines.Add(chunkLine);

                remainingQty -= take;
            }
        }

        return drafts;
    }
}
