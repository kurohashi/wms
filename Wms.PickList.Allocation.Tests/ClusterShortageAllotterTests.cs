using System.Text.Json;
using Wms.PickList.Application.Common;
using Wms.PickList.Application.Services.Generation;
using Xunit;

namespace Wms.PickList.Allocation.Tests;

// DEMO-5 / CR-05 / AC-25: unit tests for the pure shortage allotter. When cluster-bin stock is short, it is allotted
// by order priority (ascending), then order creation time (earliest first), then OrderId and OrderItemId, and each
// demand gets Math.Min(demand.Quantity, remaining). Negative inputs throw ArgumentOutOfRangeException.
public class ClusterShortageAllotterTests
{
    private const long Sku = 7;
    private static readonly DateTime Day = new(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Allot_StockCoversDemand_AllotsEveryDemandInFullWithNoShortfall()
    {
        var result = ClusterShortageAllotter.Allot(100m, new[]
        {
            Demand(order: 1, priority: 2, Day, 30m),
            Demand(order: 2, priority: 1, Day, 20m)
        });

        Assert.Equal(30m, AllottedTo(result, order: 1));
        Assert.Equal(20m, AllottedTo(result, order: 2));
        Assert.Empty(result.Shortfalls);
    }

    [Fact]
    public void Allot_StockShort_LowestPriorityValueIsFilledFirst()
    {
        var result = ClusterShortageAllotter.Allot(50m, new[]
        {
            Demand(order: 1, priority: 3, Day, 40m),
            Demand(order: 2, priority: 1, Day.AddHours(5), 40m)
        });

        Assert.Equal(40m, AllottedTo(result, order: 2));
        Assert.Equal(10m, AllottedTo(result, order: 1));
        var shortfall = Assert.Single(result.Shortfalls);
        Assert.Equal((1L, 30m), (shortfall.OrderId, shortfall.ShortQuantity));
    }

    [Fact]
    public void Allot_EqualPriority_EarlierOrderCreationTimeIsFilledFirst()
    {
        var result = ClusterShortageAllotter.Allot(10m, new[]
        {
            Demand(order: 1, priority: 1, Day.AddMinutes(1), 10m),
            Demand(order: 2, priority: 1, Day, 10m)
        });

        Assert.Equal(10m, AllottedTo(result, order: 2));
        Assert.Equal(0m, AllottedTo(result, order: 1));
    }

    [Fact]
    public void Allot_EqualPriorityAndCreationTime_LowerOrderIdThenOrderItemIdFirst()
    {
        var ordered = ClusterShortageAllotter.OrderForAllotment(new[]
        {
            new RouteOrderDemand(9, 91, Sku, 1, Day, 1m),
            new RouteOrderDemand(4, 48, Sku, 1, Day, 1m),
            new RouteOrderDemand(4, 41, Sku, 1, Day, 1m)
        });

        Assert.Equal(new[] { (4L, 41L), (4L, 48L), (9L, 91L) }, ordered.Select(d => (d.OrderId, d.OrderItemId)));
    }

    [Fact]
    public void Allot_ZeroStock_EveryDemandIsShortInFull()
    {
        var result = ClusterShortageAllotter.Allot(0m, new[]
        {
            Demand(order: 1, priority: 1, Day, 5m),
            Demand(order: 2, priority: 2, Day, 7m)
        });

        Assert.All(result.Allotments, a => Assert.Equal(0m, a.AllottedQuantity));
        Assert.Equal(new[] { 5m, 7m }, result.Shortfalls.Select(s => s.ShortQuantity));
    }

    [Fact]
    public void Allot_ZeroQuantityDemand_GetsNothingAndIsNeverShort()
    {
        var result = ClusterShortageAllotter.Allot(5m, new[]
        {
            Demand(order: 1, priority: 1, Day, 0m),
            Demand(order: 2, priority: 2, Day, 5m)
        });

        Assert.Equal(0m, AllottedTo(result, order: 1));
        Assert.Equal(5m, AllottedTo(result, order: 2));
        Assert.Empty(result.Shortfalls);
    }

    [Fact]
    public void Allot_NegativeAvailableQty_ThrowsArgumentOutOfRange()
    {
        Assert.Throws<ArgumentOutOfRangeException>(
            () => ClusterShortageAllotter.Allot(-1m, new[] { Demand(order: 1, priority: 1, Day, 1m) }));
    }

    [Fact]
    public void Allot_NegativeDemandQuantity_ThrowsArgumentOutOfRange()
    {
        Assert.Throws<ArgumentOutOfRangeException>(
            () => ClusterShortageAllotter.Allot(10m, new[] { Demand(order: 1, priority: 1, Day, -5m) }));
    }

    [Fact]
    public void Allot_NullDemands_ThrowsArgumentNull()
    {
        Assert.Throws<ArgumentNullException>(() => ClusterShortageAllotter.Allot(10m, null!));
    }

    [Fact]
    public void Allot_DemandsForMoreThanOneSku_ThrowsArgumentException()
    {
        var demands = new[]
        {
            Demand(order: 1, priority: 1, Day, 1m),
            new RouteOrderDemand(2, 20, Sku + 1, 1, Day, 1m)
        };

        Assert.Throws<ArgumentException>(() => ClusterShortageAllotter.Allot(10m, demands));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(35)]
    [InlineData(60)]
    [InlineData(61)]
    [InlineData(1000)]
    public void Allot_TotalAllotted_IsMinOfAvailableAndTotalDemand(int available)
    {
        var demands = new[]
        {
            Demand(1, 1, Day, 10m),
            Demand(2, 2, Day, 20m),
            Demand(3, 3, Day, 30m)
        };

        var result = ClusterShortageAllotter.Allot(available, demands);

        Assert.Equal(Math.Min(available, 60m), result.Allotments.Sum(a => a.AllottedQuantity));
        Assert.Equal(Math.Max(0m, 60m - available), result.Shortfalls.Sum(s => s.ShortQuantity));
    }

    [Fact]
    public void Allot_LargeMixedSet_IsDeterministicConservesStockAndFollowsTheWaterfall()
    {
        const long maxSku = long.MaxValue; // edge: the largest SKU id
        var random = new Random(20261216);
        var demands = Enumerable.Range(1, 200)
            .Select(i => new RouteOrderDemand(
                i,
                i * 10L,
                maxSku,
                random.Next(1, 6),
                Day.AddMinutes(random.Next(0, 24 * 60)),
                random.Next(0, 50)))
            .ToList();

        // Edge rows: equal priority and equal creation time (OrderId breaks the tie), and a zero-quantity demand.
        demands.Add(new RouteOrderDemand(1001, 10010, maxSku, 1, Day, 10m));
        demands.Add(new RouteOrderDemand(1000, 10000, maxSku, 1, Day, 10m));
        demands.Add(new RouteOrderDemand(1002, 10020, maxSku, 1, Day, 0m));

        var total = demands.Sum(d => d.Quantity);
        var available = Math.Floor(total / 2);

        var result = ClusterShortageAllotter.Allot(available, demands);
        var shuffled = ClusterShortageAllotter.Allot(available, demands.OrderBy(_ => random.Next()).ToList());

        Assert.Equal(result.Allotments, shuffled.Allotments);
        Assert.Equal(result.Shortfalls, shuffled.Shortfalls);
        Assert.Equal(available, result.Allotments.Sum(a => a.AllottedQuantity));
        Assert.Equal(total - available, result.Shortfalls.Sum(s => s.ShortQuantity));
        Assert.All(result.Allotments, a => Assert.Equal(maxSku, a.SkuId));

        // Allotment follows the waterfall order, and once a demand is left short every later demand gets nothing.
        Assert.Equal(
            ClusterShortageAllotter.OrderForAllotment(demands).Select(d => d.OrderItemId),
            result.Allotments.Select(a => a.OrderItemId));
        var quantityByItem = demands.ToDictionary(d => d.OrderItemId, d => d.Quantity);
        var allotments = result.Allotments.ToList();
        var firstShort = allotments.FindIndex(a => a.AllottedQuantity < quantityByItem[a.OrderItemId]);
        Assert.True(firstShort >= 0);
        Assert.All(allotments.Skip(firstShort + 1), a => Assert.Equal(0m, a.AllottedQuantity));
        Assert.True(allotments.FindIndex(a => a.OrderId == 1000) < allotments.FindIndex(a => a.OrderId == 1001));
    }

    [Fact]
    public void Allot_InputOrderDoesNotChangeTheResult()
    {
        var demands = new[]
        {
            Demand(order: 1, priority: 4, Day, 30m),
            Demand(order: 2, priority: 1, Day, 30m),
            Demand(order: 3, priority: 2, Day, 30m)
        };

        var forward = ClusterShortageAllotter.Allot(45m, demands);
        var reversed = ClusterShortageAllotter.Allot(45m, Enumerable.Reverse(demands));

        Assert.Equal(forward.Allotments, reversed.Allotments);
        Assert.Equal(forward.Shortfalls, reversed.Shortfalls);
    }

    [Fact]
    public void Allot_AvailableExactlyEqualsDemand_NoShortfall()
    {
        var result = ClusterShortageAllotter.Allot(12m, new[]
        {
            Demand(order: 1, priority: 1, Day, 5m),
            Demand(order: 2, priority: 2, Day, 7m)
        });

        Assert.Equal(5m, AllottedTo(result, order: 1));
        Assert.Equal(7m, AllottedTo(result, order: 2));
        Assert.Empty(result.Shortfalls);
    }

    [Fact]
    public void Allot_NoDemands_ReturnsEmptyResult()
    {
        var result = ClusterShortageAllotter.Allot(100m, Array.Empty<RouteOrderDemand>());

        Assert.Empty(result.Allotments);
        Assert.Empty(result.Shortfalls);
    }

    [Fact]
    public void Allot_ResultEnumeratesItsAllotmentsInAllotmentOrder()
    {
        var result = ClusterShortageAllotter.Allot(5m, new[]
        {
            Demand(order: 1, priority: 2, Day, 5m),
            Demand(order: 2, priority: 1, Day, 5m)
        });

        Assert.Equal(result.Allotments, result.ToList());
        Assert.Equal(2L, result.First().OrderId);
    }

    // ------------------------------------------- Allot + Distribute, as Step 5 wires them together

    [Fact]
    public void AllotThenDistribute_BacksEveryAllottedQuantityWithClusterBinStockRows()
    {
        // The cluster bin's allocation rows hold 80 (row-A 50, row-B 30); the route orders need 110.
        var allotment = ClusterShortageAllotter.Allot(80m, new[]
        {
            Demand(order: 1, priority: 2, Day, 50m),
            Demand(order: 2, priority: 1, Day, 60m)
        });
        var pool = new List<(string Segment, decimal Quantity)> { ("row-A", 50m), ("row-B", 30m) };

        var parts = ClusterShortageAllotter.Distribute(pool, allotment.Allotments);

        Assert.Equal(
            new[] { (2L, "row-A", 50m), (2L, "row-B", 10m), (1L, "row-B", 20m) },
            parts.Select(p => (p.Allotment.OrderId, p.Segment, p.Quantity)));
        Assert.Equal(30m, Assert.Single(allotment.Shortfalls).ShortQuantity);
    }

    [Fact]
    public void Distribute_AllotmentsLargerThanThePool_ThrowsArgumentException()
    {
        var pool = new List<(string Segment, decimal Quantity)> { ("row-A", 5m) };

        Assert.Throws<ArgumentException>(
            () => ClusterShortageAllotter.Distribute(pool, new[] { new ClusterAllotment(1, 10, Sku, 6m) }));
    }

    [Fact]
    public void Distribute_SkipsZeroAllotmentsAndEmptySegments()
    {
        var pool = new List<(string Segment, decimal Quantity)> { ("empty", 0m), ("row-B", 5m) };
        var allotments = new[]
        {
            new ClusterAllotment(1, 10, Sku, 0m),
            new ClusterAllotment(2, 20, Sku, 5m)
        };

        var part = Assert.Single(ClusterShortageAllotter.Distribute(pool, allotments));

        Assert.Equal((2L, "row-B", 5m), (part.Allotment.OrderId, part.Segment, part.Quantity));
    }

    [Fact]
    public void Distribute_NegativeSegment_ThrowsArgumentOutOfRange()
    {
        var pool = new List<(string Segment, decimal Quantity)> { ("row-A", -1m) };

        Assert.Throws<ArgumentOutOfRangeException>(
            () => ClusterShortageAllotter.Distribute(pool, Array.Empty<ClusterAllotment>()));
    }

    // ---------------------------------------------------------------- helpers

    private static RouteOrderDemand Demand(long order, int priority, DateTime createdAt, decimal qty) =>
        new(order, order * 10, Sku, priority, createdAt, qty);

    private static decimal AllottedTo(ClusterAllotmentResult result, long order) =>
        result.Allotments.Where(a => a.OrderId == order).Sum(a => a.AllottedQuantity);
}

// DEMO-5 Cluster to Route: the Step 5 split rule (CR-03/CR-04) and the ticket's acceptance criteria (AC-23, AC-24,
// AC-25) run through the pure rules that Step5BreakIntoPickLists delegates to (ClusterToRouteRules and
// ClusterShortageAllotter). Step 5 itself needs EF and Wms.Domain, and neither is in this repository.
public class Step5SplitRuleTests
{
    private const long ClusterStation1 = 1;
    private const long ClusterStation2 = 2;
    private static readonly Guid Ambient = new("8f6a6c1e-0d7a-4f43-9b0e-3c1d2a5b6e70");
    private static readonly Guid Chilled = new("1b2c3d4e-5f60-4718-8a9b-0c1d2e3f4a5b");
    private static readonly DateTime Day = new(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc);

