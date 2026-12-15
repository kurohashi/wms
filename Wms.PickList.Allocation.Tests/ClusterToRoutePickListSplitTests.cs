using Wms.PickList.Application.Services.Generation;
using Xunit;

namespace Wms.PickList.Allocation.Tests;

// DEMO-5: Cluster to Route picklists (PRD section 5.2). CR-03 / CR-04 / AC-24: one pick list per cluster bin with
// several drop-off points. Pure split rule of Step5BreakIntoPickLists.ShouldStartNewPickList and its drop-off summary.
public class ClusterToRoutePickListSplitTests
{
    private const long ClusterStation1 = 501;
    private const long ClusterStation2 = 502;
    private const long RouteA = 901;
    private const long RouteB = 902;
    private const long RouteC = 903;
    private static readonly Guid Ambient = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid Chiller = Guid.Parse("22222222-2222-2222-2222-222222222222");

    // ---------------- Cluster to Route mode ----------------

    [Fact]
    public void ClusterToRoute_OnlyDropLocationDiffers_DoesNotStartNewPickList()
    {
        var previous = Key(drop: RouteA);
        var current = Key(drop: RouteB);

        Assert.False(Step5BreakIntoPickLists.ShouldStartNewPickList(previous, current, isClusterToRoute: true));
    }

    [Fact]
    public void ClusterToRoute_OnlyPriorityDiffers_DoesNotStartNewPickList()
    {
        Assert.False(Step5BreakIntoPickLists.ShouldStartNewPickList(
            Key(priority: 1), Key(priority: 5), isClusterToRoute: true));
    }

    [Fact]
    public void ClusterToRoute_DifferentClusterBin_StartsNewPickList()
    {
        Assert.True(Step5BreakIntoPickLists.ShouldStartNewPickList(
            Key(bin: ClusterStation1), Key(bin: ClusterStation2), isClusterToRoute: true));
    }

    [Fact]
    public void ClusterToRoute_DifferentStorageType_StartsNewPickList()
    {
        Assert.True(Step5BreakIntoPickLists.ShouldStartNewPickList(
            Key(storage: Ambient), Key(storage: Chiller), isClusterToRoute: true));
    }

    [Fact]
    public void ClusterToRoute_DifferentSkill_StartsNewPickList()
    {
        Assert.True(Step5BreakIntoPickLists.ShouldStartNewPickList(
            Key(skill: 1), Key(skill: 2), isClusterToRoute: true));
    }

    [Fact]
    public void ClusterToRoute_DifferentClusterFlag_StartsNewPickList()
    {
        Assert.True(Step5BreakIntoPickLists.ShouldStartNewPickList(
            Key(isCluster: true), Key(isCluster: false), isClusterToRoute: true));
    }

    [Fact]
    public void NoPreviousPickList_AlwaysStartsNewPickList_InBothModes()
    {
        Assert.True(Step5BreakIntoPickLists.ShouldStartNewPickList(null, Key(), isClusterToRoute: true));
        Assert.True(Step5BreakIntoPickLists.ShouldStartNewPickList(null, Key(), isClusterToRoute: false));
    }

    [Fact]
    public void AC24_OneClusterStationThreeRoutes_GivesOnePickListWithThreeDropOffPoints()
    {
        // 150 qty at Cluster Station 1 for routes needing 50, 60 and 40.
        var lines = new[]
        {
            (Key: Key(drop: RouteA), Qty: 50m),
            (Key: Key(drop: RouteB), Qty: 60m),
            (Key: Key(drop: RouteC), Qty: 40m)
        };

        var pickListCount = 0;
        PickListSplitKey? previous = null;
        foreach (var (key, _) in lines)
        {
            if (Step5BreakIntoPickLists.ShouldStartNewPickList(previous, key, isClusterToRoute: true))
                pickListCount++;
            previous = key;
        }

        var dropOffs = Step5BreakIntoPickLists.SummarizeDropOffPoints(
            lines.Select(l => (l.Key.DropLocationId, l.Qty)));

        Assert.Equal(1, pickListCount);
        Assert.Equal(
            new[] { new DropOffPoint(RouteA, 50m), new DropOffPoint(RouteB, 60m), new DropOffPoint(RouteC, 40m) },
            dropOffs);
        Assert.Equal(150m, dropOffs.Sum(d => d.Quantity));
    }

    // ---------------- Default mode: unchanged behaviour ----------------

    [Fact]
    public void DefaultMode_DropLocationDiffers_StartsNewPickList()
    {
        Assert.True(Step5BreakIntoPickLists.ShouldStartNewPickList(
            Key(drop: RouteA), Key(drop: RouteB), isClusterToRoute: false));
    }

    [Fact]
    public void DefaultMode_PriorityDiffers_StartsNewPickList()
    {
        Assert.True(Step5BreakIntoPickLists.ShouldStartNewPickList(
            Key(priority: 1), Key(priority: 2), isClusterToRoute: false));
    }

    [Fact]
    public void DefaultMode_OnlyFromBinDiffers_KeepsSamePickList()
    {
        Assert.False(Step5BreakIntoPickLists.ShouldStartNewPickList(
            Key(bin: ClusterStation1), Key(bin: ClusterStation2), isClusterToRoute: false));
    }

    [Fact]
    public void DefaultMode_SameKey_KeepsSamePickList()
    {
        Assert.False(Step5BreakIntoPickLists.ShouldStartNewPickList(Key(), Key(), isClusterToRoute: false));
    }

    // ---------------- SummarizeDropOffPoints ----------------

    [Fact]
    public void SummarizeDropOffPoints_SameRouteTwice_SumsIntoOneDropOffPoint()
    {
        var dropOffs = Step5BreakIntoPickLists.SummarizeDropOffPoints(new (long?, decimal)[]
        {
            (RouteA, 10m), (RouteB, 5m), (RouteA, 15m)
        });

        Assert.Equal(new[] { new DropOffPoint(RouteA, 25m), new DropOffPoint(RouteB, 5m) }, dropOffs);
    }

    [Fact]
    public void SummarizeDropOffPoints_NoLines_ReturnsEmpty()
    {
        Assert.Empty(Step5BreakIntoPickLists.SummarizeDropOffPoints(Array.Empty<(long?, decimal)>()));
    }

    [Fact]
    public void SummarizeDropOffPoints_LineWithoutRoute_IsKeptAsOneNullDropOffPoint()
    {
        var dropOffs = Step5BreakIntoPickLists.SummarizeDropOffPoints(new (long?, decimal)[]
        {
            (null, 3m), (RouteA, 1m), (null, 2m)
        });

        Assert.Equal(new[] { new DropOffPoint(null, 5m), new DropOffPoint(RouteA, 1m) }, dropOffs);
    }

    private static PickListSplitKey Key(
        long? drop = RouteA,
        Guid? storage = null,
        int priority = 5,
        long? skill = 1,
        bool isCluster = true,
        long bin = ClusterStation1) =>
        new(drop, storage ?? Ambient, priority, skill, isCluster, bin);
}
