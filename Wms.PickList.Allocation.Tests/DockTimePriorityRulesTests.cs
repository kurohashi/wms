using System.Globalization;
using Wms.PickList.Application.Common;
using Wms.PickList.Application.Services.Generation;
using Xunit;

namespace Wms.PickList.Allocation.Tests;

// DEMO-7: dock-time picklist priority (PRD "Combine Bin Allocation" section 6, PR-01..PR-05).
// Pure rules of DockTimePriorityRules, which Step5bApplyDockTimePriority delegates to.
public class DockTimePriorityRulesTests
{
    private static DateTime Utc(int hour, int minute = 0) => new(2026, 12, 16, hour, minute, 0, DateTimeKind.Utc);

    private static DateTime? ParseUtc(string? value) => value is null
        ? null
        : DateTime.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);

    // ---------------- PR-02: Bin to Cluster ----------------

    [Fact]
    public void BinToCluster_PicklistTime_IsEarliestRouteDockAcrossSkus()
    {
        var skuTimes = DockTimePriorityRules.SkuTimes(new (string Sku, DateTime? Time)[]
        {
            ("A", Utc(10)),
            ("A", Utc(12)),
            ("B", Utc(11))
        });

        Assert.Equal(Utc(10), skuTimes["A"]);
        Assert.Equal(Utc(11), skuTimes["B"]);
        Assert.Equal(Utc(10), DockTimePriorityRules.ForBinToCluster(skuTimes.Values));
    }

    [Fact]
    public void SkuTimes_SkuWithOnlyUnknownTimes_IsNull_AndIgnoredByPicklistTime()
    {
        var skuTimes = DockTimePriorityRules.SkuTimes(new (string Sku, DateTime? Time)[]
        {
            ("A", null),
            ("B", Utc(11)),
            ("B", null)
        });

        Assert.Null(skuTimes["A"]);
        Assert.Equal(Utc(11), skuTimes["B"]);
        Assert.Equal(Utc(11), DockTimePriorityRules.ForBinToCluster(skuTimes.Values));
    }

    [Fact]
    public void BinToCluster_NoSkus_HasNoTime()
    {
        var skuTimes = DockTimePriorityRules.SkuTimes(Array.Empty<(string Sku, DateTime? Time)>());

        Assert.Empty(skuTimes);
        Assert.Null(DockTimePriorityRules.ForBinToCluster(skuTimes.Values));
    }

    // ---------------- PR-03 / Q9: fallback dock → dispatch → slot end ----------------

    [Theory]
    [InlineData("2026-12-16T08:00:00Z", "2026-12-16T09:00:00Z", "2026-12-16T10:00:00Z", "2026-12-16T08:00:00Z")]
    [InlineData(null, "2026-12-16T09:00:00Z", "2026-12-16T10:00:00Z", "2026-12-16T09:00:00Z")]
    [InlineData(null, null, "2026-12-16T10:00:00Z", "2026-12-16T10:00:00Z")]
    [InlineData(null, null, null, null)]
    public void EffectiveTime_FallsBack_DockThenDispatchThenSlotEnd(
        string? dockTime, string? dispatchTime, string? deliverySlotEnd, string? expected)
    {
        var route = new RouteTimes(ParseUtc(dockTime), ParseUtc(dispatchTime));

        var result = DockTimePriorityRules.ResolveEffectiveTime(route, ParseUtc(deliverySlotEnd));

        Assert.Equal(ParseUtc(expected), result);
    }

    [Fact]
    public void EffectiveTime_NoRoute_UsesSlotEnd()
    {
        Assert.Equal(Utc(9), DockTimePriorityRules.ResolveEffectiveTime(null, Utc(9)));
    }

    [Fact]
    public void OrderTime_SeveralRoutes_IsEarliestRouteTime_ElseSlotEnd()
    {
        var routes = new RouteTimes?[] { new(Utc(14), null), new(null, Utc(12)), null };

        Assert.Equal(Utc(12), DockTimePriorityRules.ResolveOrderTime(routes, Utc(8)));
        Assert.Equal(Utc(8), DockTimePriorityRules.ResolveOrderTime([new RouteTimes(null, null)], Utc(8)));
        Assert.Equal(Utc(8), DockTimePriorityRules.ResolveOrderTime([], Utc(8)));
    }

    // ---------------- PR-04: Cluster to Route ----------------

    [Fact]
    public void ClusterToRoute_PicklistTime_IsEarliestAcrossDropRoutes()
    {
        var result = DockTimePriorityRules.ForClusterToRoute([Utc(14), Utc(13, 30)]);

        Assert.Equal(Utc(13, 30), result);
    }

    [Fact]
    public void ClusterToRoute_UnknownDropRoutes_AreIgnored_AllUnknownIsNull()
    {
        Assert.Equal(Utc(14), DockTimePriorityRules.ForClusterToRoute([null, Utc(14)]));
        Assert.Null(DockTimePriorityRules.ForClusterToRoute([null, null]));
    }

    // ---------------- PR-05: Bin to Route ----------------

    [Fact]
    public void BinToRoute_PicklistTime_IsRouteDockTime()
    {
        var result = DockTimePriorityRules.ForBinToRoute(new RouteTimes(Utc(15), null), Utc(9));

        Assert.Equal(Utc(15), result);
    }

    [Fact]
    public void BinToRoute_NoRouteDockTime_FallsBackToDispatchThenSlotEnd()
    {
        Assert.Equal(Utc(16), DockTimePriorityRules.ForBinToRoute(new RouteTimes(null, Utc(16)), Utc(9)));
        Assert.Equal(Utc(9), DockTimePriorityRules.ForBinToRoute(null, Utc(9)));
    }

    // ---------------- PR-01: earliest dock time = highest priority ----------------

    [Fact]
    public void RankEarliestFirst_DenseRanks_NullsLast()
    {
        var ranks = DockTimePriorityRules.RankEarliestFirst([Utc(11), Utc(9), null, Utc(11)]);

        Assert.Equal(new[] { 2, 1, 3, 2 }, ranks);
    }

    [Fact]
    public void RankEarliestFirst_Empty_ReturnsEmpty()
    {
        Assert.Empty(DockTimePriorityRules.RankEarliestFirst([]));
    }

    [Fact]
    public void RankEarliestFirst_AllNull_AllRankOne()
    {
        Assert.Equal(new[] { 1, 1 }, DockTimePriorityRules.RankEarliestFirst([null, null]));
    }

    [Fact]
    public void Comparison_UsesUtc_ForLocalAndUtcKinds()
    {
        var utc = Utc(10);
        var sameInstantLocal = utc.ToLocalTime();
        var earlier = Utc(9);

        Assert.Equal(new[] { 2, 2, 1 }, DockTimePriorityRules.RankEarliestFirst([utc, sameInstantLocal, earlier]));
        Assert.Equal(earlier, DockTimePriorityRules.Earliest([sameInstantLocal, earlier]));
    }

    [Fact]
    public void Comparison_UnspecifiedKind_IsComparedAsIs()
    {
        var unspecified = new DateTime(2026, 12, 16, 10, 0, 0, DateTimeKind.Unspecified);

        Assert.Equal(new[] { 1, 1 }, DockTimePriorityRules.RankEarliestFirst([unspecified, Utc(10)]));
    }

    // ---------------- Switch ----------------

    [Fact]
    public void Settings_DockTimePriority_AndSeparatePickers_AreOffByDefault()
    {
        var settings = new PickListSettings();

        Assert.False(settings.EnableDockTimePriority);
        Assert.False(settings.EnableSeparatePickersPerType);
        Assert.Empty(settings.PickersByPickListType);
    }
}
