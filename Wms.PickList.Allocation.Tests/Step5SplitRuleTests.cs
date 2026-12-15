using Wms.PickList.Application.Services.Generation;
using Xunit;

namespace Wms.PickList.Allocation.Tests;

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
