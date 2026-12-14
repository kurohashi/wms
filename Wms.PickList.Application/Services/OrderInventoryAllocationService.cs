using Microsoft.EntityFrameworkCore;
using Wms.Domain.Entities;
using Wms.Domain.Enums;
using Wms.Persistence.DbContexts;
using Wms.PickList.Application.Dto;
using Wms.PickList.Application.Services.Allocation;

namespace Wms.PickList.Application.Services;

/// <summary>
/// Allocates pickable bin stock (FEFO) to order items, persists InventoryAllocation rows,
/// and increments LocationInventoryBatch.HoldQuantity for each allocated quantity.
/// Warehouse-level inventory is already deducted at order placement.
/// </summary>
public sealed class OrderInventoryAllocationService(WmsDbContextWrite dbContext)
{
    private sealed record BinStockRow(
        LocationInventoryBatch LocationBatch,
        long BinId,
        DateOnly? BatchExpiry,
        bool IsPickable,
        decimal AvailableQty,
        decimal AvailableQtyForNewOrders,
        decimal Velocity);

    public async Task<AllocateOrderInventoryResult> AllocateAsync(long orderId, CancellationToken ct = default)
    {
        var order = await dbContext.WmsOrders
            .Include(o => o.WmsOrderItems)
            .FirstOrDefaultAsync(o => o.Id == orderId, ct);

        if (order is null)
            return new AllocateOrderInventoryResult(orderId, 0, 0, SkippedAlreadyAllocated: false);

        var distinctOrderItems = order.WmsOrderItems.DistinctBy(i => i.Id).ToList();
        var orderItemIds = distinctOrderItems.Select(i => i.Id).ToList();
        var hasExistingAllocations = await dbContext.InventoryAllocations
            .AnyAsync(
                a => a.OrderItemId != null
                     && orderItemIds.Contains(a.OrderItemId)
                     && a.IsDeleted != true,
                ct);

        if (hasExistingAllocations)
            return new AllocateOrderInventoryResult(orderId, 0, 0, SkippedAlreadyAllocated: true);

        var skuIds = distinctOrderItems.Select(i => i.Sku).Distinct().ToList();

        // Get all pickable bin stock for the order's SKUs, ordered by FEFO (earliest expiry first)
        // locationinventorybatches.availablequantity - SUM(BinInventoryReservation.PickedQty)
        var binStockBySku = await LoadTrackedBinStockBySkuWithReservationsAsync(order.WarehouseId, skuIds, ct);

        if (binStockBySku.Count == 0)
            return new AllocateOrderInventoryResult(orderId, distinctOrderItems.Count, 0, SkippedAlreadyAllocated: false);

        var remainingByBatchId = BuildRemainingByBatchId(binStockBySku);
        var ruleSetBySku = await LoadRuleSetsBySkuAsync(skuIds, binStockBySku, ct);

        var nowUtc = DateTime.UtcNow;
        var today = DateOnly.FromDateTime(nowUtc);
        var allocationsCreated = 0;
        var processedOrderItemIds = new HashSet<long>();

        // Plan every order item before adding any entity, so an engine error leaves the change tracker untouched.
        var plannedItems = new List<(WmsOrderItem OrderItem, List<BinStockRow> Rows, PlanResult Plan)>();

        foreach (var orderItem in distinctOrderItems)
        {
            if (orderItem.TotalItemQuantity <= 0 || !processedOrderItemIds.Add(orderItem.Id))
                continue;

            if (!binStockBySku.TryGetValue(orderItem.Sku, out var binStockRows) || binStockRows.Count == 0)
                continue;

            var ruleSet = ruleSetBySku.TryGetValue(orderItem.Sku, out var skuRuleSet) ? skuRuleSet : AllocationRuleSet.Standard;
            var plan = PlanItemAllocation(binStockRows, remainingByBatchId, (decimal)orderItem.TotalItemQuantity, ruleSet, today);
            plannedItems.Add((orderItem, binStockRows, plan));
        }

        foreach (var (orderItem, binStockRows, plan) in plannedItems)
        {
            var sequence = 1;

            foreach (var line in plan.Lines)
            {
                var stockRow = binStockRows.FirstOrDefault(r => r.LocationBatch.Id == line.RowId);
                var allocatedQty = (int)line.Qty;
                if (stockRow is null || allocatedQty <= 0)
                    continue;

                var locationBatchId = stockRow.LocationBatch.Id;

                var inventories = new InventoryAllocation
                {
                    OrderItemId = orderItem.Id,
                    FromBin = stockRow.BinId,
                    LocationBatchId = locationBatchId,
                    BatchId = stockRow.LocationBatch.BatchId,
                    AllocatedQty = allocatedQty,
                    InventoryStockId = 0,
                    StrategyUsed = nameof(PickStrategy.FEFO),
                    Sequence = sequence,
                    IsActive = true,
                    IsDeleted = false,
                    CreatedDate = nowUtc,
                    IsPickable = true
                };
                await dbContext.InventoryAllocations.AddAsync(inventories, ct);

                sequence++;
                //AddLocationBatchHoldQty(stockRow.LocationBatch, take, nowUtc);

                //add in new table BinInventoryReservation
                var binReservations = new BinInventoryReservation()
                {
                    InventoryAllocation = inventories,
                    LocationInventoryBatchId = locationBatchId,
                    Status = nameof(InventoryStatus.RESERVED),
                    BinId = stockRow.BinId,
                    ReservedQty = allocatedQty,
                    PickedQty = allocatedQty,
                    Skuid = orderItem.Sku,
                    OrderItemId = orderItem.Id,
                    CreatedAt = nowUtc,
                    IsSold = false
                };
                await dbContext.BinInventoryReservations.AddAsync(binReservations, ct);

                allocationsCreated++;
            }
        }

        if (allocationsCreated > 0)
        {
            order.OrderStatus = nameof(WmsOrderStatusEnum.INVENTORY_ALLOCATED);
            await dbContext.SaveChangesAsync(ct);
        }

        return new AllocateOrderInventoryResult(
            orderId,
            distinctOrderItems.Count,
            allocationsCreated,
            SkippedAlreadyAllocated: false);
    }

