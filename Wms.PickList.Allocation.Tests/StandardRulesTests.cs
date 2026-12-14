using static Wms.PickList.Allocation.Tests.TestData;

namespace Wms.PickList.Allocation.Tests;

/// <summary>
/// AC4: the Bulk = 0 rules (PlanStandard) order by IsPickable descending, then ExpiryDate ascending, then
/// AvailableQty ascending, and take greedily across as many bins as needed.
/// </summary>
public sealed class StandardRulesTests
{
    [Fact]
    public void AC4_PlanStandard_OrdersPickingFirst_ThenFefo_ThenSmallest_AndTakesGreedily()
    {
        var takes = CombineBinAllocationPlanner.PlanStandard(
            [
                Reserve(1, 100, expiresInDays: 1),
                Picking(2, 5, expiresInDays: 10),
                Picking(3, 3, expiresInDays: 10),
                Picking(4, 4, expiresInDays: 5)
            ],
            15);

        Assert.Equal("4:4, 3:3, 2:5, 1:3", Describe(takes));
    }

    [Fact]
    public void AC4_PlanStandard_ReturnsWhatIsAvailable_WhenStockIsShort()
    {
        var takes = CombineBinAllocationPlanner.PlanStandard([Picking(1, 3), Reserve(2, 2)], 10);

        Assert.Equal("1:3, 2:2", Describe(takes));
        Assert.Equal(5, takes.Sum(t => t.Qty));
    }

    [Fact]
    public void AC4_PlanStandard_StopsAsSoonAsTheQtyIsMet()
    {
        var takes = CombineBinAllocationPlanner.PlanStandard([Picking(1, 10), Picking(2, 10), Picking(3, 10)], 10);

        Assert.Equal("1:10", Describe(takes));
    }

    [Fact]
    public void AC4_Plan_UsesTheStandardRules_ForANonBulkRequest()
    {
        // The bulk rules would take the single reserve bin; the standard rules take the picking bin first.
        var plan = Plan(Standard(10), Reserve(1, 50, expiresInDays: 1), Picking(2, 10, expiresInDays: 30));

        Assert.Equal("2:10", Describe(plan));
        Assert.All(plan, l => Assert.Null(l.BulkAttempt));
        Assert.All(plan, l => Assert.Equal(AllocationStrategyCodes.Standard, l.StrategyCode));
    }

    [Fact]
    public void AC4_PlanStandard_FloorsFractionalStock()
    {
        var takes = CombineBinAllocationPlanner.PlanStandard([Picking(1, 2.7m), Picking(2, 0.5m), Picking(3, 9)], 5);

        // Bin 2 has no whole unit and yields no line; bin 1 gives 2 whole units.
        Assert.Equal("1:2, 3:3", Describe(takes));
    }
}
