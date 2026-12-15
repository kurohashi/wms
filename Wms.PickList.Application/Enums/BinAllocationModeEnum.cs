using System.Text.Json.Serialization;

namespace Wms.PickList.Application.Enums;

/// <summary>
/// DEMO-4 (BC-01 / BC-02): which allocated bins a Bin to Cluster (PickingToCluster) run turns into pick lists.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum BinAllocationModeEnum
{
    /// Pick lists for every allocated bin (full and partial picks).
    AllBin = 0,

    /// Pick lists only for bins the cluster's combined allocation empties; partial-pick bins are skipped.
    FullBinOnly = 1
}