    /// <summary>
    /// Releases inventory allocations for an order by deleting all associated
    /// BinInventoryReservation and InventoryAllocation entries, and reverting the order status to PENDING.
    /// </summary>
    public async Task<ReleaseOrderInventoryResult> ReleaseInventoryAsync(long orderId, CancellationToken ct = default)
    {
        var order = await dbContext.WmsOrders
            .Include(o => o.WmsOrderItems)
            .FirstOrDefaultAsync(o => o.Id == orderId, ct);

        if (order is null)
            return new ReleaseOrderInventoryResult(orderId, 0, 0, SkippedNotAllocated: false);

        var distinctOrderItems = order.WmsOrderItems.DistinctBy(i => i.Id).ToList();
        var orderItemIds = distinctOrderItems.Select(i => i.Id).ToList();

        var allocations = await dbContext.InventoryAllocations
            .Where(a => a.OrderItemId != null && orderItemIds.Contains(a.OrderItemId))
            .ToListAsync(ct);

        var allocationIds = allocations.Select(a => a.Id).ToList();

        var reservations = await dbContext.BinInventoryReservations
            .Where(r => (r.OrderItemId != null && orderItemIds.Contains(r.OrderItemId))
                     || allocationIds.Contains(r.InventoryAllocationId))
            .ToListAsync(ct);

        if (allocations.Count == 0 && reservations.Count == 0)
        {
            return new ReleaseOrderInventoryResult(orderId, distinctOrderItems.Count, 0, SkippedNotAllocated: true);
        }

        if (reservations.Count > 0)
        {
            dbContext.BinInventoryReservations.RemoveRange(reservations);
        }

        if (allocations.Count > 0)
        {
            dbContext.InventoryAllocations.RemoveRange(allocations);
        }

        if (string.Equals(order.OrderStatus, nameof(WmsOrderStatusEnum.INVENTORY_ALLOCATED), StringComparison.OrdinalIgnoreCase))
        {
            var nowUtc = DateTime.UtcNow;
            order.OrderStatus = nameof(WmsOrderStatusEnum.PENDING);
            order.UpdatedAt = nowUtc;
            order.UpdatedDate = nowUtc;
        }

        await dbContext.SaveChangesAsync(ct);

        return new ReleaseOrderInventoryResult(
            orderId,
            distinctOrderItems.Count,
            allocations.Count > 0 ? allocations.Count : reservations.Count,
            SkippedNotAllocated: false);
    }

