using Wms.PickList.Application.Services.Generation;
using Xunit;

namespace Wms.PickList.Allocation.Tests;

// DEMO-5 / CR-05 / AC-25: when cluster stock is short, it is allotted by order priority,
// then order creation time (earliest first), then OrderId and OrderItemId, giving each demand
// Math.Min(demand.Quantity, remaining). Negative inputs throw ArgumentOutOfRangeException.
public class ClusterShortageAllotterTests
{
    [Fact]
    public void Allot_ShortStock_AllotsByPriorityThenOrderDateEarliestFirst()
    {
        var day0 = new DateTime(2026, 1, 1, 8, 0, 0, DateTimeKind.Utc);

        // 200 required, 80 available (AC-25)
        var result = ClusterShortageAllotter.Allot(80m, new[]
        {
            NewDemand(order: 1, priority: 2, day0.AddDays(1), 50m, item: 11),
            NewDemand(order: 2, priority: 1, day0.AddDays(2), 50m, item: 21),
            NewDemand(order: 3, priority: 1, day0.AddDays(1), 40m, item: 31),
            NewDemand(order: 4, priority: 3, day0, 60m, item: 41)
        });

        Assert.Equal(40m, Allotted(result, 31)); // priority 1, earliest
        Assert.Equal(40m, Allotted(result, 21)); // priority 1, later -> remaining 40
        Assert.Equal(0m, Allotted(result, 11));  // priority 2 -> nothing left
        Assert.Equal(0m, Allotted(result, 41));  // priority 3, despite earliest date
        Assert.Equal(80m, result.Allotments.Sum(a => a.AllottedQuantity));
    }

    [Fact]
    public void Allot_EnoughStock_AllotsFullDemandQuantities()
    {
        var day0 = new DateTime(2026, 1, 1, 8, 0, 0, DateTimeKind.Utc);

        var result = ClusterShortageAllotter.Allot(150m, new[]
        {
            NewDemand(order: 1, priority: 1, day0, 50m, item: 11),
            NewDemand(order: 2, priority: 1, day0.AddHours(1), 60m, item: 21),
            NewDemand(order: 3, priority: 2, day0, 40m, item: 31)
        });

        Assert.Equal(50m, Allotted(result, 11));
        Assert.Equal(60m, Allotted(result, 21));
        Assert.Equal(40m, Allotted(result, 31));
        Assert.Empty(result.Shortfalls);
    }

    [Fact]
    public void Allot_NegativeAvailableQty_ThrowsArgumentOutOfRange()
    {
        var demands = new[] { NewDemand(order: 1, priority: 1, DateTime.UtcNow, 10m, item: 11) };

        Assert.Throws<ArgumentOutOfRangeException>(() => ClusterShortageAllotter.Allot(-1m, demands));
    }

    [Fact]
    public void Allot_NegativeDemandQuantity_ThrowsArgumentOutOfRange()
    {
        var demands = new[] { NewDemand(order: 1, priority: 1, DateTime.UtcNow, -5m, item: 11) };

        Assert.Throws<ArgumentOutOfRangeException>(() => ClusterShortageAllotter.Allot(10m, demands));
    }

    // ------------------------------------------- typed: AC-25 shortfalls, tie-breaks, boundaries

