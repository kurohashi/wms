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
}