    public async Task<ReleaseOrderInventoryResult> ReleaseInventory(long orderId, CancellationToken ct = default) =>
        await ReleaseInventoryAsync(orderId, ct);

    public async Task<ReleaseOrderInventoryResult> ReleaseAsync(long orderId, CancellationToken ct = default) =>
        await ReleaseInventoryAsync(orderId, ct);

    /// <summary>
    /// Allocates any remaining shortfall for short-pick order items that is not already covered by unlinked allocations.
    /// </summary>
    public async Task<int> AllocateShortfallAsync(long warehouseId, IReadOnlyList<WmsOrderItem> orderItems, CancellationToken ct = default)
    {
        if (orderItems.Count == 0)
            return 0;

        var distinctOrderItems = orderItems.DistinctBy(i => i.Id).ToList();
        var orderItemIds = distinctOrderItems.Select(i => i.Id).ToList();
        // var unlinkedQtyByOrderItem = await dbContext.InventoryAllocations
        //     .Where(a => a.OrderItemId != null
        //                 && orderItemIds.Contains(a.OrderItemId)
        //                 && a.PickListItemId == null
        //                 && a.IsDeleted != true
        //                 && a.IsActive != false)
        //     .GroupBy(a => a.OrderItemId)
        //     .Select(g => new { OrderItemId = g.Key, Qty = g.Sum(a => a.AllocatedQty) })
        //     .ToDictionaryAsync(x => x.OrderItemId, x => x.Qty, ct);

        var skuIds = distinctOrderItems.Select(i => i.Sku).Distinct().ToList();
        var binStockBySku = await LoadTrackedBinStockBySkuWithReservationsAsync(warehouseId, skuIds, ct);

        if (binStockBySku.Count == 0)
            return 0;

        var remainingByBatchId = BuildRemainingByBatchId(binStockBySku);
        var ruleSetBySku = await LoadRuleSetsBySkuAsync(skuIds, binStockBySku, ct);

        var nowUtc = DateTime.UtcNow;
        var today = DateOnly.FromDateTime(nowUtc);
        var allocationsCreated = 0;
        var sequenceByOrderItem = await dbContext.InventoryAllocations
            .Where(a => a.OrderItemId != null
                        && orderItemIds.Contains(a.OrderItemId)
                        && a.IsDeleted != true)
            .GroupBy(a => a.OrderItemId)
            .Select(g => new { OrderItemId = g.Key, NextSequence = g.Max(a => a.Sequence ?? 0) + 1 })
            .ToDictionaryAsync(x => x.OrderItemId, x => x.NextSequence, ct);
        var processedOrderItemIds = new HashSet<long>();

        // Plan every order item before adding any entity, so an engine error leaves the change tracker untouched.
        var plannedItems = new List<(WmsOrderItem OrderItem, List<BinStockRow> Rows, PlanResult Plan)>();

        foreach (var orderItem in distinctOrderItems)
        {
            if (!processedOrderItemIds.Add(orderItem.Id))
                continue;


            var targetQty = (decimal)((orderItem.Status == "Done" ? (
                            orderItem.PickedQuantity < orderItem.TotalItemQuantity ? (
                                orderItem.TotalItemQuantity - orderItem.PickedQuantity
                            ) : orderItem.PickedQuantity == orderItem.TotalItemQuantity && orderItem.ConfirmedQuantity < orderItem.TotalItemQuantity
                                ? (orderItem.TotalItemQuantity - orderItem.ConfirmedQuantity) : 0
                        ) : 0) ?? 0);

            if (targetQty <= 0)
                continue;

            //unlinkedQtyByOrderItem.TryGetValue(orderItem.Id, out var existingUnlinkedQty);
            //var remaining = targetQty - existingUnlinkedQty;

            var remaining = targetQty;

            if (remaining <= 0)
                continue;

            if (!binStockBySku.TryGetValue(orderItem.Sku, out var binStockRows) || binStockRows.Count == 0)
                continue;

            var ruleSet = ruleSetBySku.TryGetValue(orderItem.Sku, out var skuRuleSet) ? skuRuleSet : AllocationRuleSet.Standard;
            var plan = PlanItemAllocation(binStockRows, remainingByBatchId, remaining, ruleSet, today);
            plannedItems.Add((orderItem, binStockRows, plan));
        }

        foreach (var (orderItem, binStockRows, plan) in plannedItems)
        {
            if (!sequenceByOrderItem.TryGetValue(orderItem.Id, out var sequence))
                sequence = 1;

            foreach (var line in plan.Lines)
            {
                var stockRow = binStockRows.FirstOrDefault(r => r.LocationBatch.Id == line.RowId);
                var allocatedQty = (int)line.Qty;
                if (stockRow is null || allocatedQty <= 0)
                    continue;

                var locationBatchId = stockRow.LocationBatch.Id;

                var inventory = new InventoryAllocation
                {
                    OrderItemId = orderItem.Id,
                    FromBin = stockRow.BinId,
                    LocationBatchId = locationBatchId,
                    BatchId = stockRow.LocationBatch.BatchId,
                    AllocatedQty = allocatedQty,
                    InventoryStockId = 0,
                    StrategyUsed = nameof(PickStrategy.FEFO),
                    Sequence = sequence,
                    IsActive = true,
                    IsDeleted = false,
                    CreatedDate = nowUtc,
                    IsPickable = true
                };

                await dbContext.InventoryAllocations.AddAsync(inventory, ct);

                sequence++;
                sequenceByOrderItem[orderItem.Id] = sequence;

                allocationsCreated++;

                // Add in table BinInventoryReservation
                var binReservation = new BinInventoryReservation
                {
                    InventoryAllocation = inventory,
                    LocationInventoryBatchId = locationBatchId,
                    Status = nameof(InventoryStatus.RESERVED),
                    BinId = stockRow.BinId,
                    ReservedQty = allocatedQty,
                    PickedQty = allocatedQty,
                    Skuid = orderItem.Sku,
                    OrderItemId = orderItem.Id,
                    CreatedAt = nowUtc,
                    IsSold = false
                };
                await dbContext.BinInventoryReservations.AddAsync(binReservation, ct);
            }
        }

        if (allocationsCreated > 0)
            await dbContext.SaveChangesAsync(ct);

        return allocationsCreated;
    }

