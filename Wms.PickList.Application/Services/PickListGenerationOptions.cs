using Wms.PickList.Application.Enums;

namespace Wms.PickList.Application.Services;

public sealed class PickListGenerationOptions
{
    public const int ClusterOrderPriority = 5;

    public int? FixedPriority { get; init; }

    public bool UseRouteOnlyDropZone { get; init; }

    public int WorkerIndex { get; init; }

    /// <summary>
    /// DEMO-7 (AS-01): per pick list type round-robin indexes. Pass the same instance across runs to keep each type's
    /// rotation going (like <see cref="WorkerIndex"/>). Null starts a fresh dictionary for the run.
    /// </summary>
    public IDictionary<int, int>? WorkerIndexByPickListType { get; init; }

    /// <summary>
    /// DEMO-4: Full Bin Only / All Bin. Only read when <see cref="CombineAcrossOrders"/> is true.
    /// </summary>
    public BinAllocationModeEnum BinAllocationMode { get; init; } = BinAllocationModeEnum.AllBin;

    /// <summary>
    /// DEMO-4: combine the allocations of every order in the run into shared PickingToCluster pick lists.
    /// False (default) keeps the existing per-order behaviour.
    /// </summary>
    public bool CombineAcrossOrders { get; init; } = false;

    /// <summary>
    /// DEMO-4: maximum number of distinct orders on one combined pick list. 0 means no cap.
    /// </summary>
    public int ClusterCapacity { get; init; } = 0;

    /// <summary>
    /// DEMO-5: Combine Bin Allocation, Cluster to Route. Enables Cluster-to-Route generation: cluster-bin lines of
    /// route orders only, shortage allotment by order priority then creation time, one pick list per cluster bin with
    /// several drop-off points (multi-drop), and every pick list stamped <see cref="PickListTypeEnum.ClusterToRoute"/>.
    /// False (default) keeps the existing behaviour. Ignored when <see cref="CombineAcrossOrders"/> is true.
    /// </summary>
    public bool CombineBinAllocation { get; init; }

    /// <summary>
    /// DEMO-6: Combine Bin Allocation, Bin to Route (PRD 5.3). One PickingToRoute pick list per route and zone from the
    /// remaining unlinked allocations, no weight split. False (default) keeps the existing behaviour. Ignored when
    /// <see cref="CombineAcrossOrders"/> or <see cref="CombineBinAllocation"/> is true (Cluster to Route wins).
    /// </summary>
    public bool BinToRoute { get; init; }

    /// <summary>
    /// DEMO-6 (BR-04): with <see cref="BinToRoute"/>, frozen lines go to one PickingToFrozenCluster pick list per zone.
    /// </summary>
    public bool FrozenClusterPicking { get; init; }
}

/// <param name="Result">Counters of the run.</param>
/// <param name="NextWorkerIndex">Round-robin worker index for the next run.</param>
/// <param name="OrdersWithoutRoute">DEMO-5 (CR-02): orders in a Cluster to Route run that have no route. The user is
/// nudged about them; they do not block the run and get no ClusterToRoute pick list.</param>
/// <param name="ClusterShortfalls">DEMO-5 (CR-05): order items left short when cluster-bin stock was allotted.</param>
public sealed record PickListGenerationRunResult(
    Command.GeneratePickListsResult Result,
    int NextWorkerIndex,
    IReadOnlyList<long>? OrdersWithoutRoute = null,
    IReadOnlyList<Generation.ClusterShortfall>? ClusterShortfalls = null);
