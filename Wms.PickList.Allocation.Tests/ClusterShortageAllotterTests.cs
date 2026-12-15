using Wms.PickList.Application.Services.Generation;
using Xunit;

namespace Wms.PickList.Allocation.Tests;

// DEMO-5: Cluster to Route picklists (PRD section 5.2). CR-05 / AC-25: when cluster-bin stock is short, it is
// allotted by order priority, then order creation time (earliest first). Pure rules of ClusterShortageAllotter.
public class ClusterShortageAllotterTests
{
    private const long Sku = 7;
    private static readonly DateTime Day = new(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc);

    // ---------------- Allot: AC-25 waterfall ----------------

    [Fact]
    public void AC25_200Required80Available_AllotsByPriorityThenEarlierCreationTime()
    {
        // Required 50 + 60 + 40 + 50 = 200, available 80.
        var demands = new[]
        {
            Demand(order: 1, priority: 4, Day.AddHours(1), 50m),
            Demand(order: 2, priority: 2, Day.AddHours(3), 60m),
            Demand(order: 3, priority: 4, Day, 40m),
            Demand(order: 4, priority: 5, Day, 50m)
        };

        var result = ClusterShortageAllotter.Allot(80m, demands);

        // Priority 2 first (60), then priority 4 earliest created (order 3 gets the last 20), the rest get nothing.
        Assert.Equal(new long[] { 2, 3, 1, 4 }, result.Allotments.Select(a => a.OrderId));
        Assert.Equal(new[] { 60m, 20m, 0m, 0m }, result.Allotments.Select(a => a.AllottedQuantity));
        Assert.Equal(80m, result.Allotments.Sum(a => a.AllottedQuantity));
        Assert.Equal(120m, result.Shortfalls.Sum(s => s.ShortQuantity));
        Assert.Equal(new long[] { 3, 1, 4 }, result.Shortfalls.Select(s => s.OrderId));
        Assert.Equal(new[] { 20m, 50m, 50m }, result.Shortfalls.Select(s => s.ShortQuantity));
    }

    [Fact]
    public void Allot_EnoughStock_GivesEveryDemandItsFullQuantity_NoShortfall()
    {
        var result = ClusterShortageAllotter.Allot(150m, new[]
        {
            Demand(order: 1, priority: 3, Day, 50m),
            Demand(order: 2, priority: 3, Day, 60m),
            Demand(order: 3, priority: 3, Day, 40m)
        });

        Assert.Equal(new[] { 50m, 60m, 40m }, result.Allotments.Select(a => a.AllottedQuantity));
        Assert.Empty(result.Shortfalls);
    }

    [Fact]
    public void Allot_SamePriority_EarlierCreationTimeServedFirst()
    {
        var result = ClusterShortageAllotter.Allot(10m, new[]
        {
            Demand(order: 1, priority: 1, Day.AddMinutes(5), 10m),
            Demand(order: 2, priority: 1, Day, 10m)
        });

        Assert.Equal(2, result.Allotments[0].OrderId);
        Assert.Equal(10m, result.Allotments[0].AllottedQuantity);
        Assert.Equal(0m, result.Allotments[1].AllottedQuantity);
    }

    [Fact]
    public void Allot_SamePriorityAndTime_TieBrokenByOrderIdThenOrderItemId()
    {
        var demands = new[]
        {
            Demand(order: 9, priority: 1, Day, 1m, item: 1),
            Demand(order: 3, priority: 1, Day, 1m, item: 8),
            Demand(order: 3, priority: 1, Day, 1m, item: 2)
        };

        var ordered = ClusterShortageAllotter.OrderForAllotment(demands);

        Assert.Equal(new[] { (3L, 2L), (3L, 8L), (9L, 1L) }, ordered.Select(d => (d.OrderId, d.OrderItemId)));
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

    // ---------------- Allot: boundaries ----------------

    [Fact]
    public void Allot_ZeroAvailable_EveryDemandIsShortInFull()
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
    public void Allot_AvailableExactlyEqualsDemand_NoShortfall()
    {
        var result = ClusterShortageAllotter.Allot(12m, new[]
        {
            Demand(order: 1, priority: 1, Day, 5m),
            Demand(order: 2, priority: 2, Day, 7m)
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
    public void Allot_ZeroQuantityDemand_IsAllottedZero_AndNotShort()
    {
        var result = ClusterShortageAllotter.Allot(0m, new[] { Demand(order: 1, priority: 1, Day, 0m) });

        Assert.Equal(0m, Assert.Single(result.Allotments).AllottedQuantity);
        Assert.Empty(result.Shortfalls);
    }

    // ---------------- Allot: invalid input ----------------

    [Fact]
    public void Allot_NegativeAvailable_Throws()
    {
        Assert.Throws<ArgumentOutOfRangeException>(
            () => ClusterShortageAllotter.Allot(-1m, new[] { Demand(order: 1, priority: 1, Day, 5m) }));
    }

    [Fact]
    public void Allot_NegativeDemandQuantity_Throws()
    {
        Assert.Throws<ArgumentOutOfRangeException>(
            () => ClusterShortageAllotter.Allot(10m, new[] { Demand(order: 1, priority: 1, Day, -2m) }));
    }

    [Fact]
    public void Allot_DemandsForDifferentSkus_Throws()
    {
        var demands = new[]
        {
            Demand(order: 1, priority: 1, Day, 1m),
            new RouteOrderDemand(2, 20, Sku + 1, 1, Day, 1m)
        };

        Assert.Throws<ArgumentException>(() => ClusterShortageAllotter.Allot(10m, demands));
    }

    [Fact]
    public void Allot_NullDemands_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => ClusterShortageAllotter.Allot(10m, null!));
    }

    // ---------------- Distribute: back allotments with real stock rows ----------------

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
    public void Distribute_AllotmentsLargerThanPool_Throws()
    {
        var pool = new List<(string Segment, decimal Quantity)> { ("row-A", 5m) };

        Assert.Throws<ArgumentException>(
            () => ClusterShortageAllotter.Distribute(pool, new[] { new ClusterAllotment(1, 10, Sku, 6m) }));
    }

    [Fact]
    public void Distribute_NegativeSegment_Throws()
    {
        var pool = new List<(string Segment, decimal Quantity)> { ("row-A", -1m) };

        Assert.Throws<ArgumentOutOfRangeException>(
            () => ClusterShortageAllotter.Distribute(pool, Array.Empty<ClusterAllotment>()));
    }

    private static RouteOrderDemand Demand(long order, int priority, DateTime createdAt, decimal qty, long? item = null) =>
        new(order, item ?? order * 10, Sku, priority, createdAt, qty);
}
