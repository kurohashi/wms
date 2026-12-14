namespace Wms.PickList.Application.Services.Allocation;

/// <summary>
/// Values written to <c>InventoryAllocation.StrategyUsed</c>. Every code starts with "FEFO" so readers that
/// only need the base strategy can use <c>StartsWith("FEFO")</c>, and no code is longer than
/// <see cref="MaxLength"/> characters.
/// </summary>
/// <remarks>
/// Ambient: FEFO_BULK_A0 .. FEFO_BULK_A3 (Bulk = 1) and FEFO_STD (Bulk = 0).
/// Frozen: FEFO_FROZEN_STD (and FEFO_FROZEN_BULK_A0 .. A3 if a caller forces bulk rules).
/// Fresh: FEFO_FRESH_STD (and FEFO_FRESH_BULK_A0 .. A3 if a caller forces bulk rules).
/// </remarks>
public static class AllocationStrategyCodes
{
    /// <summary>Longest code this class can produce.</summary>
    public const int MaxLength = 20;

    /// <summary>The highest Bulk = 1 attempt number.</summary>
    public const int LastBulkAttempt = 3;

    /// <summary>Code for an ambient SKU allocated with the Bulk = 0 rules.</summary>
    public const string Standard = "FEFO_STD";

    /// <summary>Returns the StrategyUsed code for a temperature class and Bulk = 1 attempt (null for the Bulk = 0 rules).</summary>
    /// <exception cref="ArgumentOutOfRangeException">The attempt is outside 0 to 3.</exception>
    public static string For(TemperatureClass temperature, int? bulkAttempt)
    {
        if (bulkAttempt is < 0 or > LastBulkAttempt)
            throw new ArgumentOutOfRangeException(nameof(bulkAttempt), bulkAttempt, "Bulk attempts are numbered 0 to 3.");

        var prefix = temperature switch
        {
            TemperatureClass.Frozen => "FEFO_FROZEN",
            TemperatureClass.Fresh => "FEFO_FRESH",
            _ => "FEFO"
        };

        return bulkAttempt is int attempt
            ? prefix + "_BULK_A" + attempt.ToString(System.Globalization.CultureInfo.InvariantCulture)
            : prefix + "_STD";
    }
}
