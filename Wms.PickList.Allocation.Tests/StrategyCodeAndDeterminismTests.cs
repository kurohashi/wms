using static Wms.PickList.Allocation.Tests.TestData;

namespace Wms.PickList.Allocation.Tests;

/// <summary>
/// AC8 (StrategyUsed codes from AllocationStrategyCodes.For) and the determinism guarantee:
/// the same input always gives the same output, with BinId ascending as the last tie-break.
/// </summary>
public sealed class StrategyCodeAndDeterminismTests
{
    [Theory]
    [InlineData(TemperatureClass.Ambient, 0, "FEFO_BULK_A0")]
    [InlineData(TemperatureClass.Ambient, 1, "FEFO_BULK_A1")]
    [InlineData(TemperatureClass.Ambient, 2, "FEFO_BULK_A2")]
    [InlineData(TemperatureClass.Ambient, 3, "FEFO_BULK_A3")]
    [InlineData(TemperatureClass.Ambient, null, "FEFO_STD")]
    [InlineData(TemperatureClass.Frozen, null, "FEFO_FROZEN_STD")]
    [InlineData(TemperatureClass.Fresh, null, "FEFO_FRESH_STD")]
    [InlineData(TemperatureClass.Frozen, 3, "FEFO_FROZEN_BULK_A3")]
    [InlineData(TemperatureClass.Fresh, 0, "FEFO_FRESH_BULK_A0")]
    public void AC8_StrategyCodes_NameTheRuleSetAndAttempt(TemperatureClass temperature, int? attempt, string expected)
    {
        Assert.Equal(expected, AllocationStrategyCodes.For(temperature, attempt));
    }

    [Fact]
    public void AC8_EveryStrategyCode_StartsWithFefo_AndFitsTwentyCharacters()
    {
        int?[] attempts = [null, 0, 1, 2, 3];

        foreach (var temperature in Enum.GetValues<TemperatureClass>())
        {
            foreach (var attempt in attempts)
            {
                var code = AllocationStrategyCodes.For(temperature, attempt);

                Assert.StartsWith("FEFO", code, StringComparison.Ordinal);
                Assert.True(
                    code.Length <= AllocationStrategyCodes.MaxLength,
                    $"{code} is longer than {AllocationStrategyCodes.MaxLength} characters.");
            }
        }

        Assert.Equal(20, AllocationStrategyCodes.MaxLength);
        Assert.Equal("FEFO_STD", AllocationStrategyCodes.Standard);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(4)]
    public void AC8_StrategyCodes_RejectUnknownAttempts(int attempt)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => AllocationStrategyCodes.For(TemperatureClass.Ambient, attempt));
    }

    [Fact]
    public void AC8_PlannedLines_CarryTheCodeOfTheAttemptThatProducedThem()
    {
        var plan = Plan(Bulk(10), Reserve(1, 6), Reserve(2, 6));

        Assert.All(plan, l => Assert.Equal(AllocationStrategyCodes.For(TemperatureClass.Ambient, l.BulkAttempt), l.StrategyCode));
        Assert.All(plan, l => Assert.Equal("FEFO_BULK_A2", l.StrategyCode));
    }

    [Fact]
    public void Determinism_SameInput_SameOutput_WhateverTheInputOrder()
    {
        BinAllocationCandidate[] candidates =
        [
            Reserve(9, 5, expiresInDays: 5),
            Picking(4, 3, expiresInDays: 2),
            Reserve(3, 5, expiresInDays: 5),
            Reserve(6, 5, expiresInDays: 5),
            Picking(8, 7, expiresInDays: 9)
        ];

        var forward = Describe(Plan(Bulk(14), candidates));
        // Enumerable.Reverse explicitly: on C# 14, array.Reverse() binds to the in-place span overload.
        var reversed = Describe(Plan(Bulk(14), Enumerable.Reverse(candidates).ToArray()));
        var again = Describe(Plan(Bulk(14), candidates));

        // No single bin covers 14 and reserve stock is 15, so attempt 2 combines reserve bins 3, 6, 9 by BinId.
        Assert.Equal("3:5, 6:5, 9:4", forward);
        Assert.Equal(forward, reversed);
        Assert.Equal(forward, again);
    }

    [Fact]
    public void Determinism_BinIdIsTheLastTieBreak_ThenBatchId()
    {
        var plan = Plan(
            Standard(12),
            Picking(5, 4, batchId: 52),
            Picking(5, 4, batchId: 51),
            Picking(2, 4, batchId: 70));

        Assert.Equal("2:4, 5:4, 5:4", Describe(plan));
        Assert.Equal("70, 51, 52", string.Join(", ", plan.Select(l => l.Candidate.BatchId)));
    }

    [Theory]
    [InlineData(0.0, 0)]
    [InlineData(-3.0, 0)]
    [InlineData(0.99, 0)]
    [InlineData(1.0, 1)]
    [InlineData(10.9, 10)]
    public void FloorQty_KeepsWholeUnitsOnly(double qty, int expected)
    {
        Assert.Equal(expected, CombineBinAllocationPlanner.FloorQty((decimal)qty));
    }
}
