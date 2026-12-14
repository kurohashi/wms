namespace Wms.PickList.Application.Common;

public sealed class PickListSettings
{
    public const string SectionName = "PickListSettings";

    public int MaxUniqueSkus { get; set; } = 30;

    /// <summary>
    /// Bin storage-type codes (StorageType.Code, compared OrdinalIgnoreCase) that hold frozen stock.
    /// A SKU found in one of these bins is FROZEN: it is allocated only from these bins, with no fallback,
    /// and always with the Bulk = 0 rules. Configured items are added to these defaults.
    /// </summary>
    public string[] FrozenStorageTypeCodes { get; set; } = ["FROZEN", "FREEZER"];

    /// <summary>
    /// Bin storage-type codes (StorageType.Code, compared OrdinalIgnoreCase) that hold fresh / chilled stock.
    /// A SKU found in one of these bins (and in no frozen bin) is FRESH: it is allocated only from these bins
    /// and always with the Bulk = 0 rules. Configured items are added to these defaults.
    /// </summary>
    public string[] FreshStorageTypeCodes { get; set; } = ["FRESH", "CHILLED", "CHILLER"];

    /// <summary>
    /// FRESH batches whose expiry is earlier than today + this many days are not allocated.
    /// </summary>
    public int FreshMinRemainingShelfLifeDays { get; set; } = 2;
}
