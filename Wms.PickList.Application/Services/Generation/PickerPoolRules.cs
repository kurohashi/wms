using Wms.PickList.Application.Enums;

namespace Wms.PickList.Application.Services.Generation;

/// <summary>
/// DEMO-7 (AS-01): separate pickers per pick list type. Pure and generic over the worker type, so the test project
/// compiles this file without Wms.Domain.
/// </summary>
public static class PickerPoolRules
{
    /// <summary>
    /// Selects the worker for one pick list.
    /// <list type="bullet">
    /// <item>When <paramref name="separatePickersEnabled"/> is true and the <see cref="PickListTypeEnum"/> name of
    /// <paramref name="pickListType"/> has a non-empty pool in <paramref name="poolsByTypeName"/> (name matched
    /// case-insensitively), the available workers are filtered to the pool's ids (ordinal, case-insensitive) and
    /// selected round robin with that type's own index in <paramref name="indexByType"/>. If none of the pool's workers
    /// is available, null is returned: there is no fallback to the shared pool.</item>
    /// <item>Otherwise (switch off, unknown type, or no pool configured for the type) today's shared round robin is
    /// used: <c>workers[sharedIndex % workers.Count]</c>, then <paramref name="sharedIndex"/> is incremented.</item>
    /// </list>
    /// Returns null when <paramref name="workers"/> is empty.
    /// </summary>
    public static TWorker? SelectWorker<TWorker>(
        IReadOnlyList<TWorker> workers,
        Func<TWorker, string> idOf,
        int pickListType,
        IReadOnlyDictionary<string, List<string>>? poolsByTypeName,
        bool separatePickersEnabled,
        IDictionary<int, int> indexByType,
        ref int sharedIndex)
        where TWorker : class
    {
        if (workers.Count == 0)
            return null;

        var pool = separatePickersEnabled ? PoolFor(pickListType, poolsByTypeName) : null;
        if (pool is null)
        {
            var shared = workers[Math.Abs(sharedIndex % workers.Count)];
            sharedIndex++;
            return shared;
        }

        var poolIds = new HashSet<string>(pool.Where(id => !string.IsNullOrWhiteSpace(id)).Select(id => id.Trim()),
            StringComparer.OrdinalIgnoreCase);
        var available = workers.Where(w => poolIds.Contains(idOf(w))).ToList();
        if (available.Count == 0)
            return null;

        indexByType.TryGetValue(pickListType, out var index);
        var selected = available[Math.Abs(index % available.Count)];
        indexByType[pickListType] = index + 1;
        return selected;
    }

    /// <summary>The configured, non-empty pool for the type, or null when there is none.</summary>
    private static List<string>? PoolFor(int pickListType, IReadOnlyDictionary<string, List<string>>? poolsByTypeName)
    {
        if (poolsByTypeName is null || poolsByTypeName.Count == 0)
            return null;

        var typeName = Enum.GetName(typeof(PickListTypeEnum), pickListType);
        if (typeName is null)
            return null;

        var pool = poolsByTypeName.TryGetValue(typeName, out var exact)
            ? exact
            : poolsByTypeName.FirstOrDefault(p => string.Equals(p.Key, typeName, StringComparison.OrdinalIgnoreCase)).Value;

        return pool is { Count: > 0 } && pool.Any(id => !string.IsNullOrWhiteSpace(id)) ? pool : null;
    }
}
