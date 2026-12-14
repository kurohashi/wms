using static Wms.PickList.Allocation.Tests.TestData;

namespace Wms.PickList.Allocation.Tests;

/// <summary>
/// What each Bulk = 1 attempt selects on its own. AC3 covers attempt 0; attempts 1 to 3 follow the approved plan.
/// </summary>
public sealed class BulkAttemptSelectionTests
{
    [Fact]
    public void AC3_Attempt0_PrefersTheEarliestExpiry()
    {
        var takes = CombineBinAllocationPlanner.Attempt0SingleReserveBin(
            [Reserve(1, 30, expiresInDays: 10), Reserve(2, 30, expiresInDays: 4)], 10);

        Assert.Equal("2:10", Describe(takes));
    }

    [Fact]
    public void AC3_Attempt0_AtEqualExpiry_PrefersTheSmallestBinThatCovers()
    {
        var takes = CombineBinAllocationPlanner.Attempt0SingleReserveBin(
            [Reserve(1, 30, expiresInDays: 10), Reserve(2, 12, expiresInDays: 10), Reserve(3, 9, expiresInDays: 10)], 10);

        Assert.Equal("2:10", Describe(takes));
    }

    [Fact]
    public void AC3_Attempt0_AtEqualExpiryAndQty_PrefersTheLowestBinId()
    {
        var takes = CombineBinAllocationPlanner.Attempt0SingleReserveBin(
            [Reserve(7, 12, expiresInDays: 10), Reserve(3, 12, expiresInDays: 10), Reserve(5, 12, expiresInDays: 10)], 10);

        Assert.Equal("3:10", Describe(takes));
    }

    [Fact]
    public void AC3_Attempt0_IgnoresPickingBins()
    {
        var takes = CombineBinAllocationPlanner.Attempt0SingleReserveBin(
            [Picking(1, 100, expiresInDays: 1)], 10);

        Assert.Empty(takes);
    }

    [Fact]
    public void AC3_Attempt0_ReturnsNothing_WhenNoSingleReserveBinCovers()
    {
        var takes = CombineBinAllocationPlanner.Attempt0SingleReserveBin(
            [Reserve(1, 9), Reserve(2, 9)], 10);

        Assert.Empty(takes);
    }

    [Fact]
    public void AC3_Attempt0_TakesOnlyTheRemainingQty_FromExactlyOneBin()
    {
        var takes = CombineBinAllocationPlanner.Attempt0SingleReserveBin([Reserve(1, 30)], 10);

        var take = Assert.Single(takes);
        Assert.Equal(10, take.Qty);
    }

    [Fact]
    public void AC3_Attempt0_DatedBatchesGoBeforeBatchesWithoutExpiry()
    {
        var takes = CombineBinAllocationPlanner.Attempt0SingleReserveBin(
            [ReserveWithoutExpiry(1, 10), Reserve(2, 50, expiresInDays: 365)], 10);

        Assert.Equal("2:10", Describe(takes));
    }

    [Fact]
    public void BA02_Attempt0_NeverPrefersALaterBatchForABetterBinFit()
    {
        // Bin 1 is an exact fit but its batch expires later; bin 2's batch expires first.
        var plan = Plan(Bulk(10), Reserve(1, 10, expiresInDays: 20), Reserve(2, 40, expiresInDays: 5));

        Assert.Equal("2:10", Describe(plan));
    }

    [Fact]
    public void Attempt1_TakesOneBinOfAnyKind_EarliestExpiryFirst()
    {
        var takes = CombineBinAllocationPlanner.Attempt1SingleSellableBin(
            [Reserve(2, 20, expiresInDays: 9), Picking(1, 12, expiresInDays: 3)], 10);

        Assert.Equal("1:10", Describe(takes));
    }

    [Fact]
    public void Attempt1_ReturnsNothing_WhenNoSingleBinCovers()
    {
        var takes = CombineBinAllocationPlanner.Attempt1SingleSellableBin(
            [Reserve(1, 9), Picking(2, 9)], 10);

        Assert.Empty(takes);
    }

    [Fact]
    public void Attempt2_ReturnsNothing_WhenReserveStockDoesNotCover()
    {
        var takes = CombineBinAllocationPlanner.Attempt2CombinedReserveBins(
            [Reserve(1, 4), Reserve(2, 5), Picking(3, 100)], 10);

        Assert.Empty(takes);
    }

    [Fact]
    public void Attempt2_CombinesReserveBinsOnly_FefoThenSmallestThenBinId()
    {
        var takes = CombineBinAllocationPlanner.Attempt2CombinedReserveBins(
            [
                Picking(9, 100, expiresInDays: 1),
                Reserve(4, 8, expiresInDays: 10),
                Reserve(3, 5, expiresInDays: 10),
                Reserve(2, 4, expiresInDays: 2)
            ],
            12);

        Assert.Equal("2:4, 3:5, 4:3", Describe(takes));
    }

    [Fact]
    public void Attempt3_PutsReserveBeforePickingAtEqualExpiry_AndMayReturnLess()
    {
        var takes = CombineBinAllocationPlanner.Attempt3AllSellableBins(
            [Picking(1, 2, expiresInDays: 10), Reserve(2, 2, expiresInDays: 10), Picking(3, 2, expiresInDays: 1)], 10);

        Assert.Equal("3:2, 2:2, 1:2", Describe(takes));
        Assert.Equal(6, takes.Sum(t => t.Qty));
    }
}