    // ------------------------------------------- split rule (unit)

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FirstLine_AlwaysStartsAPickList(bool isClusterToRoute)
    {
        Assert.True(ClusterToRouteRules.ShouldStartNewPickList(null, Key(), isClusterToRoute));
    }

    [Fact]
    public void SwitchOff_DropLocationChange_StartsNewPickList()
    {
        Assert.True(ClusterToRouteRules.ShouldStartNewPickList(Key(drop: 501), Key(drop: 502), isClusterToRoute: false));
    }

    [Fact]
    public void SwitchOff_SameKey_KeepsTheCurrentPickList()
    {
        Assert.False(ClusterToRouteRules.ShouldStartNewPickList(Key(), Key(), isClusterToRoute: false));
    }

    [Fact]
    public void SwitchOn_OnlyDropLocationDiffers_KeepsTheCurrentPickList()
    {
        Assert.False(ClusterToRouteRules.ShouldStartNewPickList(Key(drop: 501), Key(drop: 502), isClusterToRoute: true));
    }

    [Fact]
    public void SwitchOff_PriorityChange_StartsNewPickList()
    {
        Assert.True(ClusterToRouteRules.ShouldStartNewPickList(Key(priority: 1), Key(priority: 4), isClusterToRoute: false));
    }

    [Fact]
    public void SwitchOn_OnlyPriorityDiffers_KeepsTheCurrentPickList()
    {
        Assert.False(ClusterToRouteRules.ShouldStartNewPickList(Key(priority: 1), Key(priority: 5), isClusterToRoute: true));
    }

