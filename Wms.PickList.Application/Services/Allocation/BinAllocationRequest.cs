namespace Wms.PickList.Application.Services.Allocation;

/// <summary>Temperature class of a SKU, derived from the storage types of the bins that hold it.</summary>
public enum TemperatureClass
{
    Ambient,
    Frozen,
    Fresh
}

/// <summary>
/// What one order item needs from one SKU.
/// </summary>
/// <param name="SkuId">The SKU being allocated.</param>
/// <param name="RequiredQty">Quantity to allocate. Floored to whole units by the planner.</param>
/// <param name="IsBulk">
/// True to run the Bulk = 1 attempts (0, 1, 2, 3). Build it with
/// <see cref="CombineBinAllocationPlanner.UseBulkRules"/> so FROZEN / FRESH SKUs always use the Bulk = 0 rules (BA-03).
/// </param>
/// <param name="Temperature">Temperature class; drives the bin filter that runs before any attempt.</param>
public sealed record BinAllocationRequest(
    long SkuId,
    decimal RequiredQty,
    bool IsBulk,
    TemperatureClass Temperature);

/// <summary>
/// One planned allocation line: take <paramref name="Qty"/> from the candidate's bin and batch.
/// </summary>
/// <param name="Candidate">The bin + batch row the quantity comes from.</param>
/// <param name="Qty">Whole units to allocate; always greater than zero.</param>
/// <param name="BulkAttempt">The Bulk = 1 attempt (0 to 3) that produced the line, or null for the Bulk = 0 rules.</param>
/// <param name="StrategyCode">Code stored in <c>InventoryAllocation.StrategyUsed</c>, from <see cref="AllocationStrategyCodes.For"/>.</param>
public sealed record PlannedBinAllocation(
    BinAllocationCandidate Candidate,
    int Qty,
    int? BulkAttempt,
    string StrategyCode);

/// <summary>
/// Configuration for the Combine Bin Allocation engine, mapped from <c>PickListSettings</c>.
/// Storage-type codes are compared case-insensitively (OrdinalIgnoreCase).
/// </summary>
/// <param name="FrozenStorageTypeCodes">Bin storage-type codes that hold frozen stock.</param>
/// <param name="FreshStorageTypeCodes">Bin storage-type codes that hold fresh / chilled stock.</param>
/// <param name="FreshMinRemainingShelfLifeDays">Fresh batches expiring before today + this many days are not allocated.</param>
public sealed record CombineBinAllocationOptions(
    IReadOnlyCollection<string> FrozenStorageTypeCodes,
    IReadOnlyCollection<string> FreshStorageTypeCodes,
    int FreshMinRemainingShelfLifeDays);
