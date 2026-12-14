namespace Wms.PickList.Application.Services.Allocation;

/// <summary>Which PRD rule set allocates a SKU (BA-03).</summary>
public enum AllocationRuleSet
{
    /// <summary>Bulk = 1: attempts 0 to 3 (BA-10 to BA-31).</summary>
    Bulk,

    /// <summary>Bulk = 0, FROZEN or FRESH: attempts 0 and 1 (BA-40 to BA-42).</summary>
    Standard
}

/// <summary>
/// One bin + batch row of stock for a single SKU.
/// </summary>
/// <param name="RowId">Opaque row key (LocationInventoryBatch.Id) used to map a planned line back to its stock row.</param>
/// <param name="BinId">Bin the stock sits in. Every ordering ends with BinId ascending, then RowId ascending.</param>
/// <param name="BatchId">The real batch; candidates are grouped by it (BA-02, BA-04).</param>
/// <param name="BatchExpiry">Batch expiry; null never expires and sorts after every dated batch.</param>
/// <param name="AvailableQty">Qty available for new orders in this row, after reservations ("full bin").</param>
/// <param name="IsPickingBin">True for a picking bin (IsPickable); false for a storage bin (Q3).</param>
/// <param name="Velocity">LifeTimeSoldQty of the SKU in this bin (Q4); higher is faster, missing is 0.</param>
public sealed record CandidateBin(
    long RowId,
    long BinId,
    long BatchId,
    DateOnly? BatchExpiry,
    decimal AvailableQty,
    bool IsPickingBin,
    decimal Velocity);

/// <summary>What one order item needs from one SKU. <paramref name="Today"/> is passed in; the engine reads no clock.</summary>
public sealed record PlanRequest(
    decimal RequiredQty,
    AllocationRuleSet RuleSet,
    IReadOnlyList<CandidateBin> Candidates,
    DateOnly Today);

/// <summary>One planned line: take <paramref name="Qty"/> from the row, produced by <paramref name="Attempt"/>.</summary>
public sealed record PlannedBinAllocation(
    long RowId,
    long BinId,
    long BatchId,
    decimal Qty,
    int Attempt);

/// <summary>The planned lines in emission order, plus whatever could not be covered.</summary>
public sealed record PlanResult(
    IReadOnlyList<PlannedBinAllocation> Lines,
    decimal UnallocatedQty);

/// <summary>
/// Combine Bin Allocation engine (PRD "Combine Bin Allocation Strategy", section 4; DEMO-3).
/// Pure and deterministic: base library only, no persistence or domain types and no clock. The same request
/// always gives the same result; every ordering ends with BinId ascending, then RowId ascending.
/// </summary>
public static class CombineBinAllocationPlanner
{
    /// <summary>Node budget for each subset search (Attempt 1 and Attempt 3).</summary>
    public const int MaxSubsetNodes = 250_000;

    /// <summary>
    /// BA-03: the Bulk = 1 rules apply only when the product is a bulk pick and the SKU is not FROZEN/FRESH.
    /// Everything else uses the Bulk = 0 rules.
    /// </summary>
    public static AllocationRuleSet SelectRuleSet(bool isBulkPick, bool isTemperatureControlled) =>
        isBulkPick && !isTemperatureControlled ? AllocationRuleSet.Bulk : AllocationRuleSet.Standard;

    /// <summary>
    /// Plans the allocation of <see cref="PlanRequest.RequiredQty"/> for one SKU.
    /// BA-01: expired batches and empty rows are dropped first. BA-02: batches are worked closest expiry first.
    /// BA-04: when a batch cannot cover the balance, the attempts run again on the next batch for what is left.
    /// </summary>
    /// <exception cref="InvalidOperationException">The result breaks an engine invariant (an engine bug).</exception>
    public static PlanResult Plan(PlanRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Candidates);

        var requiredQty = EffectiveRequiredQty(request);

        // BA-01: nothing expired or empty reaches any attempt.
        var usable = request.Candidates
            .Where(c => c is not null && c.AvailableQty > 0m && !IsExpired(c, request.Today))
            .ToList();

        // BA-02: batch by batch, closest expiry first.
        var batches = usable
            .GroupBy(c => c.BatchId)
            .Select(g => g.ToList())
            .OrderBy(batch => batch.Min(c => ExpiryKey(c)))
            .ThenBy(batch => batch[0].BatchId)
            .ToList();

