using Wms.PickList.Application.Enums;

namespace Wms.PickList.Application.Services;

public sealed class PickListGenerationOptions
{
    public const int ClusterOrderPriority = 5;

    public int? FixedPriority { get; init; }

    public bool UseRouteOnlyDropZone { get; init; }

    public int WorkerIndex { get; init; }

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
}

public sealed record PickListGenerationRunResult(
    Command.GeneratePickListsResult Result,
    int NextWorkerIndex);
