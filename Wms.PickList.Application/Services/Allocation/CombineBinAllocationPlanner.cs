namespace Wms.PickList.Application.Services.Allocation;

/// <summary>
/// Combine Bin Allocation engine (DEMO-3). Pure and deterministic: no EF Core, no Wms.* types, no clock
/// (the caller passes <c>today</c>). The same input always gives the same output; the last tie-breaks are
/// BinId ascending, then BatchId ascending.
/// </summary>
/// <remarks>
/// Pipeline for one SKU:
/// <list type="number">
/// <item>Exclude expired batches and rows with no whole unit free (BA-01).</item>
/// <item>Temperature filter: FROZEN SKUs use frozen bins only (no fallback); FRESH SKUs use fresh bins only
/// and skip batches with less than <c>FreshMinRemainingShelfLifeDays</c> of shelf life left.</item>
/// <item>Bulk = 1 (<see cref="BinAllocationRequest.IsBulk"/>): attempts 0, 1, 2, 3 in that fixed order; the
/// first attempt that covers the full quantity wins and only attempt 3 may return less (shortfall).</item>
/// <item>Bulk = 0: <see cref="PlanStandard"/>, the existing greedy order (picking bins first, then FEFO).</item>
/// </list>
/// </remarks>
public static class CombineBinAllocationPlanner
{
    /// <summary>
    /// Plans the allocation lines for one SKU.
    /// </summary>
    /// <param name="request">Required quantity, rule set and temperature class.</param>
    /// <param name="candidates">Every bin + batch row of the SKU that is free for new orders.</param>
    /// <param name="options">Storage-type codes and fresh shelf-life threshold.</param>
    /// <param name="today">The current date; batches expiring before it are excluded.</param>
    /// <returns>
    /// The lines to allocate, all tagged with the attempt that produced them. Their quantities add up to
    /// floor(<see cref="BinAllocationRequest.RequiredQty"/>) unless stock is short, which only attempt 3
    /// (Bulk = 1) or the Bulk = 0 rules can return.
    /// </returns>
    public static IReadOnlyList<PlannedBinAllocation> Plan(
        BinAllocationRequest request,
        IEnumerable<BinAllocationCandidate> candidates,
        CombineBinAllocationOptions options,
        DateOnly today)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(candidates);
        ArgumentNullException.ThrowIfNull(options);

        var requiredQty = FloorQty(request.RequiredQty);
        if (requiredQty <= 0)
            return [];

        // BA-01 first, then the temperature filter: nothing excluded here can reach any attempt.
        var usable = ApplyTemperatureFilter(ExcludeUnusable(candidates, today), request, options, today);
        if (usable.Count == 0)
            return [];

        if (!request.IsBulk)
            return ToPlanned(PlanStandard(usable, requiredQty), request.Temperature, bulkAttempt: null);

        // Bulk = 1: fixed order 0, 1, 2, 3. Stop at the first attempt whose lines add up to the full quantity.
        var attempt0 = Attempt0SingleReserveBin(usable, requiredQty);
        if (TotalQty(attempt0) == requiredQty)
            return ToPlanned(attempt0, request.Temperature, bulkAttempt: 0);

        var attempt1 = Attempt1SingleSellableBin(usable, requiredQty);
        if (TotalQty(attempt1) == requiredQty)
            return ToPlanned(attempt1, request.Temperature, bulkAttempt: 1);

        var attempt2 = Attempt2CombinedReserveBins(usable, requiredQty);
        if (TotalQty(attempt2) == requiredQty)
            return ToPlanned(attempt2, request.Temperature, bulkAttempt: 2);

