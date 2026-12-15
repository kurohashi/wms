using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Wms.Domain.Entities;
using Wms.PickList.Application.Common;
using Wms.Domain.Enums;
using Wms.Persistence.DbContexts;
using Wms.PickList.Application.Dto;
using Wms.PickList.Application.Services.Allocation;

namespace Wms.PickList.Application.Services;

/// <summary>
/// Allocates pickable bin stock (FEFO) to order items, persists InventoryAllocation rows,
/// and increments LocationInventoryBatch.HoldQuantity for each allocated quantity.
/// Warehouse-level inventory is already deducted at order placement.
/// Which bins and batches are taken is decided by <see cref="CombineBinAllocationPlanner"/> (DEMO-3).
/// </summary>
public sealed class OrderInventoryAllocationService(
    WmsDbContextWrite dbContext,
    IOptions<PickListSettings>? settings = null)
{
    /// <summary>DEMO-5: PickListSettings.EnableClusterToRoute; when on, route orders may take cluster-bin stock.</summary>
    private readonly bool _enableClusterToRoute = settings?.Value?.EnableClusterToRoute ?? false;

    private sealed record BinStockRow(
        LocationInventoryBatch LocationBatch,
        long BinId,
        DateOnly? BatchExpiry,
        bool IsPickable,
        decimal AvailableQty,
        decimal AvailableQtyForNewOrders,
        decimal Velocity);

    public Task<AllocateOrderInventoryResult> AllocateAsync(long orderId, CancellationToken ct = default) =>
        AllocateAsync(orderId, allowClusterBins: _enableClusterToRoute, ct);

    /// <param name="orderId">The order to allocate.</param>
    /// <param name="allowClusterBins">DEMO-5 Cluster to Route: when true, cluster bins (IsClusterBased) may supply
    /// the stock of a route order. Routable bins are never used. False keeps the behaviour before DEMO-5.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<AllocateOrderInventoryResult> AllocateAsync(long orderId, bool allowClusterBins, CancellationToken ct = default)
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

        // DEMO-5: cluster bins only feed orders that are on an active route (same rule as Step3SelectDropZone).
        if (allowClusterBins)
        {
            allowClusterBins = await dbContext.RouteOrders
                .AnyAsync(
                    ro => ro.OrderId == orderId
                          && ro.IsActive == true
                          && ro.IsDeleted == false
                          && ro.Status != "COMPLETED",
                    ct);
        }

        // Get all pickable bin stock for the order's SKUs, ordered by FEFO (earliest expiry first)
        // locationinventorybatches.availablequantity - SUM(BinInventoryReservation.PickedQty)
        var binStockBySku = await LoadTrackedBinStockBySkuWithReservationsAsync(order.WarehouseId, skuIds, ct, allowClusterBins);

        if (binStockBySku.Count == 0)
            return new AllocateOrderInventoryResult(orderId, distinctOrderItems.Count, 0, SkippedAlreadyAllocated: false);

        var remainingByBatchId = binStockBySku.Values
            .SelectMany(rows => rows)
            .DistinctBy(row => row.LocationBatch.Id)
            .ToDictionary(
                row => row.LocationBatch.Id,
                row => row.AvailableQty);

        var bulkPickBySku = await LoadBulkPickBySkuAsync(skuIds, ct);
        var storageTypeByBinId = await LoadStorageTypeByBinIdAsync(binStockBySku, ct);

        var nowUtc = DateTime.UtcNow;
        var today = DateOnly.FromDateTime(nowUtc);
        var allocationsCreated = 0;
        var sequenceByOrderItem = new Dictionary<long, int>();
        var processedOrderItemIds = new HashSet<long>();

        foreach (var orderItem in distinctOrderItems)
        {
            if (orderItem.TotalItemQuantity <= 0 || !processedOrderItemIds.Add(orderItem.Id))
                continue;

            if (!binStockBySku.TryGetValue(orderItem.Sku, out var binStockRows) || binStockRows.Count == 0)
                continue;

            // DEMO-3: the Combine Bin Allocation engine chooses the bins and batches; this loop only writes them.
            var plan = PlanItem(
                binStockRows,
                (decimal)orderItem.TotalItemQuantity,
                bulkPickBySku.TryGetValue(orderItem.Sku, out var isBulkPick) && isBulkPick,
                storageTypeByBinId,
                remainingByBatchId,
                today);

            foreach (var line in plan.Lines)
            {
                var stockRow = binStockRows.First(row => row.LocationBatch.Id == line.RowKey);
                var locationBatchId = stockRow.LocationBatch.Id;
                var take = (int)line.Qty;

                if (!sequenceByOrderItem.TryGetValue(orderItem.Id, out var sequence))
                    sequence = 1;

                var inventories = new InventoryAllocation
                {
                    OrderItemId = orderItem.Id,
                    FromBin = stockRow.BinId,
                    LocationBatchId = locationBatchId,
                    BatchId = stockRow.LocationBatch.BatchId,
                    AllocatedQty = take,
                    InventoryStockId = 0,
                    StrategyUsed = nameof(PickStrategy.FEFO),
                    Sequence = sequence,
                    IsActive = true,
                    IsDeleted = false,
                    CreatedDate = nowUtc,
                    IsPickable = true
                };
                await dbContext.InventoryAllocations.AddAsync(inventories, ct);

                sequenceByOrderItem[orderItem.Id] = sequence + 1;
                //AddLocationBatchHoldQty(stockRow.LocationBatch, take, nowUtc);

                //add in new table BinInventoryReservation
                var binReservations = new BinInventoryReservation()
                {
                    InventoryAllocation = inventories,
                    LocationInventoryBatchId = locationBatchId,
                    Status = nameof(InventoryStatus.RESERVED),
                    BinId = stockRow.BinId,
                    ReservedQty = take,
                    PickedQty = take,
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

        var remainingByBatchId = binStockBySku.Values
            .SelectMany(rows => rows)
            .DistinctBy(row => row.LocationBatch.Id)
            .ToDictionary(
                row => row.LocationBatch.Id,
                row => row.AvailableQty);

        var bulkPickBySku = await LoadBulkPickBySkuAsync(skuIds, ct);
        var storageTypeByBinId = await LoadStorageTypeByBinIdAsync(binStockBySku, ct);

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

            if (!sequenceByOrderItem.TryGetValue(orderItem.Id, out var sequence))
                sequence = 1;

            // DEMO-3: the Combine Bin Allocation engine chooses the bins and batches; this loop only writes them.
            var plan = PlanItem(
                binStockRows,
                remaining,
                bulkPickBySku.TryGetValue(orderItem.Sku, out var isBulkPick) && isBulkPick,
                storageTypeByBinId,
                remainingByBatchId,
                today);

            foreach (var line in plan.Lines)
            {
                var stockRow = binStockRows.First(row => row.LocationBatch.Id == line.RowKey);
                var locationBatchId = stockRow.LocationBatch.Id;
                var take = (int)line.Qty;

                var inventory = new InventoryAllocation
                {
                    OrderItemId = orderItem.Id,
                    FromBin = stockRow.BinId,
                    LocationBatchId = locationBatchId,
                    BatchId = stockRow.LocationBatch.BatchId,
                    AllocatedQty = take,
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
                    ReservedQty = take,
                    PickedQty = take,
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
    /// DEMO-3: plans one order item with <see cref="CombineBinAllocationPlanner"/> (PRD "Combine Bin Allocation
    /// Strategy", section 4). Every stock row of the SKU becomes a candidate holding what earlier order items in this
    /// call left of it, floored to whole units because allocations are stored as whole units. The rule set comes from
    /// Product.IsBulkPick and the storage type of the SKU's bins (BA-03). The planned qty is then taken out of
    /// <paramref name="remainingByBatchId"/>, so the next order item cannot plan the same stock.
    /// </summary>
    private static PlanResult PlanItem(
        IReadOnlyList<BinStockRow> skuRows,
        decimal requiredQty,
        bool isBulkPick,
        IReadOnlyDictionary<long, Guid?> storageTypeByBinId,
        Dictionary<long, decimal> remainingByBatchId,
        DateOnly today)
    {
        var candidates = skuRows
            .DistinctBy(row => row.LocationBatch.Id)
            .Select(row => new CandidateBin(
                RowKey: row.LocationBatch.Id,
                BinId: row.BinId,
                BatchId: row.LocationBatch.BatchId ?? 0,
                BatchExpiry: row.BatchExpiry,
                AvailableQty: remainingByBatchId.TryGetValue(row.LocationBatch.Id, out var available) ? decimal.Floor(available) : 0m,
                IsPickingBin: row.IsPickable,
                Velocity: row.Velocity,
                StorageTypeId: storageTypeByBinId.TryGetValue(row.BinId, out var storageTypeId) ? storageTypeId : null))
            .ToList();

        var ruleSet = CombineBinAllocationPlanner.SelectRuleSet(
            isBulkPick,
            CombineBinAllocationPlanner.IsFrozenOrFresh(candidates));

        var plan = CombineBinAllocationPlanner.Plan(
            new PlanRequest(decimal.Floor(requiredQty), ruleSet, candidates, today));

        foreach (var line in plan.Lines)
            remainingByBatchId[line.RowKey] -= line.Qty;

        return plan;
    }

    /// <summary>
    /// BA-03: Product.IsBulkPick per SKU, read the same way as Step1LoadExistingAllocations.
    /// A SKU without a product row is not a bulk pick.
    /// </summary>
    private async Task<Dictionary<long, bool>> LoadBulkPickBySkuAsync(List<long> skuIds, CancellationToken ct)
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

        return bulkPickMap;
    }

    /// <summary>
    /// BA-03 / Q7: Bin.StorageTypeUuid (Chiller/Freezer, as Step3SelectDropZone reads it) of every candidate bin.
    /// </summary>
    private async Task<Dictionary<long, Guid?>> LoadStorageTypeByBinIdAsync(
        Dictionary<long, List<BinStockRow>> binStockBySku,
        CancellationToken ct)
    {
        var binIds = binStockBySku.Values
            .SelectMany(rows => rows)
            .Select(row => row.BinId)
            .Distinct()
            .ToList();

        return await dbContext.Bins
            .AsNoTracking()
            .Where(b => binIds.Contains(b.Id))
            .Select(b => new { b.Id, b.StorageTypeUuid })
            .ToDictionaryAsync(b => (long)b.Id, b => (Guid?)b.StorageTypeUuid, ct);
    }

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

    /// <param name="allowClusterBins">DEMO-5: include cluster bins (IsClusterBased). Routable bins stay excluded
    /// either way.</param>
    private async Task<Dictionary<long, List<BinStockRow>>> LoadTrackedBinStockBySkuWithReservationsAsync(
        long warehouseId, IReadOnlyCollection<long> skuIds, CancellationToken ct, bool allowClusterBins = false)
    {
        if (skuIds.Count == 0)
            return [];

        var skuIdsArray = skuIds.Distinct().ToArray();

        var binStockDetails = await dbContext.Database
            .SqlQuery<BinAvailableStockDetailDto>($"SELECT * FROM get_bin_available_stock_by_sku_list({skuIdsArray}, {warehouseId}, NULL::bigint[], false)")
            .ToListAsync(ct);

        if (binStockDetails.Count == 0)
            return [];

        // DEMO-3 velocity (Q4): LifeTimeSoldQty summed over the function's rows for the SKU and bin; missing is 0.
        var velocityBySkuBin = binStockDetails
            .GroupBy(d => (d.SkuId, d.BinId))
            .ToDictionary(
                g => g.Key,
                g => g.Sum(d => (decimal)d.LifeTimeSoldQty));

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
                        // DEMO-5: cluster bins only when allowClusterBins; routable bins never.
                        && (allowClusterBins || l.Location.IsClusterBased == false)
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

                var orderedBatches = binGroup
                    .DistinctBy(l => l.Id)
                    .OrderByDescending(l => l.Location!.IsPickable)
                    .ThenBy(l => l.Batch?.ExpiryDate ?? DateOnly.MaxValue);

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
                        velocityBySkuBin.TryGetValue((skuId, binId), out var velocity) ? velocity : 0m
                    ));
                }
            }

            if (rowsList.Count > 0)
            {
                result[skuId] = [.. rowsList
                    .OrderByDescending(b => b.IsPickable)
                    .ThenBy(b => b.BatchExpiry ?? DateOnly.MaxValue)
                    .ThenBy(b => b.AvailableQtyForNewOrders)];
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
