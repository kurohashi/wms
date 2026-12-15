using Wms.PickList.Application.Enums;
using Wms.PickList.Application.Services.Generation;
using Xunit;

namespace Wms.PickList.Allocation.Tests;

// DEMO-4: Bin to Cluster picklists (PRD section 5.1). Pure rules of ClusterBinCombiner.
// Default fixture mirrors AC-06 of DEMO-3: bins P2 (stock 30) and S1 (stock 100), one SKU,
// the cluster allocation is S1 100 and P2 20.
public class ClusterBinCombinerTests
{
    private const long Sku = 7;
    private const long BinP2 = 20;
    private const long BinS1 = 30;

    private static readonly IReadOnlyDictionary<(long BinId, long SkuId), decimal> Ac06Stock =
        new Dictionary<(long BinId, long SkuId), decimal>
        {
            [(BinP2, Sku)] = 30m,
            [(BinS1, Sku)] = 100m
        };

    // ---------------- FilterFullBins: Full Bin Only / All Bin (BC-01, BC-02) ----------------

    [Fact]
    public void AC20_FullBinOnly_Ac06Allocation_KeepsFullBinS1_DropsPartialBinP2()
    {
        var s1 = Line(order: 1, BinS1, 100m);
        var p2 = Line(order: 1, BinP2, 20m);

        var kept = ClusterBinCombiner.FilterFullBins(new[] { s1, p2 }, BinAllocationModeEnum.FullBinOnly, Ac06Stock);

        Assert.Equal(new[] { s1 }, kept);
    }

    [Fact]
    public void AC21_AllBin_Ac06Allocation_ReturnsInputUnchanged_IncludingPartialBinP2()
    {
        IReadOnlyList<TestLine> lines = [Line(order: 1, BinS1, 100m), Line(order: 1, BinP2, 20m)];

        var kept = ClusterBinCombiner.FilterFullBins(lines, BinAllocationModeEnum.AllBin, Ac06Stock);

        Assert.Same(lines, kept);
    }

    [Fact]
    public void AllBin_IgnoresStock_EvenWhenNoStockIsKnown()
    {
        IReadOnlyList<TestLine> lines = [Line(order: 1, BinP2, 1m)];

        var kept = ClusterBinCombiner.FilterFullBins(lines, BinAllocationModeEnum.AllBin, new Dictionary<(long, long), decimal>());

        Assert.Same(lines, kept);
    }

    [Fact]
    public void FullBinOnly_SumsAcrossOrders_BinEmptiedByTwoOrdersTogetherIsKept()
    {
        // P2 holds 30: order 1 takes 20 and order 2 takes 10, so the cluster empties it.
        var a = Line(order: 1, BinP2, 20m);
        var b = Line(order: 2, BinP2, 10m);

        var kept = ClusterBinCombiner.FilterFullBins(new[] { a, b }, BinAllocationModeEnum.FullBinOnly, Ac06Stock);

        Assert.Equal(new[] { a, b }, kept);
    }

    [Fact]
    public void FullBinOnly_Boundary_SumOneBelowStockOnHand_IsDropped()
    {
        var kept = ClusterBinCombiner.FilterFullBins(
            new[] { Line(order: 1, BinP2, 29m) }, BinAllocationModeEnum.FullBinOnly, Ac06Stock);

        Assert.Empty(kept);
    }

    [Fact]
    public void FullBinOnly_Boundary_SumEqualToStockOnHand_IsKept()
    {
        var line = Line(order: 1, BinP2, 30m);

        var kept = ClusterBinCombiner.FilterFullBins(new[] { line }, BinAllocationModeEnum.FullBinOnly, Ac06Stock);

        Assert.Equal(new[] { line }, kept);
    }

    [Fact]
    public void FullBinOnly_GroupsByBinAndSku_SameBinOtherSkuIsJudgedSeparately()
    {
        const long otherSku = 8;
        var stock = new Dictionary<(long BinId, long SkuId), decimal>
        {
            [(BinS1, Sku)] = 100m,
            [(BinS1, otherSku)] = 50m
        };
        var full = Line(order: 1, BinS1, 100m);
        var partial = Line(order: 1, BinS1, 10m, otherSku);

        var kept = ClusterBinCombiner.FilterFullBins(new[] { full, partial }, BinAllocationModeEnum.FullBinOnly, stock);

        Assert.Equal(new[] { full }, kept);
    }

    [Fact]
    public void FullBinOnly_PairWithNoStockOnHandRow_CannotBeProvenFull_IsDropped()
    {
        var kept = ClusterBinCombiner.FilterFullBins(
            new[] { Line(order: 1, bin: 999, 5m) }, BinAllocationModeEnum.FullBinOnly, Ac06Stock);

        Assert.Empty(kept);
    }

    [Fact]
    public void FullBinOnly_EmptyInput_ReturnsEmpty()
    {
        var kept = ClusterBinCombiner.FilterFullBins(
            Array.Empty<TestLine>(), BinAllocationModeEnum.FullBinOnly, Ac06Stock);

        Assert.Empty(kept);
    }

    // ---------------- OrdersWithExcludedLines ----------------

    [Fact]
    public void OrdersWithExcludedLines_ReturnsOnlyOrdersThatLostALine()
    {
        var o1Full = Line(order: 1, BinS1, 100m);
        var o2Partial = Line(order: 2, BinP2, 20m);
        var o3Full = Line(order: 3, BinS1, 0m);

        var excluded = ClusterBinCombiner.OrdersWithExcludedLines(new[] { o1Full, o2Partial, o3Full }, new[] { o1Full, o3Full });

        Assert.Equal(new[] { 2L }, excluded.Order());
    }