        // Attempt 3 is the last resort and the only Bulk = 1 attempt allowed to return less than required.
        var attempt3 = Attempt3AllSellableBins(usable, requiredQty);
        return ToPlanned(attempt3, request.Temperature, bulkAttempt: 3);
    }

    /// <summary>
    /// BA-03: the Bulk = 1 rules apply only when the product is a bulk pick and the SKU is not FROZEN / FRESH.
    /// Everything else uses the Bulk = 0 rules.
    /// </summary>
    public static bool UseBulkRules(bool isBulkPick, TemperatureClass temperature) =>
        isBulkPick && temperature == TemperatureClass.Ambient;

    /// <summary>
    /// Derives the temperature class of a SKU from the storage types of the bins that hold it:
    /// FROZEN if any bin is a frozen storage type, otherwise FRESH if any bin is a fresh storage type,
    /// otherwise ambient.
    /// </summary>
    public static TemperatureClass ClassifyTemperature(
        IEnumerable<BinAllocationCandidate> candidates,
        CombineBinAllocationOptions options)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        ArgumentNullException.ThrowIfNull(options);

        var list = candidates.ToList();
        if (list.Any(c => IsStorageTypeIn(c.StorageTypeCode, options.FrozenStorageTypeCodes)))
            return TemperatureClass.Frozen;

        if (list.Any(c => IsStorageTypeIn(c.StorageTypeCode, options.FreshStorageTypeCodes)))
            return TemperatureClass.Fresh;

        return TemperatureClass.Ambient;
    }

    /// <summary>
    /// BA-01: drops expired batches (expiry before <paramref name="today"/>) and rows with less than one whole unit free.
    /// </summary>
    public static IReadOnlyList<BinAllocationCandidate> ExcludeUnusable(
        IEnumerable<BinAllocationCandidate> candidates,
        DateOnly today)
    {
        ArgumentNullException.ThrowIfNull(candidates);

        return candidates
            .Where(c => c is not null
                        && FloorQty(c.AvailableQty) > 0
                        && !(c.ExpiryDate is DateOnly expiry && expiry < today))
            .ToList();
    }

    /// <summary>
    /// Temperature filter, applied before any attempt.
    /// FROZEN: keep only bins whose storage type is in <see cref="CombineBinAllocationOptions.FrozenStorageTypeCodes"/>.
    /// There is no fallback to other bins, even if that leaves nothing to allocate.
    /// FRESH: keep only bins whose storage type is in <see cref="CombineBinAllocationOptions.FreshStorageTypeCodes"/>
    /// and drop batches whose expiry is earlier than today + <see cref="CombineBinAllocationOptions.FreshMinRemainingShelfLifeDays"/>.
    /// Ambient: no filter.
    /// </summary>
    public static IReadOnlyList<BinAllocationCandidate> ApplyTemperatureFilter(
        IEnumerable<BinAllocationCandidate> candidates,
        BinAllocationRequest request,
        CombineBinAllocationOptions options,
        DateOnly today)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(options);

        switch (request.Temperature)
        {
            case TemperatureClass.Frozen:
            {
                return candidates
                    .Where(c => IsStorageTypeIn(c.StorageTypeCode, options.FrozenStorageTypeCodes))
                    .ToList();
            }
            case TemperatureClass.Fresh:
            {
                // In Plan, expired batches are removed before this filter (BA-01) whatever this setting is.
                var minExpiry = today.AddDays(options.FreshMinRemainingShelfLifeDays);
                return candidates
                    .Where(c => IsStorageTypeIn(c.StorageTypeCode, options.FreshStorageTypeCodes)
                                && !(c.ExpiryDate is DateOnly expiry && expiry < minExpiry))
                    .ToList();
            }
            default:
                return candidates.ToList();
        }
    }

    /// <summary>
    /// Bulk = 0 rules (unchanged behaviour): order by IsPickable descending, then ExpiryDate ascending,
    /// then AvailableQty ascending (then BinId, BatchId), and take greedily across as many bins as needed.
    /// May return less than <paramref name="requiredQty"/> when stock is short.
    /// </summary>
    public static IReadOnlyList<(BinAllocationCandidate Candidate, int Qty)> PlanStandard(
        IReadOnlyList<BinAllocationCandidate> candidates,
        int requiredQty)
    {
        ArgumentNullException.ThrowIfNull(candidates);

        var ordered = candidates
            .OrderByDescending(c => c.IsPickable)
            .ThenBy(c => ExpiryKey(c))
            .ThenBy(c => c.AvailableQty)
            .ThenBy(c => c.BinId)
            .ThenBy(c => c.BatchId);

        return TakeGreedily(ordered, requiredQty);
    }

    /// <summary>
    /// Bulk = 1, attempt 0: exactly one reserve bin (IsPickable == false) whose AvailableQty covers the
    /// remaining quantity. FEFO: ExpiryDate ascending, then AvailableQty ascending (best fit), then BinId ascending.
    /// Returns no line when no single reserve bin covers the quantity.
    /// </summary>
    public static IReadOnlyList<(BinAllocationCandidate Candidate, int Qty)> Attempt0SingleReserveBin(
        IReadOnlyList<BinAllocationCandidate> candidates,
        int remainingQty)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        if (remainingQty <= 0)
            return [];

        var bin = candidates
            .Where(c => !c.IsPickable && FloorQty(c.AvailableQty) >= remainingQty)
            .OrderBy(c => ExpiryKey(c))
            .ThenBy(c => c.AvailableQty)
            .ThenBy(c => c.BinId)
            .ThenBy(c => c.BatchId)
            .FirstOrDefault();

        if (bin is null)
            return [];

        return [(bin, remainingQty)];
    }

    /// <summary>
    /// Bulk = 1, attempt 1: exactly one sellable bin of any kind (picking or reserve) whose AvailableQty covers
    /// the remaining quantity. FEFO: ExpiryDate ascending, then AvailableQty ascending (best fit), then BinId ascending.
    /// Returns no line when no single bin covers the quantity.
    /// </summary>
    public static IReadOnlyList<(BinAllocationCandidate Candidate, int Qty)> Attempt1SingleSellableBin(
        IReadOnlyList<BinAllocationCandidate> candidates,
        int remainingQty)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        if (remainingQty <= 0)
            return [];

        var bin = candidates
            .Where(c => FloorQty(c.AvailableQty) >= remainingQty)
            .OrderBy(c => ExpiryKey(c))
            .ThenBy(c => c.AvailableQty)
            .ThenBy(c => c.BinId)
            .ThenBy(c => c.BatchId)
            .FirstOrDefault();

        if (bin is null)
            return [];

        return [(bin, remainingQty)];
    }

    /// <summary>
    /// Bulk = 1, attempt 2: several reserve bins (IsPickable == false) combined in FEFO order
    /// (ExpiryDate ascending, then AvailableQty ascending, then BinId ascending). Runs only when the total
    /// reserve stock covers the remaining quantity; otherwise returns no line.
    /// </summary>
    public static IReadOnlyList<(BinAllocationCandidate Candidate, int Qty)> Attempt2CombinedReserveBins(
        IReadOnlyList<BinAllocationCandidate> candidates,
        int remainingQty)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        if (remainingQty <= 0)
            return [];

        var reserveBins = candidates.Where(c => !c.IsPickable).ToList();
        var reserveTotal = reserveBins.Sum(c => (long)FloorQty(c.AvailableQty));
        if (reserveTotal < remainingQty)
            return [];

        var ordered = reserveBins
            .OrderBy(c => ExpiryKey(c))
            .ThenBy(c => c.AvailableQty)
            .ThenBy(c => c.BinId)
            .ThenBy(c => c.BatchId);

        return TakeGreedily(ordered, remainingQty);
    }

    /// <summary>
    /// Bulk = 1, attempt 3: all sellable bins combined. FEFO: ExpiryDate ascending, then reserve bins before
    /// picking bins at equal expiry, then AvailableQty ascending, then BinId ascending. The only attempt that
    /// may return less than the remaining quantity (shortfall).
    /// </summary>
    public static IReadOnlyList<(BinAllocationCandidate Candidate, int Qty)> Attempt3AllSellableBins(
        IReadOnlyList<BinAllocationCandidate> candidates,
        int remainingQty)
    {
        ArgumentNullException.ThrowIfNull(candidates);

        var ordered = candidates
            .OrderBy(c => ExpiryKey(c))
            .ThenBy(c => c.IsPickable)
            .ThenBy(c => c.AvailableQty)
            .ThenBy(c => c.BinId)
            .ThenBy(c => c.BatchId);

        return TakeGreedily(ordered, remainingQty);
    }

    /// <summary>Floors a quantity to whole units; negative and fractional-only quantities become zero.</summary>
    public static int FloorQty(decimal qty)
    {
        if (qty <= 0m)
            return 0;

        var floored = decimal.Floor(qty);
        return floored >= int.MaxValue ? int.MaxValue : (int)floored;
    }

    private static DateOnly ExpiryKey(BinAllocationCandidate candidate) =>
        candidate.ExpiryDate ?? DateOnly.MaxValue;

    private static int TotalQty(IReadOnlyList<(BinAllocationCandidate Candidate, int Qty)> takes) =>
        takes.Sum(t => t.Qty);

    private static List<(BinAllocationCandidate Candidate, int Qty)> TakeGreedily(
        IEnumerable<BinAllocationCandidate> ordered,
        int requiredQty)
    {
        var takes = new List<(BinAllocationCandidate Candidate, int Qty)>();
        var remaining = requiredQty;

        foreach (var candidate in ordered)
        {
            if (remaining <= 0)
                break;

            var take = Math.Min(FloorQty(candidate.AvailableQty), remaining);
            if (take <= 0)
                continue;

            takes.Add((candidate, take));
            remaining -= take;
        }

        return takes;
    }

    private static IReadOnlyList<PlannedBinAllocation> ToPlanned(
        IReadOnlyList<(BinAllocationCandidate Candidate, int Qty)> takes,
        TemperatureClass temperature,
        int? bulkAttempt)
    {
        var strategyCode = AllocationStrategyCodes.For(temperature, bulkAttempt);

        return takes
            .Where(t => t.Qty > 0)
            .Select(t => new PlannedBinAllocation(t.Candidate, t.Qty, bulkAttempt, strategyCode))
            .ToList();
    }

    private static bool IsStorageTypeIn(string? storageTypeCode, IReadOnlyCollection<string>? codes)
    {
        if (string.IsNullOrWhiteSpace(storageTypeCode) || codes is null || codes.Count == 0)
            return false;

        var code = storageTypeCode.Trim();
        foreach (var candidateCode in codes)
        {
            if (candidateCode is not null
                && string.Equals(candidateCode.Trim(), code, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }
}
