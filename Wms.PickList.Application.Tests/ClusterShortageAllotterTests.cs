using Wms.PickList.Application.Services.Generation;
using Xunit;

namespace Wms.PickList.Application.Tests;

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
