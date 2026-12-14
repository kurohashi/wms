namespace Wms.PickList.Application.Services.Allocation;

/// <summary>
/// One bin + batch row of sellable stock for a single SKU, as seen by the pure Combine Bin Allocation engine.
/// This type uses only the .NET base library so that it can be link-compiled into the test project.
/// </summary>
/// <param name="BinId">Bin (location) id the stock sits in. Last tie-break, ascending.</param>
/// <param name="BatchId">
/// Batch key of the stock row. In <c>OrderInventoryAllocationService</c> this is the
/// <c>LocationInventoryBatch.Id</c>, which is unique per bin and batch (the same key the
/// <c>get_bin_available_stock_by_sku_list</c> function returns as <c>BatchId</c>).
/// </param>
/// <param name="StorageTypeCode">Storage-type code of the bin (for example FROZEN or CHILLED); null for ambient bins.</param>
/// <param name="IsPickable">True for a picking bin (<c>Location.IsPickable</c>); false for a reserve (storage) bin.</param>
/// <param name="ExpiryDate">Batch expiry. Null means the batch does not expire and sorts after every dated batch.</param>
/// <param name="AvailableQty">Quantity still free for new orders in this bin and batch. Floored to whole units by the planner.</param>
public sealed record BinAllocationCandidate(
    long BinId,
    long BatchId,
    string? StorageTypeCode,
    bool IsPickable,
    DateOnly? ExpiryDate,
    decimal AvailableQty);
