namespace Wms.PickList.Allocation.Tests;

/// <summary>Builders shared by the allocation engine tests.</summary>
internal static class TestData
{
    public const long SkuId = 1001;

    public static readonly DateOnly Today = new(2026, 12, 14);

    public static readonly CombineBinAllocationOptions Options = new(
        FrozenStorageTypeCodes: ["FROZEN", "FREEZER"],
        FreshStorageTypeCodes: ["FRESH", "CHILLED", "CHILLER"],
        FreshMinRemainingShelfLifeDays: 2);

    /// <summary>A reserve (storage) bin: IsPickable == false.</summary>
    public static BinAllocationCandidate Reserve(
        long binId,
        decimal qty,
        int expiresInDays = 30,
        string? storageType = null,
        long batchId = 0) =>
        new(binId, batchId == 0 ? binId : batchId, storageType, false, Today.AddDays(expiresInDays), qty);

    /// <summary>A picking bin: IsPickable == true.</summary>
    public static BinAllocationCandidate Picking(
        long binId,
        decimal qty,
        int expiresInDays = 30,
        string? storageType = null,
        long batchId = 0) =>
        new(binId, batchId == 0 ? binId : batchId, storageType, true, Today.AddDays(expiresInDays), qty);

    /// <summary>A reserve bin whose batch has no expiry date.</summary>
    public static BinAllocationCandidate ReserveWithoutExpiry(long binId, decimal qty) =>
        new(binId, binId, null, false, null, qty);

    public static BinAllocationRequest Bulk(decimal qty) =>
        new(SkuId, qty, IsBulk: true, TemperatureClass.Ambient);

    public static BinAllocationRequest Standard(decimal qty, TemperatureClass temperature = TemperatureClass.Ambient) =>
        new(SkuId, qty, IsBulk: false, temperature);

    public static IReadOnlyList<PlannedBinAllocation> Plan(
        BinAllocationRequest request,
        params BinAllocationCandidate[] candidates) =>
        CombineBinAllocationPlanner.Plan(request, candidates, Options, Today);

    /// <summary>"binId:qty" lines in output order, for readable assertions.</summary>
    public static string Describe(IEnumerable<PlannedBinAllocation> lines) =>
        string.Join(", ", lines.Select(l => l.Candidate.BinId + ":" + l.Qty));

    /// <summary>"binId:qty" lines in output order, for readable assertions.</summary>
    public static string Describe(IEnumerable<(BinAllocationCandidate Candidate, int Qty)> takes) =>
        string.Join(", ", takes.Select(t => t.Candidate.BinId + ":" + t.Qty));

    /// <summary>Bin ids in order, for readable assertions on filters.</summary>
    public static string BinIds(IEnumerable<BinAllocationCandidate> candidates) =>
        string.Join(", ", candidates.Select(c => c.BinId));
}