    /// <summary>
    /// Plans one order item with the Combine Bin Allocation engine. Each row becomes a candidate with what is still
    /// free after earlier order items in this call (floored to whole units); the planned qty is then taken out of
    /// <paramref name="remainingByBatchId"/> so the next order item cannot plan the same stock.
    /// </summary>
    private static PlanResult PlanItemAllocation(
        IReadOnlyList<BinStockRow> skuRows,
        Dictionary<long, decimal> remainingByBatchId,
        decimal requiredQty,
        AllocationRuleSet ruleSet,
        DateOnly today)
    {
        var candidates = new List<CandidateBin>();
        var seenRowIds = new HashSet<long>();

        foreach (var row in skuRows)
        {
            long rowId = row.LocationBatch.Id;
            if (!seenRowIds.Add(rowId) || !remainingByBatchId.TryGetValue(rowId, out var remaining))
                continue;

            var availableQty = decimal.Floor(remaining);
            if (availableQty <= 0)
                continue;

            candidates.Add(new CandidateBin(
                RowId: rowId,
                BinId: row.BinId,
                BatchId: row.LocationBatch.BatchId ?? 0,
                BatchExpiry: row.BatchExpiry,
                AvailableQty: availableQty,
                IsPickingBin: row.IsPickable,
                Velocity: row.Velocity));
        }

        var result = CombineBinAllocationPlanner.Plan(
            new PlanRequest(decimal.Floor(requiredQty), ruleSet, candidates, today));

        foreach (var line in result.Lines)
            remainingByBatchId[line.RowId] -= line.Qty;

        return result;
    }