    [Fact]
    public void SwitchOn_ClusterBinChanges_StartsNewPickList()
    {
        Assert.True(ClusterToRouteRules.ShouldStartNewPickList(
            Key(bin: ClusterStation1), Key(bin: ClusterStation2), isClusterToRoute: true));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void IsFromClusterBinChange_StartsNewPickListInBothModes(bool isClusterToRoute)
    {
        // Cluster-bin and storage-bin lines never share a pick list.
        Assert.True(ClusterToRouteRules.ShouldStartNewPickList(
            Key(fromCluster: true), Key(fromCluster: false), isClusterToRoute));
    }

    [Fact]
    public void SwitchOn_StorageTypeOrSkillChanges_StartsNewPickList()
    {
        Assert.True(ClusterToRouteRules.ShouldStartNewPickList(Key(storage: Ambient), Key(storage: Chilled), isClusterToRoute: true));
        Assert.True(ClusterToRouteRules.ShouldStartNewPickList(Key(skill: 9), Key(skill: null), isClusterToRoute: true));
    }

    // ------------------------------------------- CR-03 / CR-04 / AC-24: one pick list per cluster bin, several drops

    [Fact]
    public void AC24_150AtClusterStation1ForRoutesNeeding50_60_40_GivesOnePickListWithThreeDropOffPoints()
    {
        var allotment = ClusterShortageAllotter.Allot(150m, new[]
        {
            new RouteOrderDemand(1, 10, 7, 4, Day, 50m),
            new RouteOrderDemand(2, 20, 7, 4, Day.AddMinutes(1), 60m),
            new RouteOrderDemand(3, 30, 7, 4, Day.AddMinutes(2), 40m)
        });
        var drops = new Dictionary<long, long> { [1] = 501, [2] = 502, [3] = 503 };

        Assert.Empty(allotment.Shortfalls);
        Assert.Equal(1, CountPickLists(allotment.Allotments.Select(a => Key(drop: drops[a.OrderId])), isClusterToRoute: true));

        var points = ClusterToRouteRules.SummarizeDropOffPoints(
            allotment.Allotments.Select(a => ((long?)drops[a.OrderId], a.AllottedQuantity)));

        Assert.Equal(
            new[] { new DropOffPoint(501, 50m), new DropOffPoint(502, 60m), new DropOffPoint(503, 40m) },
            points);
        Assert.Equal(150m, points.Sum(p => p.Quantity));
    }

    [Fact]
    public void SwitchOff_SameLines_StillSplitPerDropLocation()
    {
        // Regression: with the switch off, generation is unchanged (one pick list per drop location).
        var keys = new[] { Key(drop: 501), Key(drop: 502), Key(drop: 503) };

        Assert.Equal(3, CountPickLists(keys, isClusterToRoute: false));
    }

    [Fact]
    public void CR03_TwoClusterBins_GiveOnePickListPerClusterBin()
    {
        var keys = new[]
        {
            Key(bin: ClusterStation1, drop: 501),
            Key(bin: ClusterStation1, drop: 502),
            Key(bin: ClusterStation2, drop: 501),
            Key(bin: ClusterStation2, drop: 503)
        };

        Assert.Equal(2, CountPickLists(keys, isClusterToRoute: true));
    }

    [Fact]
    public void SummarizeDropOffPoints_SameDropTwice_SumsInFirstSeenOrder()
    {
        var points = ClusterToRouteRules.SummarizeDropOffPoints(new (long? DropLocationId, decimal Quantity)[]
        {
            (502, 10m),
            (501, 5m),
            (502, 15m)
        });

        Assert.Equal(new[] { new DropOffPoint(502, 25m), new DropOffPoint(501, 5m) }, points);
    }

    [Fact]
    public void SummarizeDropOffPoints_NoLines_IsEmpty()
    {
        Assert.Empty(ClusterToRouteRules.SummarizeDropOffPoints(Array.Empty<(long? DropLocationId, decimal Quantity)>()));
    }

    // ------------------------------------------- CR-02 / AC-23: orders without a route are nudged, never block

    [Fact]
    public void AC23_SwitchOnWithOneOrderWithoutRoute_NudgesItAndCoversTheRoutedOrders()
    {
        var orders = new long[] { 1, 2, 3 };
        var routed = new HashSet<long> { 1, 3 };
        var lines = new (long OrderId, PickListSplitKey Key, decimal Qty)[]
        {
            (1, Key(drop: 501), 10m),
            (2, Key(drop: null), 20m),
            (3, Key(drop: 503), 30m)
        };

        var nudged = ClusterToRouteRules.OrdersWithoutRoute(orders, routed);
        var covered = lines.Where(l => !nudged.Contains(l.OrderId)).ToList();

        Assert.Equal(new long[] { 2 }, nudged);
        Assert.Equal(1, CountPickLists(covered.Select(l => l.Key), isClusterToRoute: true));
        Assert.Equal(
            new[] { new DropOffPoint(501, 10m), new DropOffPoint(503, 30m) },
            ClusterToRouteRules.SummarizeDropOffPoints(covered.Select(l => (l.Key.DropLocationId, l.Qty))));
    }

    [Fact]
    public void OrdersWithoutRoute_EveryOrderRouted_NoNudge()
    {
        Assert.Empty(ClusterToRouteRules.OrdersWithoutRoute(new long[] { 1, 2 }, new HashSet<long> { 1, 2 }));
    }

    [Fact]
    public void OrdersWithoutRoute_DuplicateOrderIds_ReportedOnceInInputOrder()
    {
        Assert.Equal(new long[] { 7, 4 }, ClusterToRouteRules.OrdersWithoutRoute(new long[] { 7, 4, 7, 4 }, new HashSet<long>()));
    }

    [Fact]
    public void OrdersWithoutRoute_NullArguments_Throw()
    {
        Assert.Throws<ArgumentNullException>(() => ClusterToRouteRules.OrdersWithoutRoute(null!, new HashSet<long>()));
        Assert.Throws<ArgumentNullException>(() => ClusterToRouteRules.OrdersWithoutRoute(new long[] { 1 }, null!));
    }

    // ------------------------------------------- CR-05 / AC-25: shortage allotted, still one multi-drop pick list

    [Fact]
    public void AC25_200RequiredAnd80Available_AllottedByPriorityThenEarlierCreation_OnOnePickList()
    {
        var drops = new Dictionary<long, long> { [1] = 501, [2] = 502, [3] = 503, [4] = 504 };
        var allotment = ClusterShortageAllotter.Allot(80m, new[]
        {
            new RouteOrderDemand(1, 10, 7, 2, Day, 50m),
            new RouteOrderDemand(2, 20, 7, 1, Day.AddHours(2), 60m),
            new RouteOrderDemand(3, 30, 7, 1, Day.AddHours(1), 40m),
            new RouteOrderDemand(4, 40, 7, 3, Day, 50m)
        });

        var picked = allotment.Allotments.Where(a => a.AllottedQuantity > 0).ToList();

        // Priority 1 first, the earlier-created order (3) before the later one (2); priorities 2 and 3 get nothing.
        Assert.Equal(new long[] { 3, 2 }, picked.Select(a => a.OrderId));
        Assert.Equal(new[] { 40m, 40m }, picked.Select(a => a.AllottedQuantity));
        Assert.Equal(new long[] { 2, 1, 4 }, allotment.Shortfalls.Select(s => s.OrderId));
        Assert.Equal(120m, allotment.Shortfalls.Sum(s => s.ShortQuantity));

        Assert.Equal(1, CountPickLists(picked.Select(a => Key(drop: drops[a.OrderId])), isClusterToRoute: true));
        Assert.Equal(
            new[] { new DropOffPoint(503, 40m), new DropOffPoint(502, 40m) },
            ClusterToRouteRules.SummarizeDropOffPoints(picked.Select(a => ((long?)drops[a.OrderId], a.AllottedQuantity))));
    }

    // ------------------------------------------- MaxUniqueSkus (plan: ShouldStartNewPickList with the SKU limit)

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SameKey_UniqueSkusWithinLimit_KeepsTheCurrentPickList(bool isClusterToRoute)
    {
        Assert.False(ClusterToRouteRules.ShouldStartNewPickList(Key(), Key(), uniqueSkusInCurrent: 30, maxUniqueSkus: 30, isClusterToRoute));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SameKey_MaxUniqueSkusReached_StartsNewPickList(bool isClusterToRoute)
    {
        Assert.True(ClusterToRouteRules.ShouldStartNewPickList(Key(), Key(), uniqueSkusInCurrent: 31, maxUniqueSkus: 30, isClusterToRoute));
    }

    [Fact]
    public void SwitchOn_OnlyDropLocationDiffers_WithinSkuLimit_KeepsTheCurrentPickList()
    {
        Assert.False(ClusterToRouteRules.ShouldStartNewPickList(
            Key(drop: 501), Key(drop: 502), uniqueSkusInCurrent: 2, maxUniqueSkus: 30, isClusterToRoute: true));
    }

    [Fact]
    public void SwitchOff_DropLocationChange_WithinSkuLimit_StillStartsNewPickList()
    {
        Assert.True(ClusterToRouteRules.ShouldStartNewPickList(
            Key(drop: 501), Key(drop: 502), uniqueSkusInCurrent: 1, maxUniqueSkus: 30, isClusterToRoute: false));
    }

    [Fact]
    public void MaxUniqueSkusZeroOrLess_MeansNoLimit()
    {
        Assert.False(ClusterToRouteRules.ShouldStartNewPickList(Key(), Key(), uniqueSkusInCurrent: 500, maxUniqueSkus: 0, isClusterToRoute: true));
        Assert.False(ClusterToRouteRules.ShouldStartNewPickList(Key(), Key(), uniqueSkusInCurrent: 500, maxUniqueSkus: -1, isClusterToRoute: false));
    }

    [Fact]
    public void NegativeUniqueSkuCount_Throws()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            ClusterToRouteRules.ShouldStartNewPickList(Key(), Key(), uniqueSkusInCurrent: -1, maxUniqueSkus: 30, isClusterToRoute: true));
    }