        var lines = new List<PlannedBinAllocation>();
        var balance = requiredQty;

        // BA-04: whatever a batch does not cover is carried to the next batch.
        foreach (var batch in batches)
        {
            if (balance <= 0m)
                break;

            var batchLines = request.RuleSet == AllocationRuleSet.Bulk
                ? PlanBulkBatch(batch, balance)
                : PlanStandardBatch(batch, balance);

            lines.AddRange(batchLines);
            balance -= batchLines.Sum(l => l.Qty);
        }

        var result = new PlanResult(lines, balance);
        AssertInvariants(request, result);
        return result;
    }

    /// <summary>Bulk = 1 for one batch: stop at the first attempt that covers the balance.</summary>
    private static IReadOnlyList<PlannedBinAllocation> PlanBulkBatch(IReadOnlyList<CandidateBin> batchBins, decimal balance)
    {
        // BA-10, Attempt 0: the balance needs every bin of the batch, so take them all in full.
        if (balance >= batchBins.Sum(b => b.AvailableQty))
            return TakeInFull(OrderForFill(batchBins), attempt: 0);

        // BA-11 to BA-13, Attempt 1: a set of full bins adding up exactly to the balance.
        var exactSet = TryAttempt1ExactFullBins(batchBins, balance);
        if (exactSet is not null)
            return TakeInFull(OrderForFill(exactSet), attempt: 1);

        // BA-20 to BA-23, Attempt 2: storage bins in full, then the balance from picking bins.
        var attempt2 = TryAttempt2StorageThenPicking(batchBins, balance);
        if (attempt2 is not null)
            return attempt2;

        // BA-30 / BA-31, Attempt 3: minimum qty movement over all bins of the batch.
        return Attempt3MinimumMovement(batchBins, balance);
    }

    /// <summary>
    /// BA-11 / BA-12: searches the combinations of full bins whose qty adds up exactly to the balance, fewest bins
    /// first (stops at the first size that has a solution). Ties: more picking bins, then higher total picking-bin
    /// velocity, then higher total storage-bin velocity, then the smallest ascending BinId sequence.
    /// Returns null when no set qualifies or the node budget runs out (BA-13: go to Attempt 2).
    /// </summary>
    private static IReadOnlyList<CandidateBin>? TryAttempt1ExactFullBins(IReadOnlyList<CandidateBin> batchBins, decimal balance)
    {
        var bins = batchBins
            .OrderByDescending(b => b.AvailableQty)
            .ThenBy(b => b.BinId)
            .ThenBy(b => b.RowId)
            .ToArray();

        var prefix = new decimal[bins.Length + 1];
        for (var i = 0; i < bins.Length; i++)
            prefix[i + 1] = prefix[i] + bins[i].AvailableQty;

        var state = new SearchState();
        for (var size = 1; size <= bins.Length; size++)
        {
            SearchExact(bins, prefix, 0, size, balance, new List<CandidateBin>(size), state);

            if (state.Exhausted)
                return null;

            if (state.Best is not null)
                return state.Best;
        }

        return null;
    }

    private static void SearchExact(
        CandidateBin[] bins,
        decimal[] prefix,
        int start,
        int picksLeft,
        decimal qtyLeft,
        List<CandidateBin> chosen,
        SearchState state)
    {
        if (!state.Tick())
            return;

        if (picksLeft == 0)
        {
            if (qtyLeft == 0m && (state.Best is null || CompareExactSets(chosen, state.Best) < 0))
                state.Best = new List<CandidateBin>(chosen);

            return;
        }

        // Bins are sorted qty high to low, so the last picksLeft bins are the smallest that can still be chosen.
        if (bins.Length - start < picksLeft || prefix[bins.Length] - prefix[bins.Length - picksLeft] > qtyLeft)
            return;

        for (var i = start; i <= bins.Length - picksLeft; i++)
        {
            // The next picksLeft bins from i are the largest still selectable; later windows only get smaller.
            if (prefix[i + picksLeft] - prefix[i] < qtyLeft)
                break;

            var qty = bins[i].AvailableQty;
            if (qty > qtyLeft)
                continue;

            chosen.Add(bins[i]);
            SearchExact(bins, prefix, i + 1, picksLeft - 1, qtyLeft - qty, chosen, state);
            chosen.RemoveAt(chosen.Count - 1);

            if (state.Exhausted)
                return;
        }
    }

    /// <summary>
    /// BA-20: storage bins sorted qty high to low, then velocity high to low. BA-21: in that order, take in full each
    /// storage bin whose qty is below the balance; stop when the balance is less than the smallest storage bin left.
    /// BA-22: if the balance is then less than the total qty in picking bins, take it from the picking bins sorted
    /// qty low to high, then velocity high to low. BA-23: otherwise discard these picks and return null (Attempt 3).
    /// </summary>
    private static IReadOnlyList<PlannedBinAllocation>? TryAttempt2StorageThenPicking(
        IReadOnlyList<CandidateBin> batchBins,
        decimal balance)
    {
        var storageBins = batchBins
            .Where(b => !b.IsPickingBin)
            .OrderByDescending(b => b.AvailableQty)
            .ThenByDescending(b => b.Velocity)
            .ThenBy(b => b.BinId)
            .ThenBy(b => b.RowId)
            .ToList();

        var lines = new List<PlannedBinAllocation>();
        var remaining = balance;

        for (var i = 0; i < storageBins.Count; i++)
        {
            var smallestLeft = storageBins.Skip(i).Min(b => b.AvailableQty);
            if (remaining < smallestLeft)
                break;

            var bin = storageBins[i];
            if (bin.AvailableQty < remaining)
            {
                lines.Add(Line(bin, bin.AvailableQty, attempt: 2));
                remaining -= bin.AvailableQty;
            }
        }

        var pickingBins = batchBins
            .Where(b => b.IsPickingBin)
            .OrderBy(b => b.AvailableQty)
            .ThenByDescending(b => b.Velocity)
            .ThenBy(b => b.BinId)
            .ThenBy(b => b.RowId)
            .ToList();

        if (remaining >= pickingBins.Sum(b => b.AvailableQty))
            return null;

        lines.AddRange(FillInOrder(pickingBins, remaining, attempt: 2));
        return lines;
    }

    /// <summary>
    /// BA-30 / BA-31 (Q1): over all bins of the batch, choose the set with the smallest total qty that still covers
    /// the balance. Ties: more picking bins, then higher total velocity, then the smaller largest-bin qty, then the
    /// smallest ascending BinId sequence. The set is filled storage bins first (qty high to low), then picking bins
    /// (qty low to high), so only the last bin filled is partial. The greedy fill-order cover seeds the search, so a
    /// valid set exists even if the node budget runs out.
    /// </summary>
    private static IReadOnlyList<PlannedBinAllocation> Attempt3MinimumMovement(
        IReadOnlyList<CandidateBin> batchBins,
        decimal balance)
    {
        var bins = batchBins
            .OrderByDescending(b => b.AvailableQty)
            .ThenBy(b => b.BinId)
            .ThenBy(b => b.RowId)
            .ToArray();

        var suffix = new decimal[bins.Length + 1];
        for (var i = bins.Length - 1; i >= 0; i--)
            suffix[i] = suffix[i + 1] + bins[i].AvailableQty;

        var seed = new List<CandidateBin>();
        var seedTotal = 0m;
        foreach (var bin in OrderForFill(batchBins))
        {
            if (seedTotal >= balance)
                break;

            seed.Add(bin);
            seedTotal += bin.AvailableQty;
        }

        var state = new SearchState { Best = seed, BestTotal = seedTotal };
        SearchCover(bins, suffix, 0, 0m, balance, new List<CandidateBin>(), state);

        return FillInOrder(OrderForFill(state.Best!), balance, attempt: 3);
    }

    private static void SearchCover(
        CandidateBin[] bins,
        decimal[] suffix,
        int start,
        decimal total,
        decimal balance,
        List<CandidateBin> chosen,
        SearchState state)
    {
        if (!state.Tick())
            return;

        if (total >= balance)
        {
            if (total < state.BestTotal
                || (total == state.BestTotal && CompareCoverSets(chosen, state.Best!) < 0))
            {
                state.Best = new List<CandidateBin>(chosen);
                state.BestTotal = total;
            }

            // Adding a bin only moves more qty.
            return;
        }

        for (var i = start; i < bins.Length; i++)
        {
            // Bins are sorted qty high to low, so what is left from i on only shrinks.
            if (total + suffix[i] < balance)
                break;

            var next = total + bins[i].AvailableQty;
            if (next > state.BestTotal)
                continue;

            chosen.Add(bins[i]);
            SearchCover(bins, suffix, i + 1, next, balance, chosen, state);
            chosen.RemoveAt(chosen.Count - 1);

            if (state.Exhausted)
                return;
        }
    }

    /// <summary>
    /// Bulk = 0 for one batch. BA-40, Attempt 0: same as BA-10. BA-41 / BA-42, Attempt 1: bins sorted qty low to
    /// high, then picking bins first, then velocity high to low, taken from the top until the balance is met;
    /// only the last bin is partial.
    /// </summary>
    private static IReadOnlyList<PlannedBinAllocation> PlanStandardBatch(IReadOnlyList<CandidateBin> batchBins, decimal balance)
    {
        var ordered = batchBins
            .OrderBy(b => b.AvailableQty)
            .ThenByDescending(b => b.IsPickingBin)
            .ThenByDescending(b => b.Velocity)
            .ThenBy(b => b.BinId)
            .ThenBy(b => b.RowId)
            .ToList();

        if (balance >= ordered.Sum(b => b.AvailableQty))
            return TakeInFull(ordered, attempt: 0);

        return FillInOrder(ordered, balance, attempt: 1);
    }

    /// <summary>
    /// Checks the engine's own output: lines plus unallocated equal the required qty, every line is positive and
    /// within its row's available qty, and no line comes from an expired batch.
    /// </summary>
    private static void AssertInvariants(PlanRequest request, PlanResult result)
    {
        var requiredQty = EffectiveRequiredQty(request);

        if (result.UnallocatedQty < 0m)
            throw new InvalidOperationException($"Combine bin allocation over-allocated: unallocated qty {result.UnallocatedQty}.");

        var allocatedQty = result.Lines.Sum(l => l.Qty);
        if (allocatedQty + result.UnallocatedQty != requiredQty)
        {
            throw new InvalidOperationException(
                $"Combine bin allocation lost qty: allocated {allocatedQty} + unallocated {result.UnallocatedQty} != required {requiredQty}.");
        }

        var candidatesByRowId = request.Candidates
            .Where(c => c is not null)
            .GroupBy(c => c.RowId)
            .ToDictionary(g => g.Key, g => g.First());

        foreach (var rowLines in result.Lines.GroupBy(l => l.RowId))
        {
            if (!candidatesByRowId.TryGetValue(rowLines.Key, out var candidate))
                throw new InvalidOperationException($"Combine bin allocation planned unknown row {rowLines.Key}.");

            if (rowLines.Any(l => l.Qty <= 0m))
                throw new InvalidOperationException($"Combine bin allocation planned a non-positive qty for row {rowLines.Key}.");

            if (rowLines.Sum(l => l.Qty) > candidate.AvailableQty)
                throw new InvalidOperationException($"Combine bin allocation took more than row {rowLines.Key} holds.");

            if (IsExpired(candidate, request.Today))
                throw new InvalidOperationException($"Combine bin allocation planned expired row {rowLines.Key}.");
        }
    }

    private static decimal EffectiveRequiredQty(PlanRequest request) =>
        request.RequiredQty > 0m ? request.RequiredQty : 0m;

    private static bool IsExpired(CandidateBin candidate, DateOnly today) =>
        candidate.BatchExpiry is DateOnly expiry && expiry < today;

    private static DateOnly ExpiryKey(CandidateBin candidate) =>
        candidate.BatchExpiry ?? DateOnly.MaxValue;

    /// <summary>Q1 fill order: storage bins qty high to low, then picking bins qty low to high.</summary>
    private static List<CandidateBin> OrderForFill(IEnumerable<CandidateBin> bins)
    {
        var list = bins.ToList();

        var storageBins = list
            .Where(b => !b.IsPickingBin)
            .OrderByDescending(b => b.AvailableQty)
            .ThenByDescending(b => b.Velocity)
            .ThenBy(b => b.BinId)
            .ThenBy(b => b.RowId);

        var pickingBins = list
            .Where(b => b.IsPickingBin)
            .OrderBy(b => b.AvailableQty)
            .ThenByDescending(b => b.Velocity)
            .ThenBy(b => b.BinId)
            .ThenBy(b => b.RowId);

        return storageBins.Concat(pickingBins).ToList();
    }

    private static List<PlannedBinAllocation> TakeInFull(IEnumerable<CandidateBin> bins, int attempt) =>
        bins.Select(b => Line(b, b.AvailableQty, attempt)).ToList();

    private static List<PlannedBinAllocation> FillInOrder(IEnumerable<CandidateBin> ordered, decimal balance, int attempt)
    {
        var lines = new List<PlannedBinAllocation>();
        var remaining = balance;

        foreach (var bin in ordered)
        {
            if (remaining <= 0m)
                break;

            var take = Math.Min(bin.AvailableQty, remaining);
            if (take <= 0m)
                continue;

            lines.Add(Line(bin, take, attempt));
            remaining -= take;
        }

        return lines;
    }

    private static PlannedBinAllocation Line(CandidateBin bin, decimal qty, int attempt) =>
        new(bin.RowId, bin.BinId, bin.BatchId, qty, attempt);

    /// <summary>BA-12 ranking; negative when <paramref name="a"/> is the better set.</summary>
    private static int CompareExactSets(IReadOnlyList<CandidateBin> a, IReadOnlyList<CandidateBin> b)
    {
        var result = a.Count.CompareTo(b.Count);
        if (result != 0)
            return result;

        result = PickingCount(b).CompareTo(PickingCount(a));
        if (result != 0)
            return result;

        result = TotalVelocity(b, picking: true).CompareTo(TotalVelocity(a, picking: true));
        if (result != 0)
            return result;

        result = TotalVelocity(b, picking: false).CompareTo(TotalVelocity(a, picking: false));
        if (result != 0)
            return result;

        return CompareIdSequences(a, b);
    }

    /// <summary>BA-31 ranking for sets with the same total qty; negative when <paramref name="a"/> is the better set.</summary>
    private static int CompareCoverSets(IReadOnlyList<CandidateBin> a, IReadOnlyList<CandidateBin> b)
    {
        var result = PickingCount(b).CompareTo(PickingCount(a));
        if (result != 0)
            return result;

        result = (TotalVelocity(b, picking: true) + TotalVelocity(b, picking: false))
            .CompareTo(TotalVelocity(a, picking: true) + TotalVelocity(a, picking: false));
        if (result != 0)
            return result;

        result = a.Max(c => c.AvailableQty).CompareTo(b.Max(c => c.AvailableQty));
        if (result != 0)
            return result;

        return CompareIdSequences(a, b);
    }

    private static int PickingCount(IReadOnlyList<CandidateBin> set) =>
        set.Count(c => c.IsPickingBin);

    private static decimal TotalVelocity(IReadOnlyList<CandidateBin> set, bool picking) =>
        set.Where(c => c.IsPickingBin == picking).Sum(c => c.Velocity);

    /// <summary>Last tie-breaks: the ascending BinId sequence, then the ascending RowId sequence.</summary>
    private static int CompareIdSequences(IReadOnlyList<CandidateBin> a, IReadOnlyList<CandidateBin> b)
    {
        var result = CompareSequences(
            a.Select(c => c.BinId).OrderBy(id => id).ToList(),
            b.Select(c => c.BinId).OrderBy(id => id).ToList());
        if (result != 0)
            return result;

        return CompareSequences(
            a.Select(c => c.RowId).OrderBy(id => id).ToList(),
            b.Select(c => c.RowId).OrderBy(id => id).ToList());
    }

    private static int CompareSequences(List<long> a, List<long> b)
    {
        for (var i = 0; i < Math.Min(a.Count, b.Count); i++)
        {
            var result = a[i].CompareTo(b[i]);
            if (result != 0)
                return result;
        }

        return a.Count.CompareTo(b.Count);
    }

    /// <summary>Best set found so far plus the shared node budget of one subset search.</summary>
    private sealed class SearchState
    {
        public List<CandidateBin>? Best { get; set; }

        public decimal BestTotal { get; set; }

        public int Visited { get; private set; }

        public bool Exhausted { get; private set; }

        public bool Tick()
        {
            if (Exhausted)
                return false;

            Visited++;
            if (Visited > MaxSubsetNodes)
            {
                Exhausted = true;
                return false;
            }

            return true;
        }
    }
}