    private static Dictionary<long, decimal> BuildRemainingByBatchId(Dictionary<long, List<BinStockRow>> binStockBySku)
    {
        var remainingByBatchId = new Dictionary<long, decimal>();
        foreach (var row in binStockBySku.Values.SelectMany(rows => rows))
            remainingByBatchId.TryAdd(row.LocationBatch.Id, row.AvailableQty);

        return remainingByBatchId;
    }

    /// <summary>
    /// BA-03: picks the rule set per SKU from Product.IsBulkPick (read as in Step1LoadExistingAllocations) and
    /// <see cref="IsTemperatureControlled"/>. A SKU without a product row is treated as IsBulkPick = false.
    /// </summary>
    private async Task<Dictionary<long, AllocationRuleSet>> LoadRuleSetsBySkuAsync(
        List<long> skuIds,
        Dictionary<long, List<BinStockRow>> rowsBySku,
        CancellationToken ct)
    {
        var products = await dbContext.Products
            .AsNoTracking()
            .Where(p => skuIds.Contains(p.Sku))
            .Select(p => new { p.Sku, p.IsBulkPick })
            .ToListAsync(ct);

        var bulkPickMap = new Dictionary<long, bool>();
        foreach (var p in products)
        {
            if (p.Sku > 0)
                bulkPickMap[p.Sku] = p.IsBulkPick;
        }

        var binIds = rowsBySku.Values
            .SelectMany(rows => rows)
            .Select(row => row.BinId)
            .Distinct()
            .ToList();

        var bins = await dbContext.Bins
            .AsNoTracking()
            .Where(b => binIds.Contains(b.Id))
            .ToListAsync(ct);

        var binsById = new Dictionary<long, Bin>();
        foreach (var bin in bins)
            binsById[bin.Id] = bin;

        var ruleSetBySku = new Dictionary<long, AllocationRuleSet>();
        foreach (var (skuId, rows) in rowsBySku)
        {
            var isBulkPick = bulkPickMap.TryGetValue(skuId, out var isBulk) && isBulk;
            ruleSetBySku[skuId] = CombineBinAllocationPlanner.SelectRuleSet(isBulkPick, IsTemperatureControlled(rows, binsById));
        }

        return ruleSetBySku;
    }

    /// <summary>
    /// Q7, the single FROZEN/FRESH rule: a SKU is temperature controlled when any of its candidate bins has a storage
    /// type (Bin.StorageTypeUuid is set). This is the only place that reads Bin.StorageTypeUuid.
    /// </summary>
    private static bool IsTemperatureControlled(IEnumerable<BinStockRow> skuRows, IReadOnlyDictionary<long, Bin> binsById) =>
        skuRows.Any(row => binsById.TryGetValue(row.BinId, out var bin)
                           && bin.StorageTypeUuid is Guid storageTypeUuid
                           && storageTypeUuid != Guid.Empty);