    [Fact]
    public void SwitchOn_OneClusterBinThreeRoutesThreeSkus_MaxTwoSkus_SplitsIntoTwoMultiDropPickLists()
    {
        // Same cluster bin, three drops and three SKUs: the drop changes never split, the SKU limit does.
        var lines = new (PickListSplitKey Key, long SkuId)[]
        {
            (Key(drop: 501), 100),
            (Key(drop: 502), 100),
            (Key(drop: 502), 200),
            (Key(drop: 503), 300)
        };

        Assert.Equal(2, CountPickListsWithSkuLimit(lines, maxUniqueSkus: 2, isClusterToRoute: true));
        Assert.Equal(1, CountPickListsWithSkuLimit(lines, maxUniqueSkus: 30, isClusterToRoute: true));
        Assert.Equal(3, CountPickListsWithSkuLimit(lines, maxUniqueSkus: 30, isClusterToRoute: false));
    }

    // ---------------------------------------------------------------- helpers

    // Mirrors Step5BreakIntoPickLists.BuildPickListDrafts: the unique-SKU count includes the current line's SKU.
    private static int CountPickListsWithSkuLimit(
        IEnumerable<(PickListSplitKey Key, long SkuId)> lines,
        int maxUniqueSkus,
        bool isClusterToRoute)
    {
        PickListSplitKey? previous = null;
        var skus = new HashSet<long>();
        var count = 0;
        foreach (var (key, skuId) in lines)
        {
            var uniqueWithLine = skus.Count + (skus.Contains(skuId) ? 0 : 1);
            if (ClusterToRouteRules.ShouldStartNewPickList(previous, key, uniqueWithLine, maxUniqueSkus, isClusterToRoute))
            {
                count++;
                skus.Clear();
            }

            skus.Add(skuId);
            previous = key;
        }

        return count;
    }

