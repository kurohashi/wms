namespace Wms.PickList.Application.Common;

public sealed class PickListSettings
{
    public const string SectionName = "PickListSettings";

    public int MaxUniqueSkus { get; set; } = 30;

    /// <summary>
    /// DEMO-4 (CF-02): default maximum number of distinct orders on one combined cluster pick list.
    /// 0 or less means no cap. A request may override it.
    /// </summary>
    public int ClusterCapacity { get; set; } = 20;

    /// <summary>
    /// DEMO-5: the Combine Bin Allocation "Cluster to Route" switch. When true, pick list generation creates
    /// ClusterToRoute pick lists (one per cluster bin, several route drop-off points, shortage allotted by order
    /// priority then creation time). Off by default, so default generation does not change.
    /// </summary>
    public bool EnableClusterToRoute { get; set; } = false;

    /// <summary>
    /// DEMO-6: the Combine Bin Allocation "Bin to Route" switch (PRD 5.3). When true, the route batch run creates one
    /// PickingToRoute pick list per route and zone from the remaining unlinked allocations. Off by default.
    /// </summary>
    public bool EnableBinToRoute { get; set; }

    /// <summary>
    /// DEMO-6 (BR-04): frozen Bin to FrzCluster pick lists (one per zone, into the zone's frozen cluster bin). Only read
    /// when <see cref="EnableBinToRoute"/> is on. Off by default: the PRD's VER2 target date has passed and no new one
    /// is confirmed; while off, frozen lines go onto the route+zone Bin to Route pick list.
    /// </summary>
    public bool EnableFrozenClusterPicking { get; set; }
}
