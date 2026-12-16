using System.Text.Json.Serialization;

namespace Wms.PickList.Application.Enums;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum PickListTypeEnum
{
    
    /// 1. Picking Bins → To Cluster Bins/Zone
    PickingToCluster = 1,

    /// 2. Cluster Bins → Route Bins/Zone
    ClusterToRoute = 2,

    /// 3. Picking Zone → Final Route Zone for Short Pick (For sorting case)
    PickingToFinalRouteShortPick = 3,

    /// 4. Route Zone → To Final Route Zone (For specific storage types like Chiller, Freezer, etc.)
    RouteToFinalRoute = 4,

    /// 5. DEMO-6: Picking Bins → Route Bins (Bin to Route). One pick list per route and zone.
    PickingToRoute = 5,

    /// 6. DEMO-6: Picking Bins (frozen) → the zone's frozen cluster bin (Bin to FrzCluster). One pick list per zone.
    PickingToFrozenCluster = 6
}
