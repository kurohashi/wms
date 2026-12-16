using Wms.PickList.Application.Common;
using Wms.PickList.Application.Enums;
using Wms.PickList.Application.Services.Generation;
using Xunit;

namespace Wms.PickList.Allocation.Tests;

// DEMO-6: Bin to Route and frozen Bin to FrzCluster picklists (PRD "Combine Bin Allocation" section 5.3).
// Pure rules of BinToRouteRules, which Step5BreakIntoPickLists delegates to.
public class BinToRouteRulesTests
{
    private const int R1 = 1;
    private const int R2 = 2;
    private const long Z1 = 10;
    private const long Z2 = 20;
    private const long FrzCluster1 = 1001;
    private const long FrzCluster2 = 1002;

    private static readonly Guid Freezer = Guid.Parse("6f1c3c2e-6f77-4c2a-9a59-0b8f0f9d1a01");

    private static readonly IReadOnlyDictionary<long, long> NoFrozenBins = new Dictionary<long, long>();

    private static readonly IReadOnlyDictionary<long, long> Z1Z2FrozenBins = new Dictionary<long, long>
    {
        [Z1] = FrzCluster1,
        [Z2] = FrzCluster2
    };

    // ---------------- AC-26 / BR-03: frozen Bulk = 1 goes to Bin to Route, not Bin to Cluster ----------------

    [Fact]
    public void AC26_FrozenBulkSku_IsNotEligibleForBinToCluster_AndLandsInRouteR1ZoneZ1()
    {
        var frozenBulk = Line(order: 1, sku: 7, route: R1, zone: Z1, bulk: true, storageType: Freezer);
        var lines = new[] { frozenBulk };

        var frozenSkus = BinToRouteRules.FrozenSkuIds(lines);
        Assert.False(BinToRouteRules.IsEligibleForBinToCluster(frozenBulk, frozenSkus));

        var partition = BinToRouteRules.Partition(lines, NoFrozenBins);

        var group = Assert.Single(partition.RouteGroups);
        Assert.Equal(R1, group.RouteId);
        Assert.Equal(Z1, group.ZoneId);
        Assert.Same(frozenBulk, Assert.Single(group.Lines));
        Assert.Empty(partition.FrozenGroups);
        Assert.Empty(partition.Unrouted);
    }

    [Fact]
    public void BinToCluster_AmbientBulkSku_IsEligible()
    {
        var ambientBulk = Line(order: 1, sku: 7, route: R1, zone: Z1, bulk: true);

        Assert.True(BinToRouteRules.IsEligibleForBinToCluster(ambientBulk, BinToRouteRules.FrozenSkuIds(new[] { ambientBulk })));
    }

    [Fact]
    public void BinToCluster_NonBulkSku_IsNotEligible()
    {
        var ambientLoose = Line(order: 1, sku: 7, route: R1, zone: Z1, bulk: false);

        Assert.False(BinToRouteRules.IsEligibleForBinToCluster(ambientLoose, BinToRouteRules.FrozenSkuIds(new[] { ambientLoose })));
    }

    [Fact]
    public void FrozenSkuIds_SkuWithOneFrozenLine_MakesEveryLineOfThatSkuIneligible()
    {
        // Same SKU, one line from an ambient bin and one from a freezer bin: the SKU is frozen as a whole.
        var ambientLine = Line(order: 1, sku: 7, route: R1, zone: Z1, bulk: true);
        var frozenLine = Line(order: 2, sku: 7, route: R1, zone: Z1, bulk: true, storageType: Freezer);
        var otherSku = Line(order: 1, sku: 8, route: R1, zone: Z1, bulk: true);

        var frozenSkus = BinToRouteRules.FrozenSkuIds(new[] { ambientLine, frozenLine, otherSku });

        Assert.Equal(7L, Assert.Single(frozenSkus));
        Assert.False(BinToRouteRules.IsEligibleForBinToCluster(ambientLine, frozenSkus));
        Assert.True(BinToRouteRules.IsEligibleForBinToCluster(otherSku, frozenSkus));
    }

