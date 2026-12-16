using Wms.PickList.Application.Enums;
using Wms.PickList.Application.Services.Generation;
using Xunit;

namespace Wms.PickList.Allocation.Tests;

// DEMO-7 (AS-01): separate pickers per pick list type. Pure rule PickerPoolRules, which Step6AssignWorker delegates to.
public class PickerPoolRulesTests
{
    private sealed record Worker(string Id);

    private static readonly Worker W1 = new("w1");
    private static readonly Worker W2 = new("w2");
    private static readonly Worker W3 = new("w3");
    private static readonly Worker W4 = new("w4");

    private static readonly IReadOnlyList<Worker> AllWorkers = [W1, W2, W3, W4];

    private static readonly Dictionary<string, List<string>> Pools = new()
    {
        [nameof(PickListTypeEnum.PickingToCluster)] = ["w1", "w2"],
        [nameof(PickListTypeEnum.ClusterToRoute)] = ["w3"]
    };

    private static Worker? Select(
        PickListTypeEnum type,
        IDictionary<int, int> indexByType,
        ref int sharedIndex,
        bool enabled = true,
        IReadOnlyList<Worker>? workers = null,
        IReadOnlyDictionary<string, List<string>>? pools = null) =>
        PickerPoolRules.SelectWorker(
            workers ?? AllWorkers, w => w.Id, (int)type, pools ?? Pools, enabled, indexByType, ref sharedIndex);

    [Fact]
    public void SeparatePools_RoundRobinPerType()
    {
        var indexByType = new Dictionary<int, int>();
        var shared = 0;

        var c1 = Select(PickListTypeEnum.PickingToCluster, indexByType, ref shared);
        var r1 = Select(PickListTypeEnum.ClusterToRoute, indexByType, ref shared);
        var c2 = Select(PickListTypeEnum.PickingToCluster, indexByType, ref shared);
        var r2 = Select(PickListTypeEnum.ClusterToRoute, indexByType, ref shared);
        var c3 = Select(PickListTypeEnum.PickingToCluster, indexByType, ref shared);

        Assert.Equal(new Worker?[] { W1, W2, W1 }, new[] { c1, c2, c3 });
        Assert.Equal(new Worker?[] { W3, W3 }, new[] { r1, r2 });
        Assert.Equal(0, shared); // the shared rotation is not touched by pooled types
    }

    [Fact]
    public void TypeWithoutPool_UsesSharedRoundRobin()
    {
        var indexByType = new Dictionary<int, int>();
        var shared = 0;

        var a = Select(PickListTypeEnum.PickingToRoute, indexByType, ref shared);
        var b = Select(PickListTypeEnum.PickingToRoute, indexByType, ref shared);

        Assert.Equal(new Worker?[] { W1, W2 }, new[] { a, b });
        Assert.Equal(2, shared);
        Assert.Empty(indexByType);
    }

    [Fact]
    public void SwitchOff_IgnoresPools_KeepsTodaysSharedRoundRobin()
    {
        var indexByType = new Dictionary<int, int>();
        var shared = 2;

        var a = Select(PickListTypeEnum.ClusterToRoute, indexByType, ref shared, enabled: false);
        var b = Select(PickListTypeEnum.PickingToCluster, indexByType, ref shared, enabled: false);
        var c = Select(PickListTypeEnum.ClusterToRoute, indexByType, ref shared, enabled: false);

        Assert.Equal(new Worker?[] { W3, W4, W1 }, new[] { a, b, c });
        Assert.Equal(5, shared);
    }

    [Fact]
    public void PoolWithNoAvailableWorker_ReturnsNull_NoFallbackToShared()
    {
        var indexByType = new Dictionary<int, int>();
        var shared = 0;

        var worker = Select(PickListTypeEnum.ClusterToRoute, indexByType, ref shared, workers: [W1, W2]);

        Assert.Null(worker);
        Assert.Equal(0, shared);
    }

    [Fact]
    public void NoWorkers_ReturnsNull()
    {
        var indexByType = new Dictionary<int, int>();
        var shared = 0;

        Assert.Null(Select(PickListTypeEnum.PickingToCluster, indexByType, ref shared, workers: []));
        Assert.Null(Select(PickListTypeEnum.PickingToRoute, indexByType, ref shared, enabled: false, workers: []));
        Assert.Equal(0, shared);
    }

    [Fact]
    public void PoolTypeName_AndWorkerIds_MatchCaseInsensitively()
    {
        var pools = new Dictionary<string, List<string>> { ["pickingtoroute"] = [" W4 "] };
        var indexByType = new Dictionary<int, int>();
        var shared = 0;

        Assert.Equal(W4, Select(PickListTypeEnum.PickingToRoute, indexByType, ref shared, pools: pools));
    }

    [Fact]
    public void EmptyPool_OrUnknownType_FallsBackToShared()
    {
        var pools = new Dictionary<string, List<string>> { [nameof(PickListTypeEnum.PickingToRoute)] = [] };
        var indexByType = new Dictionary<int, int>();
        var shared = 0;

        Assert.Equal(W1, Select(PickListTypeEnum.PickingToRoute, indexByType, ref shared, pools: pools));
        Assert.Equal(W2, PickerPoolRules.SelectWorker(AllWorkers, w => w.Id, 0, Pools, true, indexByType, ref shared));
        Assert.Equal(2, shared);
    }

    [Fact]
    public void PerTypeIndex_ContinuesAcrossRuns_WhenDictionaryIsShared()
    {
        var indexByType = new Dictionary<int, int>();
        var shared = 0;

        var run1 = Select(PickListTypeEnum.PickingToCluster, indexByType, ref shared);
        var run2 = Select(PickListTypeEnum.PickingToCluster, indexByType, ref shared);

        Assert.Equal(W1, run1);
        Assert.Equal(W2, run2);
        Assert.Equal(2, indexByType[(int)PickListTypeEnum.PickingToCluster]);
    }
}
