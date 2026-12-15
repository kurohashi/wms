using Wms.PickList.Application.Enums;

namespace Wms.PickList.Application.Dto;

/// <summary>
/// DEMO-4: result of a Bin to Cluster (PickingToCluster) combined pick list run for one cluster.
/// </summary>
public sealed record GenerateClusterCombinedPickListsResultDto(
    string ClusterId,
    BinAllocationModeEnum BinAllocationMode,
    int ClusterCapacity,
    int OrdersProcessed,
    int PickListsCreated,
    int OrdersMarkedGenerated,
    int WorkersAssigned);