    private static void AddLocationBatchHoldQty(
        LocationInventoryBatch locationBatch,
        decimal allocatedQty,
        DateTime lastUpdatedUtc)
    {
        locationBatch.HoldQuantity += allocatedQty;
        locationBatch.LastUpdated = lastUpdatedUtc;
    }

    private static DateTime ToUnspecifiedUtcNow() =>
        DateTime.SpecifyKind(DateTime.UtcNow, DateTimeKind.Unspecified);


    //NOTE: Find the bin and batch for the sku, then sort by isPickable and batch expiry
    // private async Task<Dictionary<long, List<BinStockRow>>> LoadTrackedBinStockBySkuAsync(
    //     long warehouseId,
    //     IReadOnlyCollection<long> skuIds,
    //     CancellationToken ct)
    // {
    //     if (skuIds.Count == 0)
    //         return [];

    //     var stockRows = await dbContext.LocationInventoryBatches
    //         .Include(l => l.Batch)
    //         .Include(l => l.Location)
    //         .Where(l => l.WarehouseId == warehouseId
    //                     && l.SkuId != null && !l.IsDeleted
    //                     && skuIds.Contains(l.SkuId.Value)
    //                     && (l.AvailableQty) > 0
    //                     && l.Batch != null
    //                     && l.Batch.IsActive == true
    //                     && l.Batch.IsDeleted == false
    //                     && l.Location != null
    //                     && l.Location.IsActive == true
    //                     && l.Location.IsDeleted == false
    //                     && l.Location.IsPickable == true)
    //         .ToListAsync(ct);

    //     return stockRows.GroupBy(l => l.SkuId!.Value)
    //         .ToDictionary(
    //             g => g.Key,
    //             g => g
    //                 .Select(l => new BinStockRow(
    //                     l,
    //                     l.LocationId,
    //                     l.Batch?.ExpiryDate,
    //                     l.Location!.IsPickable))
    //                 .OrderByDescending(b => b.IsPickable)
    //                 .ThenBy(b => b.BatchExpiry ?? DateOnly.MaxValue)
    //                 .ToList());
    // }