    private static PickListSplitKey Key(
        long? drop = 501,
        long bin = ClusterStation1,
        int priority = 4,
        Guid? storage = null,
        long? skill = 9,
        bool fromCluster = true) =>
        new(drop, storage ?? Ambient, priority, skill, fromCluster, bin);

    private static int CountPickLists(IEnumerable<PickListSplitKey> keys, bool isClusterToRoute)
    {
        PickListSplitKey? previous = null;
        var count = 0;
        foreach (var key in keys)
        {
            if (ClusterToRouteRules.ShouldStartNewPickList(previous, key, isClusterToRoute))
                count++;
            previous = key;
        }

        return count;
    }
}

// DEMO-5 regression guards. (1) With the switch off, the shared split rule must decide exactly like the inline rule
// Step5BreakIntoPickLists.BuildPickListDrafts used before DEMO-5 (copied verbatim below), for every combination of
// key differences and every unique-SKU count around the limit. (2) With the switch on, only DropLocationId and
// Priority are ignored. (3) Allot and Distribute conserve stock for any input (property checks, fixed seeds).
public class ClusterToRouteRegressionTests
{
    // One bit per PickListSplitKey field that may differ between the previous line and the current one.
    private const int DiffDrop = 1, DiffStorage = 2, DiffPriority = 4, DiffSkill = 8, DiffFromCluster = 16, DiffBin = 32;
    private const int AllDiffMasks = 64;

