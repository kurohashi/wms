using Wms.PickList.Application.Enums;
using Wms.PickList.Application.Services.Generation;
using Xunit;

namespace Wms.PickList.Allocation.Tests;

// DEMO-7: pick list level dock time (DockTimePriorityRules.ForPickList), the exact composition Step5bApplyDockTimePriority
// runs per pick list: order → route → route times → PR-03 fallback → PR-02 / PR-04 / PR-05 by type, then PR-01 ranks.
public class DockTimePickListTests
{
    private const int R1 = 1;
    private const int R2 = 2;
    private const int R3 = 3;

    private static DateTime Utc(int hour, int minute = 0) => new(2026, 12, 16, hour, minute, 0, DateTimeKind.Utc);

    // Orders 100/101 on R1, 102 on R2, 103 on R3, 104 has no route.
    private static readonly IReadOnlyDictionary<long, int> RouteByOrder = new Dictionary<long, int>
    {
        [100] = R1,
        [101] = R1,
        [102] = R2,
        [103] = R3
    };

    // R1 docks 10:00, R2 docks 12:00, R3 has no dock time but dispatches 11:30.
    private static readonly IReadOnlyDictionary<int, RouteTimes> Times = new Dictionary<int, RouteTimes>
    {
        [R1] = new(Utc(10), Utc(9)),
        [R2] = new(Utc(12), null),
        [R3] = new(null, Utc(11, 30))
    };

    private static readonly IReadOnlyDictionary<int, RouteTimes> NoTimes = new Dictionary<int, RouteTimes>();

    private static DockTimeLine Line(long sku, long order, DateTime? slotEnd = null) => new(sku, order, slotEnd ?? Utc(20));

    private static DateTime? Time(PickListTypeEnum? type, IReadOnlyDictionary<int, RouteTimes> times, params DockTimeLine[] lines) =>
        DockTimePriorityRules.ForPickList(type, lines, RouteByOrder, times);

    // ---------------- PR-02 Bin to Cluster ----------------

    [Fact]
    public void BinToCluster_IsEarliestRouteTimeOfAnySku()
    {
        // SKU 7 is in R2 (12:00) and R1 (10:00); SKU 8 only in R3 (dispatch 11:30).
        var time = Time(PickListTypeEnum.PickingToCluster, Times, Line(7, 102), Line(7, 100), Line(8, 103));

        Assert.Equal(Utc(10), time);
    }

    [Fact]
    public void BinToCluster_OrderWithoutRoute_UsesItsSlotEnd()
    {
        var time = Time(PickListTypeEnum.PickingToCluster, Times, Line(7, 102), Line(8, 104, slotEnd: Utc(8)));

        Assert.Equal(Utc(8), time);
    }

    // ---------------- PR-03 fallback through the provider ----------------

    [Fact]
    public void RouteWithoutDockTime_UsesDispatchTime()
    {
        Assert.Equal(Utc(11, 30), Time(PickListTypeEnum.ClusterToRoute, Times, Line(8, 103)));
    }

    [Fact]
    public void NullProvider_NoRouteTimesKnown_FallsBackToSlotEnd()
    {
        var time = Time(PickListTypeEnum.ClusterToRoute, NoTimes, Line(7, 100, slotEnd: Utc(17)), Line(8, 102, slotEnd: Utc(16)));

        Assert.Equal(Utc(16), time);
    }

    // ---------------- PR-04 Cluster to Route ----------------

    [Fact]
    public void ClusterToRoute_IsEarliestAcrossDropRoutes()
    {
        var time = Time(PickListTypeEnum.ClusterToRoute, Times, Line(7, 102), Line(7, 103));

        Assert.Equal(Utc(11, 30), time);
    }

    // ---------------- PR-05 Bin to Route ----------------

    [Fact]
    public void BinToRoute_IsRouteDockTime_NotSlotEnd()
    {
        var time = Time(PickListTypeEnum.PickingToRoute, Times, Line(7, 100, slotEnd: Utc(6)), Line(8, 101, slotEnd: Utc(7)));

        Assert.Equal(Utc(10), time);
    }

    [Fact]
    public void BinToRoute_RouteUnknownToProvider_UsesEarliestSlotEnd()
    {
        var time = Time(PickListTypeEnum.PickingToRoute, NoTimes, Line(7, 100, slotEnd: Utc(7)), Line(8, 101, slotEnd: Utc(6)));

        Assert.Equal(Utc(6), time);
    }

    // ---------------- Scope: only the three Combine Bin types ----------------

    [Theory]
    [InlineData(PickListTypeEnum.PickingToCluster, true)]
    [InlineData(PickListTypeEnum.ClusterToRoute, true)]
    [InlineData(PickListTypeEnum.PickingToRoute, true)]
    [InlineData(PickListTypeEnum.PickingToFinalRouteShortPick, false)]
    [InlineData(PickListTypeEnum.RouteToFinalRoute, false)]
    [InlineData(PickListTypeEnum.PickingToFrozenCluster, false)]
    public void IsDockTimeType_OnlyTheThreeCombineBinTypes(PickListTypeEnum type, bool expected)
    {
        Assert.Equal(expected, DockTimePriorityRules.IsDockTimeType(type));
    }

    [Fact]
    public void UntypedOrOtherType_HasNoDockTime()
    {
        Assert.False(DockTimePriorityRules.IsDockTimeType(null));
        Assert.Null(Time(null, Times, Line(7, 100)));
        Assert.Null(Time(PickListTypeEnum.PickingToFrozenCluster, Times, Line(7, 100)));
    }

    [Fact]
    public void PickListWithNoLines_HasNoDockTime()
    {
        Assert.Null(Time(PickListTypeEnum.PickingToCluster, Times));
    }

    // ---------------- PR-01 end to end: a run of mixed pick lists ----------------

    [Fact]
    public void Run_RanksPickListsEarliestDockFirst_UnknownLast()
    {
        var times = new[]
        {
            Time(PickListTypeEnum.PickingToRoute, Times, Line(1, 102)),                  // R2 12:00
            Time(PickListTypeEnum.ClusterToRoute, Times, Line(2, 103), Line(3, 102)),    // min(11:30, 12:00)
            Time(PickListTypeEnum.PickingToCluster, Times, Line(4, 100)),                // R1 10:00
            Time(PickListTypeEnum.PickingToCluster, Times),                              // no lines → unknown
            Time(PickListTypeEnum.PickingToRoute, Times, Line(5, 101))                   // R1 10:00 (tie)
        };

        Assert.Equal(new[] { 3, 2, 1, 4, 1 }, DockTimePriorityRules.RankEarliestFirst(times));
    }
}