    [Fact]
    public void FrozenSkuIds_NoStorageType_IsEmpty()
    {
        Assert.Empty(BinToRouteRules.FrozenSkuIds(new[] { Line(order: 1, sku: 7, route: R1, zone: Z1) }));
        Assert.Empty(BinToRouteRules.FrozenSkuIds(Array.Empty<FakeLine>()));
    }

    // ---------------- AC-27 / BR-04: one frozen picklist per zone, into that zone's FrzCluster ----------------

    [Fact]
    public void AC27_FrozenLinesInZ1AndZ2_GiveTwoFrozenGroups_Z1ToFrzCluster1_Z2ToFrzCluster2()
    {
        var lines = new[]
        {
            Line(order: 1, sku: 7, route: R1, zone: Z1, storageType: Freezer),
            Line(order: 2, sku: 8, route: R2, zone: Z1, storageType: Freezer),
            Line(order: 3, sku: 9, route: R1, zone: Z2, storageType: Freezer)
        };

        var partition = BinToRouteRules.Partition(lines, Z1Z2FrozenBins);

        Assert.Equal(2, partition.FrozenGroups.Count);
        Assert.Equal((Z1, FrzCluster1), (partition.FrozenGroups[0].ZoneId, partition.FrozenGroups[0].FrozenClusterBinId));
        Assert.Equal((Z2, FrzCluster2), (partition.FrozenGroups[1].ZoneId, partition.FrozenGroups[1].FrozenClusterBinId));
        // Zone1's picklist takes all of Zone1's frozen lines, whatever their route.
        Assert.Equal(2, partition.FrozenGroups[0].Lines.Count);
        Assert.Single(partition.FrozenGroups[1].Lines);
        Assert.Empty(partition.RouteGroups);
    }

    [Fact]
    public void BR04_ZoneWithoutFrozenClusterBin_FallsBackToRouteZonePicklist()
    {
        var z1Frozen = Line(order: 1, sku: 7, route: R1, zone: Z1, storageType: Freezer);
        var z2Frozen = Line(order: 2, sku: 8, route: R1, zone: Z2, storageType: Freezer);
        var onlyZ1 = new Dictionary<long, long> { [Z1] = FrzCluster1 };

        var partition = BinToRouteRules.Partition(new[] { z1Frozen, z2Frozen }, onlyZ1);

        var frozen = Assert.Single(partition.FrozenGroups);
        Assert.Equal(Z1, frozen.ZoneId);
        var route = Assert.Single(partition.RouteGroups);
        Assert.Equal((R1, (long?)Z2), (route.RouteId, route.ZoneId));
        Assert.Same(z2Frozen, Assert.Single(route.Lines));
    }

    [Fact]
    public void BR04_AmbientLines_NeverGoToFrozenGroups_EvenWhenZoneHasFrozenBin()
    {
        var ambient = Line(order: 1, sku: 7, route: R1, zone: Z1);

        var partition = BinToRouteRules.Partition(new[] { ambient }, Z1Z2FrozenBins);

        Assert.Empty(partition.FrozenGroups);
        Assert.Single(partition.RouteGroups);
    }

    [Fact]
    public void BR04_FrozenLineWithUnknownZone_FallsBackToRoutePicklist()
    {
        var noZone = Line(order: 1, sku: 7, route: R1, zone: null, storageType: Freezer);

        var partition = BinToRouteRules.Partition(new[] { noZone }, Z1Z2FrozenBins);

        Assert.Empty(partition.FrozenGroups);
        var route = Assert.Single(partition.RouteGroups);
        Assert.Null(route.ZoneId);
    }

    // ---------------- BR-02: one route and zone = one picklist, no weight split ----------------

    [Fact]
    public void BR02_120LinesSharingOneRouteAndZone_GiveExactlyOneRouteGroupWithAll120Lines()
    {
        var lines = Enumerable.Range(1, 120)
            .Select(i => Line(order: i, sku: i, route: R1, zone: Z1, bulk: i % 2 == 0))
            .ToList();

        var partition = BinToRouteRules.Partition(lines, NoFrozenBins);

        var group = Assert.Single(partition.RouteGroups);
        Assert.Equal(120, group.Lines.Count);
        Assert.True(lines.SequenceEqual(group.Lines));
    }