    private static readonly Guid Ambient = new("8f6a6c1e-0d7a-4f43-9b0e-3c1d2a5b6e70");
    private static readonly Guid Chilled = new("1b2c3d4e-5f60-4718-8a9b-0c1d2e3f4a5b");
    private static readonly DateTime Day = new(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void SwitchOff_EveryKeyDifferenceAndSkuCount_DecidesLikeThePreDemo5Rule()
    {
        for (var mask = 0; mask < AllDiffMasks; mask++)
        {
            var (previous, current) = KeysDifferingBy(mask);

            foreach (var maxUniqueSkus in new[] { 1, 3, 30 })
            {
                for (var skusInCurrent = 1; skusInCurrent <= maxUniqueSkus; skusInCurrent++)
                {
                    foreach (var lineSkuAlreadyInCurrent in new[] { false, true })
                    {
                        var uniqueSkusWithLine = skusInCurrent + (lineSkuAlreadyInCurrent ? 0 : 1);
                        var expected = PreDemo5StartsNewPickList(previous, current, skusInCurrent, lineSkuAlreadyInCurrent, maxUniqueSkus);
                        var actual = ClusterToRouteRules.ShouldStartNewPickList(
                            previous, current, uniqueSkusWithLine, maxUniqueSkus, isClusterToRoute: false);

                        Assert.True(
                            expected == actual,
                            $"mask {mask}, max {maxUniqueSkus}, skus {skusInCurrent}, sku already in list {lineSkuAlreadyInCurrent}: expected {expected}, got {actual}");
                    }
                }
            }
        }
    }

    [Fact]
    public void SwitchOff_ClusterBinChangeAlone_DoesNotSplit()
    {
        // The pre-DEMO-5 rule never compared the From bin; only Cluster to Route splits per cluster bin.
        var (previous, current) = KeysDifferingBy(DiffBin);

        Assert.False(ClusterToRouteRules.ShouldStartNewPickList(previous, current, isClusterToRoute: false));
        Assert.True(ClusterToRouteRules.ShouldStartNewPickList(previous, current, isClusterToRoute: true));
    }

    [Fact]
    public void SwitchOn_OnlyDropLocationAndPriorityAreIgnored_AnyOtherKeyDifferenceSplits()
    {
        const int splittingFields = DiffStorage | DiffSkill | DiffFromCluster | DiffBin;

        for (var mask = 0; mask < AllDiffMasks; mask++)
        {
            var (previous, current) = KeysDifferingBy(mask);
            var expected = (mask & splittingFields) != 0;

            Assert.True(
                expected == ClusterToRouteRules.ShouldStartNewPickList(previous, current, isClusterToRoute: true),
                $"mask {mask}: expected {expected}");
        }
    }

    [Fact]
    public void Allot_RandomDemands_EveryItemIsAllottedOnceAndAllottedPlusShortEqualsItsDemand()
    {
        var random = new Random(25);
        for (var run = 0; run < 200; run++)
        {
            var demands = RandomDemands(random);
            var available = (decimal)random.Next(0, 120);

            var result = ClusterShortageAllotter.Allot(available, demands);

            Assert.Equal(demands.Count, result.Allotments.Count);
            foreach (var demand in demands)
            {
                var allotted = Assert.Single(result.Allotments, a => a.OrderItemId == demand.OrderItemId).AllottedQuantity;
                var shortQty = result.Shortfalls.Where(s => s.OrderItemId == demand.OrderItemId).Sum(s => s.ShortQuantity);

                Assert.InRange(allotted, 0m, demand.Quantity);
                Assert.Equal(demand.Quantity, allotted + shortQty);
            }

            Assert.Equal(Math.Min(available, demands.Sum(d => d.Quantity)), result.Allotments.Sum(a => a.AllottedQuantity));
        }
    }

    [Fact]
    public void Distribute_RandomPools_BacksEachAllotmentExactlyAndNeverOverdrawsASegment()
    {
        var random = new Random(26);
        for (var run = 0; run < 200; run++)
        {
            var pool = Enumerable.Range(0, random.Next(1, 6))
                .Select(i => (Segment: i, Quantity: (decimal)random.Next(0, 40)))
                .ToList();
            var allotment = ClusterShortageAllotter.Allot(pool.Sum(p => p.Quantity), RandomDemands(random));

            var parts = ClusterShortageAllotter.Distribute(pool, allotment.Allotments);

            Assert.All(parts, p => Assert.True(p.Quantity > 0));
            foreach (var a in allotment.Allotments)
                Assert.Equal(a.AllottedQuantity, parts.Where(p => p.Allotment.OrderItemId == a.OrderItemId).Sum(p => p.Quantity));
            foreach (var (segment, quantity) in pool)
                Assert.True(parts.Where(p => p.Segment == segment).Sum(p => p.Quantity) <= quantity, $"segment {segment} overdrawn");

            // Stock rows are consumed in pool order (Step 5 passes the cluster bin's allocation rows in their order).
            var segments = parts.Select(p => p.Segment).ToList();
            Assert.Equal(segments.OrderBy(s => s), segments);
        }
    }

    // ---------------------------------------------------------------- helpers

    // Verbatim from Step5BreakIntoPickLists.BuildPickListDrafts before DEMO-5, for a pick list that already exists
    // (current is not null): keyChanged || skuLimitExceeded.
    private static bool PreDemo5StartsNewPickList(
        PickListSplitKey current,
        PickListSplitKey line,
        int skusInCurrent,
        bool lineSkuAlreadyInCurrent,
        int effectiveMaxSkus)
    {
        var keyChanged = line.DropLocationId != current.DropLocationId
                         || line.StorageTypeId != current.StorageTypeId
                         || line.Priority != current.Priority
                         || line.SkillId != current.SkillId
                         || line.IsFromClusterBin != current.IsFromClusterBin;

        var skuLimitExceeded = !lineSkuAlreadyInCurrent && skusInCurrent >= effectiveMaxSkus;

        return keyChanged || skuLimitExceeded;
    }

    private static (PickListSplitKey Previous, PickListSplitKey Current) KeysDifferingBy(int mask)
    {
        var previous = new PickListSplitKey(501L, Ambient, 4, 9L, true, 1L);
        var current = new PickListSplitKey(
            (mask & DiffDrop) != 0 ? 502L : 501L,
            (mask & DiffStorage) != 0 ? Chilled : Ambient,
            (mask & DiffPriority) != 0 ? 5 : 4,
            (mask & DiffSkill) != 0 ? (long?)null : 9L,
            (mask & DiffFromCluster) == 0,
            (mask & DiffBin) != 0 ? 2L : 1L);

        return (previous, current);
    }

    private static List<RouteOrderDemand> RandomDemands(Random random) =>
        Enumerable.Range(1, random.Next(1, 8))
            .Select(i => new RouteOrderDemand(
                i,
                i * 10L,
                7L,
                random.Next(1, 4),
                Day.AddMinutes(random.Next(0, 100)),
                random.Next(0, 30)))
            .ToList();
}

// DEMO-5 wiring: the Cluster to Route switch is PickListSettings.EnableClusterToRoute, bound from the "PickListSettings"
// section. It is off unless configured, it leaves the existing defaults alone, and the shipped
// Wms.PickList.Api/appsettings.json keeps it off and holds no connection string or password (those come from user
// secrets or the environment).
public class ClusterToRouteSwitchTests
{
    private const string ApiAppSettings = "Wms.PickList.Api/appsettings.json";

