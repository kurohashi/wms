using System;
using System.Collections.Generic;
using System.Linq;

namespace Wms.PickList.Application.Services.Allocation;

/// <summary>Which PRD rule set allocates a SKU (BA-03).</summary>
public enum AllocationRuleSet
{
    /// <summary>Bulk = 1: attempts 0 to 3 (BA-10 to BA-31).</summary>
    Bulk1,

    /// <summary>Bulk = 0, and every FROZEN/FRESH SKU: attempts 0 and 1 (BA-40 to BA-42).</summary>
    Bulk0
}

/// <summary>The attempt that produced a planned line.</summary>
public enum AllocationAttempt
{
    Attempt0 = 0,
    Attempt1 = 1,
    Attempt2 = 2,
    Attempt3 = 3
}

/// <summary>One bin + batch stock row of a single SKU.</summary>
/// <param name="RowKey">Opaque row key (LocationInventoryBatch.Id), used to map a planned line back to its stock row.</param>
/// <param name="BinId">Bin the stock sits in.</param>
/// <param name="BatchId">The real batch (LocationInventoryBatch.BatchId). Candidates are grouped into batches by it.</param>
/// <param name="BatchExpiry">Batch expiry. Null never expires and sorts after every dated batch.</param>
/// <param name="AvailableQty">Qty that can still be allocated from this row. A "full bin" is all of it.</param>
/// <param name="IsPickingBin">True for a picking bin (Location.IsPickable); false for a storage bin (Q3).</param>
/// <param name="Velocity">Sales velocity of the SKU in this bin (LifeTimeSoldQty, Q4). Higher is faster.</param>
/// <param name="StorageTypeId">Bin storage type (Chiller/Freezer); set means the SKU is FROZEN/FRESH (Q7).</param>
public sealed record CandidateBin(
    long RowKey,
    long BinId,
    long BatchId,
    DateOnly? BatchExpiry,
    decimal AvailableQty,
    bool IsPickingBin,
    decimal Velocity,
    Guid? StorageTypeId);

/// <summary>What one order item needs from one SKU. <paramref name="Today"/> is an input: the engine reads no clock.</summary>
public sealed record PlanRequest(
    decimal RequiredQty,
    AllocationRuleSet RuleSet,
    IReadOnlyList<CandidateBin> Candidates,
    DateOnly Today);

/// <summary>One planned line: take <paramref name="Qty"/> from the row, produced by <paramref name="Attempt"/>.</summary>
public sealed record PlanLine(
    long RowKey,
    long BinId,
    long BatchId,
    decimal Qty,
    AllocationAttempt Attempt);

/// <summary>The planned lines in emission order, plus the qty no unexpired stock could cover.</summary>
public sealed record PlanResult(
    IReadOnlyList<PlanLine> Lines,
    decimal UnallocatedQty);

/// <summary>
/// Combine Bin Allocation engine (PRD "Combine Bin Allocation Strategy", section 4; DEMO-3).
/// Pure and deterministic: base library only, no persistence, no domain types and no clock. The same request always
/// gives the same result, whatever the order of the candidates; the last tie-break is always BinId ascending
/// (then RowKey ascending, so two rows in one bin still have a fixed order).
/// </summary>
public static class CombineBinAllocationPlanner
{
    /// <summary>Node budget of each combination search (Attempt 1 and Attempt 3 of one batch).</summary>
    public const int SearchNodeBudget = 2_000_000;

    /// <summary>
    /// BA-03: the Bulk = 1 rules apply only when the product is a bulk pick and the SKU is not FROZEN/FRESH.
    /// Everything else uses the Bulk = 0 rules.
    /// </summary>
    public static AllocationRuleSet SelectRuleSet(bool isBulkPick, bool isFrozenOrFresh) =>
        isBulkPick && !isFrozenOrFresh ? AllocationRuleSet.Bulk1 : AllocationRuleSet.Bulk0;