    [Fact]
    public void OrdersWithExcludedLines_ComparesByReference_EqualValuedLineIsStillExcluded()
    {
        var kept = Line(order: 1, BinS1, 100m);
        var twin = Line(order: 2, BinS1, 100m);

        var excluded = ClusterBinCombiner.OrdersWithExcludedLines(new[] { kept, twin }, new[] { kept });

        Assert.Equal(new[] { 2L }, excluded);
    }

    [Fact]
    public void OrdersWithExcludedLines_NothingExcluded_ReturnsEmpty()
    {
        var line = Line(order: 1, BinS1, 100m);

        Assert.Empty(ClusterBinCombiner.OrdersWithExcludedLines(new[] { line }, new[] { line }));
    }

    // ---------------- SortByBin ----------------

    [Fact]
    public void SortByBin_OrdersBySequenceThenBinThenSkuThenOrder_NullSequenceLast()
    {
        var noSeq = Line(order: 1, bin: 1, 1m, sequence: null);
        var seq2 = Line(order: 1, bin: 5, 1m, sequence: 2m);
        var seq1Order2 = Line(order: 2, bin: 9, 1m, sequence: 1m);
        var seq1Order1 = Line(order: 1, bin: 9, 1m, sequence: 1m);

        var sorted = ClusterBinCombiner.SortByBin(new[] { noSeq, seq2, seq1Order2, seq1Order1 });

        Assert.Equal(new[] { seq1Order1, seq1Order2, seq2, noSeq }, sorted);
    }

    // ---------------- ChunkByOrderCapacity (CF-02) ----------------

    [Fact]
    public void ChunkByOrderCapacity_ZeroCapacity_MeansNoCap_OneChunk()
    {
        var lines = Enumerable.Range(1, 5).Select(o => Line(order: o, BinS1, 1m)).ToList();

        var chunks = ClusterBinCombiner.ChunkByOrderCapacity(lines, 0);

        Assert.Single(chunks);
        Assert.Equal(lines, chunks[0]);
    }

    [Fact]
    public void ChunkByOrderCapacity_NegativeCapacity_MeansNoCap_OneChunk()
    {
        var lines = Enumerable.Range(1, 3).Select(o => Line(order: o, BinS1, 1m)).ToList();

        Assert.Single(ClusterBinCombiner.ChunkByOrderCapacity(lines, -1));
    }

    [Fact]
    public void ChunkByOrderCapacity_EmptyInput_ReturnsNoChunks()
    {
        Assert.Empty(ClusterBinCombiner.ChunkByOrderCapacity(Array.Empty<TestLine>(), 2));
    }

    [Fact]
    public void ChunkByOrderCapacity_CapsDistinctOrdersPerChunk_AndKeepsAnOrderInOneChunk()
    {
        // Orders 1,2,3 interleaved across bins; capacity 2 -> {1,2} then {3}.
        var o1a = Line(order: 1, bin: 1, 1m);
        var o2a = Line(order: 2, bin: 1, 1m);
        var o3a = Line(order: 3, bin: 1, 1m);
        var o1b = Line(order: 1, bin: 2, 1m);
        var o3b = Line(order: 3, bin: 2, 1m);

        var chunks = ClusterBinCombiner.ChunkByOrderCapacity(new[] { o1a, o2a, o3a, o1b, o3b }, 2);

        Assert.Equal(2, chunks.Count);
        Assert.Equal(new[] { o1a, o2a, o1b }, chunks[0]);
        Assert.Equal(new[] { o3a, o3b }, chunks[1]);
    }

    [Fact]
    public void ChunkByOrderCapacity_Boundary_DistinctOrdersEqualCapacity_OneChunk()
    {
        var lines = new List<TestLine> { Line(order: 1, BinS1, 1m), Line(order: 2, BinS1, 1m), Line(order: 1, BinP2, 1m) };

        var chunks = ClusterBinCombiner.ChunkByOrderCapacity(lines, 2);

        Assert.Single(chunks);
        Assert.Equal(lines, chunks[0]);
    }

    [Fact]
    public void ChunkByOrderCapacity_Boundary_OneOrderOverCapacity_StartsSecondChunk()
    {
        var lines = Enumerable.Range(1, 3).Select(o => Line(order: o, BinS1, 1m)).ToList();

        var chunks = ClusterBinCombiner.ChunkByOrderCapacity(lines, 2);

        Assert.Equal(new[] { 2, 1 }, chunks.Select(c => c.Count));
    }

    [Fact]
    public void ChunkByOrderCapacity_CapacityOne_OnePickListPerOrder()
    {
        var lines = new List<TestLine> { Line(order: 1, BinS1, 1m), Line(order: 2, BinS1, 1m), Line(order: 1, BinP2, 1m) };

        var chunks = ClusterBinCombiner.ChunkByOrderCapacity(lines, 1);

        Assert.Equal(2, chunks.Count);
        Assert.All(chunks[0], l => Assert.Equal(1L, l.OrderId));
        Assert.All(chunks[1], l => Assert.Equal(2L, l.OrderId));
    }

    // ---------------- helpers ----------------

    private static TestLine Line(long order, long bin, decimal qty, long sku = Sku, decimal? sequence = null) =>
        new(order, bin, sku, qty, sequence);

    private sealed class TestLine(long orderId, long binId, long skuId, decimal allocatedQty, decimal? binSequence)
        : IClusterBinLine
    {
        public long OrderId { get; } = orderId;
        public long BinId { get; } = binId;
        public long SkuId { get; } = skuId;
        public decimal AllocatedQty { get; } = allocatedQty;
        public decimal? BinSequence { get; } = binSequence;
    }
}
