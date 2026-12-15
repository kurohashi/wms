using Wms.PickList.Application.Services.Generation;
using Xunit;

namespace Wms.PickList.Allocation.Tests;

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