    private async Task<Dictionary<long, List<BinStockRow>>> LoadTrackedBinStockBySkuWithReservationsAsync(
        long warehouseId, IReadOnlyCollection<long> skuIds, CancellationToken ct)
    {
        if (skuIds.Count == 0)
            return [];

        var skuIdsArray = skuIds.Distinct().ToArray();

        var binStockDetails = await dbContext.Database
            .SqlQuery<BinAvailableStockDetailDto>($"SELECT * FROM get_bin_available_stock_by_sku_list({skuIdsArray}, {warehouseId}, NULL::bigint[], false)")
            .ToListAsync(ct);

        if (binStockDetails.Count == 0)
            return [];

        // Velocity (Q4): LifeTimeSoldQty of the SKU in the bin, taken from the unfiltered rows. The function repeats
        // the same per-SKU-and-bin value on every batch row, so Max is used rather than Sum. Missing means 0.
        var velocityBySkuBin = binStockDetails
            .GroupBy(d => (d.SkuId, d.BinId))
            .ToDictionary(
                g => g.Key,
                g => g.Max(d => (decimal)d.LifeTimeSoldQty));

        var availableBinDetails = binStockDetails
            .Where(b => b.AvailableQtyForNewOrders > 0)
            .ToList();

        if (availableBinDetails.Count == 0)
            return [];

        var availableBinIds = availableBinDetails
            .Select(b => b.BinId)
            .Distinct()
            .ToList();

        var availableBatchIds = availableBinDetails
            .Select(b => b.BatchId)
            .Distinct()
            .ToList();

        var today = DateOnly.FromDateTime(DateTime.UtcNow);

        var stockRows = await dbContext.LocationInventoryBatches
            .Include(l => l.Batch)
            .Include(l => l.Location)
            .Where(l => l.WarehouseId == warehouseId
                        && l.SkuId != null
                        && skuIds.Contains(l.SkuId.Value)
                        && availableBinIds.Contains(l.LocationId)
                        && availableBatchIds.Contains(l.Id)
                        && l.Batch != null
                        && l.Batch.IsActive == true
                        && l.Batch.IsDeleted == false
                        && (l.Batch.ExpiryDate == null || l.Batch.ExpiryDate >= today)
                        && l.Location != null
                        && l.Location.IsActive == true
                        && l.Location.IsClusterBased == false
                        && l.Location.IsRoutable == false
                        && l.Location.IsDeleted == false)
            .ToListAsync(ct);

        var uniqeBinIds = stockRows.Select(l => l.LocationId).Distinct().ToList();

        var binsWithSellableZones = await dbContext.Bins.Include(b => b.Aisle).ThenInclude(x => x.Zone)
            .Where(b => uniqeBinIds.Contains(b.Id)
            && b.Aisle.IsActive == true && b.Aisle.IsDeleted == false
            && b.Aisle.Zone.IsActive == true && b.Aisle.Zone.IsDeleted == false
            && b.Aisle.Zone.ZoneType == nameof(ZoneTypeEnum.Sellable))
            .Select(b => b.Id)
            .ToListAsync(ct);

        stockRows = stockRows.Where(l => binsWithSellableZones.Contains(l.LocationId)).ToList();

        var binStockQtyMap = availableBinDetails
            .GroupBy(b => (b.SkuId, b.BinId))
            .ToDictionary(
                g => g.Key,
                g => g.Sum(b => (decimal)b.AvailableQtyForNewOrders));

        var result = new Dictionary<long, List<BinStockRow>>();

        foreach (var skuGroup in stockRows.GroupBy(l => l.SkuId!.Value))
        {
            var skuId = skuGroup.Key;
            var rowsList = new List<BinStockRow>();

            foreach (var binGroup in skuGroup.GroupBy(l => l.LocationId))
            {
                var binId = binGroup.Key;
                if (!binStockQtyMap.TryGetValue((skuId, binId), out var binAvailableForNewOrders) || binAvailableForNewOrders <= 0)
                    continue;

                var remainingBinAvailable = binAvailableForNewOrders;
                var velocity = velocityBySkuBin.TryGetValue((skuId, binId), out var binVelocity) ? binVelocity : 0m;

                var orderedBatches = binGroup
                    .DistinctBy(l => l.Id)
                    .OrderBy(l => l.Batch?.ExpiryDate ?? DateOnly.MaxValue)
                    .ThenBy(l => l.Id);

                foreach (var l in orderedBatches)
                {
                    if (remainingBinAvailable <= 0)
                        break;

                    var batchAvailable = Math.Min(l.AvailableQty, remainingBinAvailable);
                    if (batchAvailable <= 0)
                        continue;

                    remainingBinAvailable -= batchAvailable;

                    rowsList.Add(new BinStockRow(
                        l,
                        l.LocationId,
                        l.Batch?.ExpiryDate,
                        l.Location!.IsPickable,
                        batchAvailable,
                        binAvailableForNewOrders,
                        velocity
                    ));
                }
            }

            if (rowsList.Count > 0)
            {
                // Deterministic input order only; FEFO and the bin rules are applied by CombineBinAllocationPlanner.
                result[skuId] = [.. rowsList
                    .OrderBy(b => b.BatchExpiry ?? DateOnly.MaxValue)
                    .ThenBy(b => b.BinId)
                    .ThenBy(b => b.LocationBatch.Id)];
            }
        }

        return result;
    }
}

public sealed record AllocateOrderInventoryResult(
    long OrderId,
    int OrderItemsProcessed,
    int AllocationsCreated,
    bool SkippedAlreadyAllocated);

public sealed record ReleaseOrderInventoryResult(
    long OrderId,
    int OrderItemsProcessed,
    int AllocationsReleased,
    bool SkippedNotAllocated);