    private static readonly JsonDocumentOptions JsonOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    [Fact]
    public void Settings_SwitchIsOffUnlessConfigured_AndExistingDefaultsAreUnchanged()
    {
        var settings = new PickListSettings();

        Assert.False(settings.EnableClusterToRoute);
        Assert.Equal(30, settings.MaxUniqueSkus);
        Assert.Equal(20, settings.ClusterCapacity);
        Assert.Equal("PickListSettings", PickListSettings.SectionName);
    }

    [Fact]
    public void AppSettings_ShipsTheSwitchOffInThePickListSettingsSection()
    {
        using var json = JsonDocument.Parse(File.ReadAllText(FindRepoFile(ApiAppSettings)), JsonOptions);

        var section = json.RootElement.GetProperty(PickListSettings.SectionName);

        Assert.Equal(JsonValueKind.False, section.GetProperty(nameof(PickListSettings.EnableClusterToRoute)).ValueKind);
    }

    [Fact]
    public void AppSettings_HoldsNoConnectionStringOrPassword()
    {
        var text = File.ReadAllText(FindRepoFile(ApiAppSettings));
        using var json = JsonDocument.Parse(text, JsonOptions);

        Assert.False(json.RootElement.TryGetProperty("ConnectionStrings", out _));
        Assert.DoesNotContain("password", text, StringComparison.OrdinalIgnoreCase);
    }

    // Walks up from the test output folder (bin/<configuration>/<tfm>) to the repository root.
    private static string FindRepoFile(string relativePath)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, relativePath);
            if (File.Exists(candidate))
                return candidate;
        }

        throw new FileNotFoundException($"{relativePath} was not found above {AppContext.BaseDirectory}.", relativePath);
    }
}
