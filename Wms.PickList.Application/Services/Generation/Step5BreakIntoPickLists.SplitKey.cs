namespace Wms.PickList.Application.Services.Generation;

/// <summary>
/// The fields of an allocation line that decide whether Step 5 starts a new pick list.
/// <see cref="BinId"/> is the From location; in Cluster to Route mode it is the cluster bin.
/// </summary>
internal readonly record struct PickListSplitKey(
    long? DropLocationId,
    Guid? StorageTypeId,
    int Priority,
    long? SkillId,
    bool IsFromClusterBin,
    long BinId);

/// <summary>DEMO-5 (CR-04): one drop-off point of a Cluster to Route pick list and the quantity dropped there.</summary>
internal sealed record DropOffPoint(long? DropLocationId, decimal Quantity);

/// <summary>
/// Pure part of Step 5 (no EF types), so it compiles into Wms.PickList.Allocation.Tests.
/// </summary>
internal sealed partial class Step5BreakIntoPickLists
{
    /// <summary>
    /// Whether the line with key <paramref name="current"/> needs a new pick list after the line with key
    /// <paramref name="previous"/> (null = no pick list yet).
    /// <para>Default mode: any change of drop location, storage type, priority, skill or cluster flag starts a new
    /// pick list (the behaviour before DEMO-5).</para>
    /// <para>Cluster to Route (DEMO-5, CR-03/CR-04): one pick list per cluster bin (From) that can serve several
    /// drop-off points. A change of drop location (route) or of order priority does NOT start a new pick list; a
    /// change of From bin, storage type, skill or cluster flag does.</para>
    /// The MaxUniqueSkus and weight limits are applied separately by the caller in both modes.
    /// </summary>
    internal static bool ShouldStartNewPickList(PickListSplitKey? previous, PickListSplitKey current, bool isClusterToRoute)
    {
        if (previous is not { } prev)
            return true;

        if (isClusterToRoute)
        {
            return prev.BinId != current.BinId
                   || prev.StorageTypeId != current.StorageTypeId
                   || prev.SkillId != current.SkillId
                   || prev.IsFromClusterBin != current.IsFromClusterBin;
        }

        return prev.DropLocationId != current.DropLocationId
               || prev.StorageTypeId != current.StorageTypeId
               || prev.Priority != current.Priority
               || prev.SkillId != current.SkillId
               || prev.IsFromClusterBin != current.IsFromClusterBin;
    }

    /// <summary>
    /// DEMO-5 (CR-04 / AC-24): the drop-off points of one pick list, with the quantity for each, in first-seen order.
    /// </summary>
    internal static IReadOnlyList<DropOffPoint> SummarizeDropOffPoints(IEnumerable<(long? DropLocationId, decimal Quantity)> lines)
    {
        ArgumentNullException.ThrowIfNull(lines);

        var order = new List<long?>();
        var totals = new Dictionary<long, decimal>();
        decimal? unrouted = null;

        foreach (var (drop, qty) in lines)
        {
            if (drop is { } id)
            {
                if (!totals.ContainsKey(id))
                {
                    totals[id] = 0m;
                    order.Add(id);
                }

                totals[id] += qty;
            }
            else
            {
                if (unrouted is null)
                    order.Add(null);
                unrouted = (unrouted ?? 0m) + qty;
            }
        }

        return order
            .Select(d => new DropOffPoint(d, d is { } id ? totals[id] : unrouted ?? 0m))
            .ToList();
    }
}
