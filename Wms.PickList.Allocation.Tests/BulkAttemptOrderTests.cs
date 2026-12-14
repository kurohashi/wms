using static Wms.PickList.Allocation.Tests.TestData;

namespace Wms.PickList.Allocation.Tests;

/// <summary>
/// AC2: for a Bulk = 1 request, Plan runs attempts 0, 1, 2, 3 in that fixed order, returns the first one that
/// covers floor(RequiredQty), and only attempt 3 may return less.
/// </summary>
public sealed class BulkAttemptOrderTests
{
    [Fact]
    public void AC2_Attempt0_WinsWhenOneReserveBinCovers_EvenIfAPickingBinAlsoCovers()
    {
        var plan = Plan(Bulk(10), Picking(1, 20, expiresInDays: 5), Reserve(2, 15, expiresInDays: 5));

        Assert.Equal("2:10", Describe(plan));
        Assert.All(plan, l => Assert.Equal(0, l.BulkAttempt));
        Assert.All(plan, l => Assert.Equal("FEFO_BULK_A0", l.StrategyCode));
    }

    [Fact]
    public void AC2_Attempt1_RunsWhenNoReserveBinCovers_AndTakesOnePickingBin()
    {
        var plan = Plan(Bulk(10), Picking(1, 20, expiresInDays: 5), Reserve(2, 5, expiresInDays: 5));

        Assert.Equal("1:10", Describe(plan));
        Assert.All(plan, l => Assert.Equal(1, l.BulkAttempt));
        Assert.All(plan, l => Assert.Equal("FEFO_BULK_A1", l.StrategyCode));
    }

    [Fact]
    public void AC2_Attempt2_RunsWhenNoSingleBinCovers_AndReserveStockCovers()
    {
        var plan = Plan(
            Bulk(10),
            Reserve(1, 6, expiresInDays: 5),
            Reserve(2, 7, expiresInDays: 6),
            Picking(3, 4, expiresInDays: 1));

        Assert.Equal("1:6, 2:4", Describe(plan));
        Assert.All(plan, l => Assert.Equal(2, l.BulkAttempt));
        Assert.All(plan, l => Assert.Equal("FEFO_BULK_A2", l.StrategyCode));
    }

    [Fact]
    public void AC2_Attempt3_RunsWhenReserveStockIsShort_AndCombinesAllBinsFefoReserveFirst()
    {
        var plan = Plan(
            Bulk(10),
            Reserve(1, 3, expiresInDays: 5),
            Picking(2, 4, expiresInDays: 5),
            Picking(3, 5, expiresInDays: 2));

        // Earliest expiry first (bin 3); at equal expiry the reserve bin (1) goes before the picking bin (2).
        Assert.Equal("3:5, 1:3, 2:2", Describe(plan));
        Assert.Equal(10, plan.Sum(l => l.Qty));
        Assert.All(plan, l => Assert.Equal(3, l.BulkAttempt));
        Assert.All(plan, l => Assert.Equal("FEFO_BULK_A3", l.StrategyCode));
    }

    [Fact]
    public void AC2_OnlyAttempt3_ReturnsLessThanRequired_WhenStockIsShort()
    {
        var plan = Plan(Bulk(10), Reserve(1, 3), Picking(2, 4));

        Assert.Equal("1:3, 2:4", Describe(plan));
        Assert.Equal(7, plan.Sum(l => l.Qty));
        Assert.All(plan, l => Assert.Equal(3, l.BulkAttempt));
    }

    [Fact]
    public void AC2_FullyCoveredPlans_AlwaysSumToFlooredRequiredQty()
    {
        var plan = Plan(Bulk(10.9m), Reserve(1, 6), Reserve(2, 6));

        Assert.Equal(10, plan.Sum(l => l.Qty));
        Assert.Equal("1:6, 2:4", Describe(plan));
        Assert.All(plan, l => Assert.Equal(2, l.BulkAttempt));
    }

    [Fact]
    public void AC2_EveryLineOfOnePlan_CarriesTheSameAttempt()
    {
        var plan = Plan(Bulk(12), Reserve(1, 5), Picking(2, 5), Picking(3, 5));

        Assert.Equal(3, plan.Count);
        Assert.Single(plan.Select(l => l.BulkAttempt).Distinct());
    }

    [Fact]
    public void BA04_WhenTheFirstBatchDoesNotCover_TheBalanceComesFromTheNextBatch()
    {
        // Batch 501 (earlier expiry) holds 6, batch 502 holds 8; 10 are needed.
        var plan = Plan(
            Bulk(10),
            Reserve(1, 6, expiresInDays: 5, batchId: 501),
            Reserve(2, 8, expiresInDays: 10, batchId: 502));

        Assert.Equal("1:6, 2:4", Describe(plan));
        Assert.Equal("501, 502", string.Join(", ", plan.Select(l => l.Candidate.BatchId)));
    }

    [Fact]
    public void Plan_ReturnsNothing_WhenRequiredQtyIsBelowOneWholeUnit()
    {
        Assert.Empty(Plan(Bulk(0), Reserve(1, 10)));
        Assert.Empty(Plan(Bulk(0.9m), Reserve(1, 10)));
        Assert.Empty(Plan(Bulk(-5), Reserve(1, 10)));
    }

    [Fact]
    public void Plan_ReturnsNothing_WhenThereAreNoCandidates()
    {
        Assert.Empty(Plan(Bulk(10)));
        Assert.Empty(Plan(Standard(10)));
    }

    [Fact]
    public void Plan_RejectsNullArguments()
    {
        Assert.Throws<ArgumentNullException>(() =>
            CombineBinAllocationPlanner.Plan(null!, [Reserve(1, 10)], Options, Today));
        Assert.Throws<ArgumentNullException>(() =>
            CombineBinAllocationPlanner.Plan(Bulk(10), null!, Options, Today));
        Assert.Throws<ArgumentNullException>(() =>
            CombineBinAllocationPlanner.Plan(Bulk(10), [Reserve(1, 10)], null!, Today));
    }
}
