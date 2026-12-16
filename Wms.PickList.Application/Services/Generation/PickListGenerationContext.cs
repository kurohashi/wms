using Wms.Domain.Entities;
using Wms.PickList.Application.Command;
using Wms.PickList.Application.Enums;
using PickListEntity = Wms.Domain.Entities.PickList;

namespace Wms.PickList.Application.Services.Generation;

internal sealed class PickListGenerationContext
{
    public required IReadOnlyList<WmsOrder> Orders { get; init; }

    public required DateTime Now { get; init; }

    public required PickListGenerationCounters Counters { get; init; }

    public int WorkerIndex { get; set; }

    /// <summary>
    /// DEMO-7 (AS-01): round-robin index per pick list type (int value of PickListTypeEnum) for separate picker pools.
    /// The same instance can be shared across runs (Bin to Cluster passes it from one warehouse to the next).
    /// </summary>
    public IDictionary<int, int> WorkerIndexByPickListType { get; init; } = new Dictionary<int, int>();

    /// <summary>
    /// When set, only these order items are processed (short-pick regeneration).
    /// </summary>
    public IReadOnlyList<WmsOrderItem>? ShortPickOrderItems { get; init; }

    /// <summary>
    /// When set, only these order items are processed (sort remaining items request).
    /// </summary>
    public IReadOnlyList<WmsOrderItem>? SortOrderItems { get; init; }

    /// <summary>
    /// When set, Step 2 uses this priority instead of order-based rules.
    /// </summary>
    public int? FixedPriority { get; init; }

    /// <summary>
    /// When true, Step 3 assigns a route-based drop location only.
    /// </summary>
    public bool UseRouteOnlyDropZone { get; init; }

    /// <summary>
    /// Maximum number of unique SKUs allowed in a single pick list (default: 30).
    /// </summary>
    public int MaxUniqueSkus { get; init; } = 30;

    /// <summary>
    /// DEMO-4: Full Bin Only / All Bin filter applied by Step 5's combined branch.
    /// </summary>
    public BinAllocationModeEnum BinAllocationMode { get; init; } = BinAllocationModeEnum.AllBin;

    /// <summary>
    /// DEMO-4: when true, Step 5 combines all orders' lines into shared PickingToCluster pick lists.
    /// </summary>
    public bool CombineAcrossOrders { get; init; }

    /// <summary>
    /// DEMO-4: maximum number of distinct orders on one combined pick list. 0 means no cap.
    /// </summary>
    public int ClusterCapacity { get; init; }

    /// <summary>
    /// DEMO-4: orders that had at least one allocated line dropped by the Full Bin Only filter (only partly covered).
    /// </summary>
    public HashSet<long> OrdersWithExcludedLines { get; } = [];

    /// <summary>
    /// DEMO-5: Combine Bin Allocation, Cluster to Route. When true, Step 5 builds ClusterToRoute pick lists from
    /// cluster-bin lines of route orders: one per cluster bin, several drop-off points, shortage allotted by priority.
    /// </summary>
    public bool IsClusterToRoute { get; init; }

    /// <summary>
    /// DEMO-5 (CR-02): orders in a Cluster to Route run with no active route (Step 3 output). Nudge only, never blocks.
    /// </summary>
    public HashSet<long> OrdersWithoutRoute { get; } = [];

    /// <summary>
    /// DEMO-5 (CR-05): order item quantities left unmet when cluster-bin stock was allotted (Step 5 output).
    /// </summary>
    public List<ClusterShortfall> ClusterShortfalls { get; } = [];

    /// <summary>
    /// DEMO-5 (CR-04): the drop-off points (route drop location + quantity) of each ClusterToRoute pick list.
    /// </summary>
    public Dictionary<Guid, IReadOnlyList<DropOffPoint>> ClusterToRouteDropOffPoints { get; } = [];

    /// <summary>
    /// DEMO-6: Combine Bin Allocation, Bin to Route. When true, Step 3 keeps every line of a routed order (no cluster-bin
    /// clearing) and Step 5 builds one PickingToRoute pick list per (RouteId, ZoneId), with no weight split (BR-02).
    /// </summary>
    public bool IsBinToRoute { get; init; }

    /// <summary>
    /// DEMO-6 (BR-04): in a Bin to Route run, frozen lines go to one PickingToFrozenCluster pick list per zone.
    /// </summary>
    public bool EnableFrozenClusterPicking { get; init; }

    /// <summary>
    /// DEMO-6: OrderId → active RouteId (Step 3 output). Orders without a route are absent.
    /// </summary>
    public IReadOnlyDictionary<long, int> OrderRouteByOrderId { get; set; } = new Dictionary<long, int>();

    /// <summary>
    /// DEMO-6 (BR-04): ZoneId → frozen cluster bin id (Step 3 output, only filled when frozen cluster picking is on).
    /// </summary>
    public IReadOnlyDictionary<long, long> FrozenClusterBinByZoneId { get; set; } = new Dictionary<long, long>();

    /// <summary>
    /// In-memory order item allocations loaded from persisted InventoryAllocation rows (Step 1 output).
    /// </summary>
    public List<OrderItemAllocationDraft> OrderItemDrafts { get; } = [];

    /// <summary>
    /// Flattened, sorted allocation lines (Step 4 output).
    /// </summary>
    public List<PickListAllocationLineDraft> AllocationLines { get; } = [];

    /// <summary>
    /// Persisted pick lists (Step 5 output).
    /// </summary>
    public List<PickListEntity> PickLists { get; } = [];

    public long WarehouseId => Orders[0].WarehouseId;
}

internal sealed class PickListGenerationCounters
{
    public int OrdersProcessed;
    public int PickListsCreated;
    public int OrdersMarkedGenerated;
    public int OrdersDiscontinued;
    public int DropZoneStepsExecuted;
    public int WorkerAssignmentStepsExecuted;
    public int ItemsFullyAllocated;
    public int ItemsPartiallyAllocated;
    public int ItemsUnallocated;
    public int ItemsSkippedRouteFinalZone;
    public int WorkersAssigned;
    public int InventoryLedgerEntriesCreated;
    public int OutwardBatchesCreated;

    public GeneratePickListsResult ToResult() => new(
        OrdersProcessed,
        PickListsCreated,
        OrdersMarkedGenerated,
        OrdersDiscontinued,
        DropZoneStepsExecuted,
        WorkerAssignmentStepsExecuted,
        ItemsFullyAllocated,
        ItemsPartiallyAllocated,
        ItemsUnallocated,
        ItemsSkippedRouteFinalZone,
        WorkersAssigned);
}

internal static class PickListPriorityResolver
{
    //TODO: check exact customer type
    private const string HoreccaCustomerType = "horecca";

    public static int Resolve(WmsOrder order, int? fixedPriority = null)
    {
        if (fixedPriority.HasValue)
            return fixedPriority.Value;

        var orderType = order.OrderDeliveryType?.Trim().ToLowerInvariant();
        var isHorecca = order.CustomerType?.Equals(HoreccaCustomerType, StringComparison.OrdinalIgnoreCase) == true;
        var hasCluster = !string.IsNullOrWhiteSpace(order.ClusterId);

        return orderType switch
        {
            "quick" when isHorecca => 1,
            "quick" => 2,
            "standard" when hasCluster => 5,
            "standard" when isHorecca => 3,
            "standard" => 4,
            _ => 4
        };
    }
}