    [Fact]
    public void BR02_IBinToRouteLine_DeclaresNoWeightOrCapacityMember()
    {
        var members = typeof(IBinToRouteLine).GetMembers().Select(m => m.Name).ToList();

        Assert.DoesNotContain(members, n => n.Contains("Weight", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(members, n => n.Contains("Capacity", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void BR02_SameRouteDifferentZones_SplitIntoOnePicklistPerZone()
    {
        var lines = new[]
        {
            Line(order: 1, sku: 7, route: R1, zone: Z1),
            Line(order: 1, sku: 8, route: R1, zone: Z2),
            Line(order: 2, sku: 9, route: R1, zone: Z1)
        };

        var partition = BinToRouteRules.Partition(lines, NoFrozenBins);

        Assert.Equal(2, partition.RouteGroups.Count);
        Assert.Equal((R1, (long?)Z1), (partition.RouteGroups[0].RouteId, partition.RouteGroups[0].ZoneId));
        Assert.Equal(2, partition.RouteGroups[0].Lines.Count);
        Assert.Equal((R1, (long?)Z2), (partition.RouteGroups[1].RouteId, partition.RouteGroups[1].ZoneId));
    }

    [Fact]
    public void BR02_SameZoneDifferentRoutes_SplitIntoOnePicklistPerRoute()
    {
        var lines = new[]
        {
            Line(order: 1, sku: 7, route: R1, zone: Z1),
            Line(order: 2, sku: 7, route: R2, zone: Z1)
        };

        var partition = BinToRouteRules.Partition(lines, NoFrozenBins);

        Assert.Equal(new[] { R1, R2 }, partition.RouteGroups.Select(g => g.RouteId));
    }

    [Fact]
    public void Partition_OrderWithoutRoute_IsUnrouted_AndGetsNoPicklist()
    {
        var unrouted = Line(order: 1, sku: 7, route: null, zone: Z1);

        var partition = BinToRouteRules.Partition(new[] { unrouted }, NoFrozenBins);

        Assert.Empty(partition.RouteGroups);
        Assert.Empty(partition.FrozenGroups);
        Assert.Same(unrouted, Assert.Single(partition.Unrouted));
    }

    [Fact]
    public void Partition_FrozenLineOfOrderWithoutRoute_StillGoesToItsZoneFrozenGroup()
    {
        // BR-04: the frozen picklist is per zone, not per route, so a missing route does not strand frozen stock.
        var frozenUnrouted = Line(order: 1, sku: 7, route: null, zone: Z1, storageType: Freezer);

        var partition = BinToRouteRules.Partition(new[] { frozenUnrouted }, Z1Z2FrozenBins);

        Assert.Same(frozenUnrouted, Assert.Single(Assert.Single(partition.FrozenGroups).Lines));
        Assert.Empty(partition.Unrouted);
    }

    [Fact]
    public void Partition_FrozenLineOfOrderWithoutRoute_AndNoFrozenBin_IsUnrouted()
    {
        var frozenUnrouted = Line(order: 1, sku: 7, route: null, zone: Z1, storageType: Freezer);

        var partition = BinToRouteRules.Partition(new[] { frozenUnrouted }, NoFrozenBins);

        Assert.Empty(partition.FrozenGroups);
        Assert.Empty(partition.RouteGroups);
        Assert.Same(frozenUnrouted, Assert.Single(partition.Unrouted));
    }

    [Fact]
    public void Partition_MixedLines_PutsEveryLineInExactlyOneBucket()
    {
        // No inventory is lost or duplicated: every input line ends up in exactly one group or in Unrouted.
        var lines = new[]
        {
            Line(order: 1, sku: 7, route: R1, zone: Z1),
            Line(order: 1, sku: 8, route: R1, zone: Z1, storageType: Freezer),
            Line(order: 2, sku: 8, route: R2, zone: Z2, storageType: Freezer),
            Line(order: 3, sku: 9, route: R2, zone: Z2, bulk: false),
            Line(order: 4, sku: 10, route: null, zone: Z1),
            Line(order: 5, sku: 11, route: R1, zone: 30, storageType: Freezer)
        };
        var onlyZ1 = new Dictionary<long, long> { [Z1] = FrzCluster1 };

        var partition = BinToRouteRules.Partition(lines, onlyZ1);

        var bucketed = partition.RouteGroups.SelectMany(g => g.Lines)
            .Concat(partition.FrozenGroups.SelectMany(g => g.Lines))
            .Concat(partition.Unrouted)
            .ToList();

        Assert.Equal(lines.Length, bucketed.Count);
        Assert.All(lines, l => Assert.Single(bucketed, b => ReferenceEquals(b, l)));
        // Z1 frozen → FrzCluster1; Z2 has no frozen bin → its route group; zone 30 has none → its route group.
        Assert.Equal((Z1, FrzCluster1), (Assert.Single(partition.FrozenGroups).ZoneId, partition.FrozenGroups[0].FrozenClusterBinId));
        Assert.Equal(3, partition.RouteGroups.Count);
        Assert.Single(partition.Unrouted);
    }

    [Fact]
    public void Partition_NoLines_IsEmpty()
    {
        var partition = BinToRouteRules.Partition(Array.Empty<FakeLine>(), Z1Z2FrozenBins);

        Assert.Empty(partition.RouteGroups);
        Assert.Empty(partition.FrozenGroups);
        Assert.Empty(partition.Unrouted);
    }

    // ---------------- Frozen cluster bin convention (zone → FrzCluster) ----------------

    [Fact]
    public void FrozenClusterBinByZone_PicksClusterBasedStorageTypedBin_LowestCodeFirst()
    {
        var map = BinToRouteRules.FrozenClusterBinByZone(new[]
        {
            new FrozenClusterBinCandidate(Z1, 3, "FRZ-B", IsClusterBased: true, HasStorageType: true),
            new FrozenClusterBinCandidate(Z1, 4, "FRZ-A", IsClusterBased: true, HasStorageType: true),
            new FrozenClusterBinCandidate(Z1, 5, "AAA", IsClusterBased: false, HasStorageType: true),
            new FrozenClusterBinCandidate(Z1, 6, "AAB", IsClusterBased: true, HasStorageType: false),
            new FrozenClusterBinCandidate(Z2, 7, "FRZ-Z2", IsClusterBased: true, HasStorageType: true)
        });

        Assert.Equal(2, map.Count);
        Assert.Equal(4L, map[Z1]);
        Assert.Equal(7L, map[Z2]);
    }

    [Fact]
    public void FrozenClusterBinByZone_ZoneWithoutCandidate_IsAbsent()
    {
        var map = BinToRouteRules.FrozenClusterBinByZone(new[]
        {
            new FrozenClusterBinCandidate(Z1, 5, "AMB", IsClusterBased: true, HasStorageType: false)
        });

        Assert.Empty(map);
    }

    // ---------------- Pick list types and switches ----------------

    [Fact]
    public void PickListTypeEnum_AddsPickingToRouteAndFrozenCluster_KeepsExistingValues()
    {
        Assert.Equal(1, (int)PickListTypeEnum.PickingToCluster);
        Assert.Equal(2, (int)PickListTypeEnum.ClusterToRoute);
        Assert.Equal(3, (int)PickListTypeEnum.PickingToFinalRouteShortPick);
        Assert.Equal(4, (int)PickListTypeEnum.RouteToFinalRoute);
        Assert.Equal(5, (int)PickListTypeEnum.PickingToRoute);
        Assert.Equal(6, (int)PickListTypeEnum.PickingToFrozenCluster);
    }

    [Fact]
    public void PickListSettings_BinToRouteAndFrozenClusterSwitches_AreOffByDefault()
    {
        var settings = new PickListSettings();

        Assert.False(settings.EnableBinToRoute);
        Assert.False(settings.EnableFrozenClusterPicking);
    }

    private static FakeLine Line(
        long order,
        long sku,
        int? route,
        long? zone,
        bool bulk = true,
        Guid? storageType = null) =>
        new(order, sku, bulk, storageType, route, zone);

    private sealed record FakeLine(
        long OrderId,
        long SkuId,
        bool IsBulkPick,
        Guid? StorageTypeId,
        int? RouteId,
        long? ZoneId) : IBinToRouteLine;
}