    private const long Sku = 7;
    private static readonly DateTime Day = new(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void AC25_200Required80Available_ReportsShortfallForEveryUnmetDemand()
    {
        // Required 50 + 60 + 40 + 50 = 200, available 80.
        var result = ClusterShortageAllotter.Allot(80m, new[]
        {
            NewDemand(order: 1, priority: 4, Day.AddHours(1), 50m),
            NewDemand(order: 2, priority: 2, Day.AddHours(3), 60m),
            NewDemand(order: 3, priority: 4, Day, 40m),
            NewDemand(order: 4, priority: 5, Day, 50m)
        });

        // Priority 2 first (60), then priority 4 earliest created (order 3 gets the last 20), the rest get nothing.
        Assert.Equal(new long[] { 2, 3, 1, 4 }, result.Allotments.Select(a => a.OrderId));
        Assert.Equal(new[] { 60m, 20m, 0m, 0m }, result.Allotments.Select(a => a.AllottedQuantity));
        Assert.Equal(new long[] { 3, 1, 4 }, result.Shortfalls.Select(s => s.OrderId));
        Assert.Equal(new[] { 20m, 50m, 50m }, result.Shortfalls.Select(s => s.ShortQuantity));
        Assert.Equal(120m, result.Shortfalls.Sum(s => s.ShortQuantity));
    }

    [Fact]
    public void Allot_SamePriorityAndOrderDate_TieBrokenByOrderIdThenOrderItemId()
    {
        var ordered = ClusterShortageAllotter.OrderForAllotment(new[]
        {
            NewDemand(order: 9, priority: 1, Day, 1m, item: 1),
            NewDemand(order: 3, priority: 1, Day, 1m, item: 8),
            NewDemand(order: 3, priority: 1, Day, 1m, item: 2)
        });

        Assert.Equal(new[] { (3L, 2L), (3L, 8L), (9L, 1L) }, ordered.Select(d => (d.OrderId, d.OrderItemId)));
    }

    [Fact]
    public void Allot_InputOrderDoesNotChangeTheResult()
    {
        var demands = new[]
        {
            NewDemand(order: 1, priority: 4, Day, 30m),
            NewDemand(order: 2, priority: 1, Day, 30m),
            NewDemand(order: 3, priority: 2, Day, 30m)
        };

        var forward = ClusterShortageAllotter.Allot(45m, demands);
        var reversed = ClusterShortageAllotter.Allot(45m, Enumerable.Reverse(demands));

        Assert.Equal(forward.Allotments, reversed.Allotments);
        Assert.Equal(forward.Shortfalls, reversed.Shortfalls);
    }

    [Fact]
    public void Allot_ResultEnumeratesItsAllotmentsInAllotmentOrder()
    {
        var result = ClusterShortageAllotter.Allot(5m, new[]
        {
            NewDemand(order: 1, priority: 2, Day, 5m),
            NewDemand(order: 2, priority: 1, Day, 5m)
        });

        Assert.Equal(result.Allotments, result.ToList());
        Assert.Equal(2L, result.First().OrderId);
    }

    [Fact]
    public void Allot_ZeroAvailable_EveryDemandIsShortInFull()
    {
        var result = ClusterShortageAllotter.Allot(0m, new[]
        {
            NewDemand(order: 1, priority: 1, Day, 5m),
            NewDemand(order: 2, priority: 2, Day, 7m)
        });

        Assert.All(result.Allotments, a => Assert.Equal(0m, a.AllottedQuantity));
        Assert.Equal(new[] { 5m, 7m }, result.Shortfalls.Select(s => s.ShortQuantity));
    }

    [Fact]
    public void Allot_AvailableExactlyEqualsDemand_NoShortfall()
    {
        var result = ClusterShortageAllotter.Allot(12m, new[]
        {
            NewDemand(order: 1, priority: 1, Day, 5m),
            NewDemand(order: 2, priority: 2, Day, 7m)
        });

        Assert.Equal(new[] { 5m, 7m }, result.Allotments.Select(a => a.AllottedQuantity));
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
    public void Allot_ZeroQuantityDemand_IsAllottedZeroAndNotShort()
    {
        var result = ClusterShortageAllotter.Allot(0m, new[] { NewDemand(order: 1, priority: 1, Day, 0m) });

        Assert.Equal(0m, Assert.Single(result.Allotments).AllottedQuantity);
        Assert.Empty(result.Shortfalls);
    }

    [Fact]
    public void Allot_DemandsForDifferentSkus_ThrowsArgumentException()
    {
        var demands = new[]
        {
            NewDemand(order: 1, priority: 1, Day, 1m),
            new RouteOrderDemand(2, 20, Sku + 1, 1, Day, 1m)
        };

        Assert.Throws<ArgumentException>(() => ClusterShortageAllotter.Allot(10m, demands));
    }

    [Fact]
    public void Allot_NullDemands_ThrowsArgumentNullException()
    {
        Assert.Throws<ArgumentNullException>(() => ClusterShortageAllotter.Allot(10m, null!));
    }

    // ------------------------------------------- typed: Distribute backs allotments with real stock rows

    [Fact]
    public void Distribute_SplitsAllotmentsAcrossPoolSegmentsInOrder()
    {
        var pool = new List<(string Segment, decimal Quantity)> { ("row-A", 50m), ("row-B", 30m) };
        var allotments = new[]
        {
            new ClusterAllotment(2, 20, Sku, 60m),
            new ClusterAllotment(3, 30, Sku, 20m)
        };

        var parts = ClusterShortageAllotter.Distribute(pool, allotments);

        Assert.Equal(
            new[] { (2L, "row-A", 50m), (2L, "row-B", 10m), (3L, "row-B", 20m) },
            parts.Select(p => (p.Allotment.OrderId, p.Segment, p.Quantity)));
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
    public void Distribute_AllotmentsLargerThanPool_ThrowsArgumentException()
    {
        var pool = new List<(string Segment, decimal Quantity)> { ("row-A", 5m) };

        Assert.Throws<ArgumentException>(
            () => ClusterShortageAllotter.Distribute(pool, new[] { new ClusterAllotment(1, 10, Sku, 6m) }));
    }

    [Fact]
    public void Distribute_NegativeSegment_ThrowsArgumentOutOfRange()
    {
        var pool = new List<(string Segment, decimal Quantity)> { ("row-A", -1m) };

        Assert.Throws<ArgumentOutOfRangeException>(
            () => ClusterShortageAllotter.Distribute(pool, Array.Empty<ClusterAllotment>()));
    }

    private static RouteOrderDemand NewDemand(long order, int priority, DateTime createdAt, decimal qty, long? item = null) =>
        new(order, item ?? order * 10, Sku, priority, createdAt, qty);

    // ------------------------------------------- large mixed set: deterministic, conserves stock, waterfall

    [Fact]
    public void Allot_LargeMixedSet_IsDeterministicConservesStockAndFillsInWaterfallOrder()
    {
        var random = new Random(20261216);
        var demands = Enumerable.Range(1, 200)
            .Select(i => NewDemand(
                order: i,
                priority: random.Next(1, 6),
                Day.AddMinutes(random.Next(0, 24 * 60)),
                random.Next(0, 50)))
            .ToList();

        // Equal priority and equal creation time: OrderId breaks the tie.
        demands.Add(NewDemand(order: 1001, priority: 1, Day, 10m));
        demands.Add(NewDemand(order: 1000, priority: 1, Day, 10m));

        var total = demands.Sum(d => d.Quantity);
        var available = Math.Floor(total / 2);

        var result = ClusterShortageAllotter.Allot(available, demands);
        var reversed = ClusterShortageAllotter.Allot(available, Enumerable.Reverse(demands));

        Assert.Equal(result.Allotments, reversed.Allotments);
        Assert.Equal(result.Shortfalls, reversed.Shortfalls);
        Assert.Equal(Math.Min(available, total), result.Allotments.Sum(a => a.AllottedQuantity));
        Assert.Equal(total - available, result.Shortfalls.Sum(s => s.ShortQuantity));

        // Waterfall: after the first demand left short, every later demand gets nothing.
        var quantityByItem = demands.ToDictionary(d => d.OrderItemId, d => d.Quantity);
        var allotments = result.Allotments.ToList();
        var firstShort = allotments.FindIndex(a => a.AllottedQuantity < quantityByItem[a.OrderItemId]);
        Assert.True(firstShort >= 0);
        Assert.All(allotments.Skip(firstShort + 1), a => Assert.Equal(0m, a.AllottedQuantity));
        Assert.True(allotments.FindIndex(a => a.OrderId == 1000) < allotments.FindIndex(a => a.OrderId == 1001));
    }

    // ---------------------------------------------------------------- helpers

    private static decimal Allotted(ClusterAllotmentResult result, long orderItemId) =>
        result.Allotments.Where(a => a.OrderItemId == orderItemId).Sum(a => a.AllottedQuantity);
}

// DEMO-5 Cluster to Route: the Step 5 split rule (CR-03/CR-04, AC-24), the drop-off points of one pick list and the
// CR-02 no-route nudge (AC-23). Step5BreakIntoPickLists.ShouldStartNewPickList and SummarizeDropOffPoints delegate
// to ClusterToRouteRules, which is pure and compiled into this assembly.
public class Step5SplitRuleTests
{
    private const long ClusterStation1 = 1;
    private const long ClusterStation2 = 2;
    private static readonly Guid Ambient = new("8f6a6c1e-0d7a-4f43-9b0e-3c1d2a5b6e70");
    private static readonly Guid Chilled = new("1b2c3d4e-5f60-4718-8a9b-0c1d2e3f4a5b");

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

    // ------------------------------------------- split rule

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FirstLine_AlwaysStartsAPickList(bool isClusterToRoute)
    {
        Assert.True(ClusterToRouteRules.ShouldStartNewPickList(null, Key(), isClusterToRoute));
    }

    [Fact]
    public void DefaultMode_DropLocationChange_StartsNewPickList()
    {
        Assert.True(ClusterToRouteRules.ShouldStartNewPickList(Key(drop: 501), Key(drop: 502), isClusterToRoute: false));
    }

    [Fact]
    public void DefaultMode_PriorityChange_StartsNewPickList()
    {
        Assert.True(ClusterToRouteRules.ShouldStartNewPickList(Key(priority: 1), Key(priority: 4), isClusterToRoute: false));
    }

    [Fact]
    public void DefaultMode_SameKey_KeepsTheCurrentPickList()
    {
        Assert.False(ClusterToRouteRules.ShouldStartNewPickList(Key(), Key(), isClusterToRoute: false));
    }

    [Fact]
    public void ClusterToRoute_OnlyDropLocationDiffers_KeepsTheCurrentPickList()
    {
        Assert.False(ClusterToRouteRules.ShouldStartNewPickList(Key(drop: 501), Key(drop: 502), isClusterToRoute: true));
    }

    [Fact]
    public void ClusterToRoute_OnlyPriorityDiffers_KeepsTheCurrentPickList()
    {
        Assert.False(ClusterToRouteRules.ShouldStartNewPickList(Key(priority: 1), Key(priority: 5), isClusterToRoute: true));
    }

    [Fact]
    public void ClusterToRoute_ClusterBinChanges_StartsNewPickList()
    {
        Assert.True(ClusterToRouteRules.ShouldStartNewPickList(
            Key(bin: ClusterStation1), Key(bin: ClusterStation2), isClusterToRoute: true));
    }

    [Fact]
    public void ClusterToRoute_ClusterFlagChanges_StartsNewPickList()
    {
        Assert.True(ClusterToRouteRules.ShouldStartNewPickList(
            Key(fromCluster: true), Key(fromCluster: false), isClusterToRoute: true));
    }

    [Fact]
    public void ClusterToRoute_StorageTypeOrSkillChanges_StartsNewPickList()
    {
        Assert.True(ClusterToRouteRules.ShouldStartNewPickList(Key(storage: Ambient), Key(storage: Chilled), isClusterToRoute: true));
        Assert.True(ClusterToRouteRules.ShouldStartNewPickList(Key(skill: 9), Key(skill: null), isClusterToRoute: true));
    }

    [Fact]
    public void Step5_ShouldStartNewPickList_MatchesTheRule()
    {
        // Step 5's own entry point (a one-line delegation) is kept for the plan; it can only be compiled with the
        // Application project, so the rule is asserted here through ClusterToRouteRules.
        Assert.False(ClusterToRouteRules.ShouldStartNewPickList(Key(drop: 1), Key(drop: 2), isClusterToRoute: true));
        Assert.True(ClusterToRouteRules.ShouldStartNewPickList(Key(drop: 1), Key(drop: 2), isClusterToRoute: false));
    }

    // ------------------------------------------- AC-24 / CR-03 / CR-04: multi-drop pick lists

    [Fact]
    public void AC24_150AtClusterStation1ForRoutes50_60_40_GivesOnePickListWithThreeDropOffPoints()
    {
        var lines = new (PickListSplitKey Key, decimal Qty)[]
        {
            (Key(drop: 501), 50m),
            (Key(drop: 502), 60m),
            (Key(drop: 503), 40m)
        };

        Assert.Equal(1, CountPickLists(lines.Select(l => l.Key), isClusterToRoute: true));

        var points = ClusterToRouteRules.SummarizeDropOffPoints(lines.Select(l => (l.Key.DropLocationId, Quantity: l.Qty)));

        Assert.Equal(
            new[] { new DropOffPoint(501, 50m), new DropOffPoint(502, 60m), new DropOffPoint(503, 40m) },
            points);
        Assert.Equal(150m, points.Sum(p => p.Quantity));
    }

    [Fact]
    public void DefaultMode_SameLines_StillSplitPerDropLocation()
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

    // ------------------------------------------- AC-23 / CR-02: orders without a route nudge, never block

    [Fact]
    public void AC23_OneOrderWithoutRoute_IsTheOnlyOneNudged()
    {
        var nudged = ClusterToRouteRules.OrdersWithoutRoute(new long[] { 1, 2, 3 }, new HashSet<long> { 1, 3 });

        Assert.Equal(new long[] { 2 }, nudged);
    }

    [Fact]
    public void OrdersWithoutRoute_EveryOrderRouted_NoNudge()
    {
        Assert.Empty(ClusterToRouteRules.OrdersWithoutRoute(new long[] { 1, 2 }, new HashSet<long> { 1, 2 }));
    }

    [Fact]
    public void OrdersWithoutRoute_DuplicateOrderIds_ReportedOnceInInputOrder()
    {
        var nudged = ClusterToRouteRules.OrdersWithoutRoute(new long[] { 7, 4, 7, 4 }, new HashSet<long>());

        Assert.Equal(new long[] { 7, 4 }, nudged);
    }

    [Fact]
    public void OrdersWithoutRoute_NullArguments_Throw()
    {
        Assert.Throws<ArgumentNullException>(() => ClusterToRouteRules.OrdersWithoutRoute(null!, new HashSet<long>()));
        Assert.Throws<ArgumentNullException>(() => ClusterToRouteRules.OrdersWithoutRoute(new long[] { 1 }, null!));
    }
}