    /// <summary>
    /// Q7, the single FROZEN/FRESH rule: a SKU is FROZEN/FRESH when any of its candidate bins has a storage type.
    /// </summary>
    public static bool IsFrozenOrFresh(IEnumerable<CandidateBin> candidates)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        return candidates.Any(c => c is not null && c.StorageTypeId.HasValue);
    }

    /// <summary>
    /// Plans <see cref="PlanRequest.RequiredQty"/> of one SKU.
    /// BA-01: expired batches and empty rows are dropped before any attempt.
    /// BA-02: batches are worked one at a time, closest expiry first (no expiry last, then BatchId ascending).
    /// BA-04: whatever a batch does not cover is planned again from the next batch.
    /// </summary>
    /// <exception cref="ArgumentException">A candidate is null, or two candidates share a RowKey.</exception>
    /// <exception cref="InvalidOperationException">The result breaks an engine invariant (an engine bug).</exception>
    public static PlanResult Plan(PlanRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Candidates);

        if (request.RequiredQty <= 0m)
            return new PlanResult(Array.Empty<PlanLine>(), Math.Max(0m, request.RequiredQty));

        EnsureValidCandidates(request.Candidates);

        // BA-01: nothing expired or empty reaches any attempt. Every candidate with BatchExpiry < request.Today or
        // AvailableQty <= 0 is removed here. A null expiry never expires (the lifted comparison is false).
        var usable = request.Candidates
            .Where(c => !(c.BatchExpiry < request.Today) && !(c.AvailableQty <= 0m))
            .ToList();

        // BA-02: batch by batch, closest expiry first. A later batch is never preferred for a better bin match.
        var batches = usable
            .GroupBy(c => c.BatchId)
            .Select(g => new BatchGroup(g.Key, g.Min(c => c.BatchExpiry), g.ToList()))
            .OrderBy(b => b.Expiry.HasValue ? 0 : 1)
            .ThenBy(b => b.Expiry ?? DateOnly.MinValue)
            .ThenBy(b => b.BatchId)
            .ToList();

        var lines = new List<PlanLine>();
        var balance = request.RequiredQty;

        // BA-04: the balance a batch leaves is passed to the next batch while it is above zero.
        foreach (var batch in batches)
        {
            if (balance <= 0m)
                break;

            var batchLines = request.RuleSet == AllocationRuleSet.Bulk1
                ? PlanBulk1Batch(batch.Bins, balance)
                : PlanBulk0Batch(batch.Bins, balance);

            lines.AddRange(batchLines);
            balance -= batchLines.Sum(l => l.Qty);
        }

        var result = new PlanResult(lines, balance);
        CheckInvariants(request, usable, result);
        return result;
    }

    /// <summary>Bulk = 1 for one batch: stop at the first attempt that covers the balance.</summary>
    private static List<PlanLine> PlanBulk1Batch(IReadOnlyList<CandidateBin> bins, decimal balance)
    {
        // BA-10, Attempt 0: the balance needs every bin of the batch, so all of them are taken in full.
        if (balance >= bins.Sum(b => b.AvailableQty))
            return TakeInFull(OrderForFill(bins), AllocationAttempt.Attempt0);

        // BA-11 / BA-12, Attempt 1: a set of full bins adding up exactly to the balance.
        var exactSet = FindExactFullBinSet(bins, balance);
        if (exactSet is not null)
            return TakeInFull(OrderForFill(exactSet), AllocationAttempt.Attempt1);

        // BA-13 -> BA-20 to BA-22, Attempt 2: storage bins in full, then the balance from picking bins.
        var attempt2 = TryStorageThenPicking(bins, balance);
        if (attempt2 is not null)
            return attempt2;

        // BA-23 -> BA-30 / BA-31, Attempt 3: minimum qty movement over all bins of the batch.
        return MinimumMovement(bins, balance);
    }

    /// <summary>
    /// Bulk = 0 (also FROZEN/FRESH) for one batch, bins sorted qty low to high, then picking bins first, then
    /// velocity high to low. BA-40, Attempt 0: same as BA-10. BA-41 / BA-42, Attempt 1: take from the top of that
    /// order until the balance is met; only the last bin taken is partial.
    /// </summary>
    private static List<PlanLine> PlanBulk0Batch(IReadOnlyList<CandidateBin> bins, decimal balance)
    {
        var ordered = bins
            .OrderBy(b => b.AvailableQty)
            .ThenByDescending(b => b.IsPickingBin)
            .ThenByDescending(b => b.Velocity)
            .ThenBy(b => b.BinId)
            .ThenBy(b => b.RowKey)
            .ToList();

        if (balance >= ordered.Sum(b => b.AvailableQty))
            return TakeInFull(ordered, AllocationAttempt.Attempt0);

        return FillInOrder(ordered, balance, AllocationAttempt.Attempt1);
    }

    /// <summary>
    /// BA-11 / BA-12: searches the combinations of full bins (not just the largest bins first) for sets whose qty adds
    /// up exactly to the balance. Set sizes are searched smallest first, so the first size with a solution has the
    /// fewest bins; within it the best set by <see cref="CompareSets"/> wins. Returns null when no set qualifies
    /// (BA-13). If the node budget runs out, the best set found so far is kept, or null when none was found.
    /// </summary>
    private static List<CandidateBin>? FindExactFullBinSet(IReadOnlyList<CandidateBin> bins, decimal balance)
    {
        var sorted = SortForSearch(bins);

        var prefix = new decimal[sorted.Length + 1];
        for (var i = 0; i < sorted.Length; i++)
            prefix[i + 1] = prefix[i] + sorted[i].AvailableQty;

        var search = new CombinationSearch();
        for (var size = 1; size <= sorted.Length && search.Best is null && !search.Exhausted; size++)
            SearchExact(sorted, prefix, 0, size, balance, new List<CandidateBin>(size), search);

        return search.Best;
    }

    private static void SearchExact(
        CandidateBin[] sorted,
        decimal[] prefix,
        int start,
        int picksLeft,
        decimal qtyLeft,
        List<CandidateBin> chosen,
        CombinationSearch search)
    {
        if (!search.Visit())
            return;

        if (picksLeft == 0)
        {
            if (qtyLeft == 0m && (search.Best is null || CompareSets(chosen, search.Best) < 0))
                search.Best = new List<CandidateBin>(chosen);

            return;
        }

        var n = sorted.Length;

        // Bins are sorted qty high to low: the last picksLeft bins are the smallest still on offer.
        // Too few bins left, or even the smallest picksLeft overshoot: no set from here.
        if (n - start < picksLeft || prefix[n] - prefix[n - picksLeft] > qtyLeft)
            return;

        for (var i = start; i <= n - picksLeft; i++)
        {
            // The picksLeft largest bins from i on fall short, and every later window is smaller still.
            if (prefix[i + picksLeft] - prefix[i] < qtyLeft)
                break;

            var qty = sorted[i].AvailableQty;
            if (qty > qtyLeft)
                continue;

            chosen.Add(sorted[i]);
            SearchExact(sorted, prefix, i + 1, picksLeft - 1, qtyLeft - qty, chosen, search);
            chosen.RemoveAt(chosen.Count - 1);

            if (search.Exhausted)
                return;
        }
    }

    /// <summary>
    /// BA-20: storage bins sorted qty high to low, then velocity high to low.
    /// BA-21: in that order, take in full each storage bin whose qty is below the balance, reducing the balance;
    /// stop when the balance is less than the smallest storage bin left.
    /// BA-22: if the balance is then less than the total qty in picking bins, take it from the picking bins sorted
    /// qty low to high, then velocity high to low.
    /// BA-23: otherwise these picks are dropped and null is returned (go to Attempt 3).
    /// </summary>
    private static List<PlanLine>? TryStorageThenPicking(IReadOnlyList<CandidateBin> bins, decimal balance)
    {
        var storageBins = bins
            .Where(b => !b.IsPickingBin)
            .OrderByDescending(b => b.AvailableQty)
            .ThenByDescending(b => b.Velocity)
            .ThenBy(b => b.BinId)
            .ThenBy(b => b.RowKey)
            .ToList();

        var lines = new List<PlanLine>();
        var remaining = balance;

        for (var i = 0; i < storageBins.Count; i++)
        {
            var smallestStorageBinLeft = storageBins.Skip(i).Min(b => b.AvailableQty);
            if (remaining < smallestStorageBinLeft)
                break;

            var bin = storageBins[i];
            if (bin.AvailableQty < remaining)
            {
                lines.Add(Line(bin, bin.AvailableQty, AllocationAttempt.Attempt2));
                remaining -= bin.AvailableQty;
            }
        }

        var pickingBins = bins
            .Where(b => b.IsPickingBin)
            .OrderBy(b => b.AvailableQty)
            .ThenByDescending(b => b.Velocity)
            .ThenBy(b => b.BinId)
            .ThenBy(b => b.RowKey)
            .ToList();

        if (remaining >= pickingBins.Sum(b => b.AvailableQty))
            return null;

        lines.AddRange(FillInOrder(pickingBins, remaining, AllocationAttempt.Attempt2));
        return lines;
    }

    /// <summary>
    /// BA-30 / BA-31 (Q1, minimum qty movement): start again from all bins of the batch and choose the set with the
    /// smallest total qty that still covers the balance; equal totals are ranked by <see cref="CompareSets"/>.
    /// The set is filled storage bins first (qty high to low), then picking bins (qty low to high); because the set
    /// is minimal only the last bin filled is partial. The plain fill-order cover seeds the search, so there is always
    /// a valid answer even if the node budget runs out.
    /// </summary>
    private static List<PlanLine> MinimumMovement(IReadOnlyList<CandidateBin> bins, decimal balance)
    {
        var sorted = SortForSearch(bins);

        var suffix = new decimal[sorted.Length + 1];
        for (var i = sorted.Length - 1; i >= 0; i--)
            suffix[i] = suffix[i + 1] + sorted[i].AvailableQty;

        var seed = new List<CandidateBin>();
        var seedTotal = 0m;
        foreach (var bin in OrderForFill(bins))
        {
            if (seedTotal >= balance)
                break;

            seed.Add(bin);
            seedTotal += bin.AvailableQty;
        }

        var search = new CombinationSearch { Best = seed, BestTotal = seedTotal };
        SearchCover(sorted, suffix, 0, 0m, balance, new List<CandidateBin>(), search);

        return FillInOrder(OrderForFill(search.Best!), balance, AllocationAttempt.Attempt3);
    }

    private static void SearchCover(
        CandidateBin[] sorted,
        decimal[] suffix,
        int start,
        decimal total,
        decimal balance,
        List<CandidateBin> chosen,
        CombinationSearch search)
    {
        if (!search.Visit())
            return;

        if (total >= balance)
        {
            if (total < search.BestTotal
                || (total == search.BestTotal && CompareSets(chosen, search.Best!) < 0))
            {
                search.Best = new List<CandidateBin>(chosen);
                search.BestTotal = total;
            }

            // Adding another bin only moves more qty.
            return;
        }

        for (var i = start; i < sorted.Length; i++)
        {
            // Bins are sorted qty high to low, so what is left from i on only shrinks.
            if (total + suffix[i] < balance)
                break;

            var next = total + sorted[i].AvailableQty;
            if (next > search.BestTotal)
                continue;

            chosen.Add(sorted[i]);
            SearchCover(sorted, suffix, i + 1, next, balance, chosen, search);
            chosen.RemoveAt(chosen.Count - 1);

            if (search.Exhausted)
                return;
        }
    }

    /// <summary>
    /// Set ranking (BA-12, reused for equal-total ties in Attempt 3); negative when <paramref name="a"/> is better.
    /// Fewest bins, then more picking bins, then higher total picking-bin velocity, then higher total storage-bin
    /// velocity, then the ascending BinId sequence, then the ascending RowKey sequence.
    /// </summary>
    private static int CompareSets(IReadOnlyList<CandidateBin> a, IReadOnlyList<CandidateBin> b)
    {
        var result = a.Count.CompareTo(b.Count);
        if (result != 0)
            return result;

        result = PickingBinCount(b).CompareTo(PickingBinCount(a));
        if (result != 0)
            return result;

        result = TotalVelocity(b, pickingBins: true).CompareTo(TotalVelocity(a, pickingBins: true));
        if (result != 0)
            return result;

        result = TotalVelocity(b, pickingBins: false).CompareTo(TotalVelocity(a, pickingBins: false));
        if (result != 0)
            return result;

        result = CompareAscending(a.Select(c => c.BinId), b.Select(c => c.BinId));
        if (result != 0)
            return result;

        return CompareAscending(a.Select(c => c.RowKey), b.Select(c => c.RowKey));
    }

    private static int PickingBinCount(IReadOnlyList<CandidateBin> set) =>
        set.Count(c => c.IsPickingBin);

    private static decimal TotalVelocity(IReadOnlyList<CandidateBin> set, bool pickingBins) =>
        set.Where(c => c.IsPickingBin == pickingBins).Sum(c => c.Velocity);

    private static int CompareAscending(IEnumerable<long> a, IEnumerable<long> b)
    {
        var x = a.OrderBy(id => id).ToList();
        var y = b.OrderBy(id => id).ToList();

        for (var i = 0; i < Math.Min(x.Count, y.Count); i++)
        {
            var result = x[i].CompareTo(y[i]);
            if (result != 0)
                return result;
        }

        return x.Count.CompareTo(y.Count);
    }

    /// <summary>Search order: qty high to low, then BinId ascending, then RowKey ascending.</summary>
    private static CandidateBin[] SortForSearch(IEnumerable<CandidateBin> bins) =>
        bins.OrderByDescending(b => b.AvailableQty)
            .ThenBy(b => b.BinId)
            .ThenBy(b => b.RowKey)
            .ToArray();

    /// <summary>Q1 fill order: storage bins qty high to low, then picking bins qty low to high.</summary>
    private static List<CandidateBin> OrderForFill(IEnumerable<CandidateBin> bins)
    {
        var list = bins.ToList();

        var storageBins = list
            .Where(b => !b.IsPickingBin)
            .OrderByDescending(b => b.AvailableQty)
            .ThenByDescending(b => b.Velocity)
            .ThenBy(b => b.BinId)
            .ThenBy(b => b.RowKey);

        var pickingBins = list
            .Where(b => b.IsPickingBin)
            .OrderBy(b => b.AvailableQty)
            .ThenByDescending(b => b.Velocity)
            .ThenBy(b => b.BinId)
            .ThenBy(b => b.RowKey);

        return storageBins.Concat(pickingBins).ToList();
    }

    private static List<PlanLine> TakeInFull(IEnumerable<CandidateBin> bins, AllocationAttempt attempt) =>
        bins.Select(b => Line(b, b.AvailableQty, attempt)).ToList();

    private static List<PlanLine> FillInOrder(IEnumerable<CandidateBin> ordered, decimal balance, AllocationAttempt attempt)
    {
        var lines = new List<PlanLine>();
        var remaining = balance;

        foreach (var bin in ordered)
        {
            if (remaining <= 0m)
                break;

            var qty = bin.AvailableQty < remaining ? bin.AvailableQty : remaining;
            lines.Add(Line(bin, qty, attempt));
            remaining -= qty;
        }

        return lines;
    }

    private static PlanLine Line(CandidateBin bin, decimal qty, AllocationAttempt attempt) =>
        new(bin.RowKey, bin.BinId, bin.BatchId, qty, attempt);

    private static void EnsureValidCandidates(IReadOnlyList<CandidateBin> candidates)
    {
        var rowKeys = new HashSet<long>();
        foreach (var candidate in candidates)
        {
            if (candidate is null)
                throw new ArgumentException("Candidates must not contain null.", nameof(candidates));

            if (!rowKeys.Add(candidate.RowKey))
                throw new ArgumentException($"Two candidates share RowKey {candidate.RowKey}.", nameof(candidates));
        }
    }

    /// <summary>
    /// Checks the engine's own output: allocated plus unallocated equals the required qty, nothing is over-allocated,
    /// and every line is positive, comes from an unexpired non-empty row once, and stays within that row's qty.
    /// </summary>
    private static void CheckInvariants(PlanRequest request, IReadOnlyList<CandidateBin> usable, PlanResult result)
    {
        if (result.UnallocatedQty < 0m)
            throw new InvalidOperationException($"Combine bin allocation over-allocated: unallocated qty {result.UnallocatedQty}.");

        var allocatedQty = result.Lines.Sum(l => l.Qty);
        if (allocatedQty + result.UnallocatedQty != request.RequiredQty)
        {
            throw new InvalidOperationException(
                $"Combine bin allocation lost qty: allocated {allocatedQty} + unallocated {result.UnallocatedQty} != required {request.RequiredQty}.");
        }

        var usableByRowKey = usable.ToDictionary(c => c.RowKey);
        var plannedRowKeys = new HashSet<long>();

        foreach (var line in result.Lines)
        {
            if (!usableByRowKey.TryGetValue(line.RowKey, out var candidate))
                throw new InvalidOperationException($"Combine bin allocation planned row {line.RowKey}, which is expired, empty or unknown.");

            if (!plannedRowKeys.Add(line.RowKey))
                throw new InvalidOperationException($"Combine bin allocation planned row {line.RowKey} twice.");

            if (line.Qty <= 0m || line.Qty > candidate.AvailableQty)
                throw new InvalidOperationException($"Combine bin allocation planned qty {line.Qty} from row {line.RowKey}, which holds {candidate.AvailableQty}.");

            if (line.BinId != candidate.BinId || line.BatchId != candidate.BatchId)
                throw new InvalidOperationException($"Combine bin allocation mislabelled row {line.RowKey}.");
        }
    }

    private sealed record BatchGroup(long BatchId, DateOnly? Expiry, List<CandidateBin> Bins);

    /// <summary>Best set found so far plus the node budget of one combination search.</summary>
    private sealed class CombinationSearch
    {
        private int _visited;

        public List<CandidateBin>? Best { get; set; }

        public decimal BestTotal { get; set; }

        public bool Exhausted { get; private set; }

        public bool Visit()
        {
            if (Exhausted)
                return false;

            _visited++;
            if (_visited > SearchNodeBudget)
            {
                Exhausted = true;
                return false;
            }

            return true;
        }
    }
}
