using Wms.PickList.Application.Services.Allocation;
using Xunit;

namespace Wms.PickList.Allocation.Tests;

// DEMO-3: Combine Bin Allocation Strategy (PRD section 4). One fact per acceptance criterion, named after its ID.
// Default fixture unless stated: one SKU, one unexpired batch, equal velocity, Bulk = 1,
// bins P1 40, P2 30, S1 100, S2 60 (P = picking bin, S = storage bin).
//
// Ids are chosen so the final tie-break (BinId ascending) and BatchId order can never explain a result by accident:
// the bin a rule should pick has the higher BinId, and the earlier-expiring batch has the higher BatchId.
public class CombineBinAllocationPlannerTests
{
    private static readonly DateOnly Today = new(2026, 12, 14);

    private const long BatchLate = 10;
    private const long BatchEarly = 20;
    private const long BatchExpired = 5;

    private static readonly DateOnly EarlyExpiry = new(2027, 1, 31);
    private static readonly DateOnly LateExpiry = new(2027, 6, 30);

    // ---------------- Bulk = 1 ----------------

    [Fact]
    public void AC01_Required230_EqualsAllBins_AllocatesAllBinsInFull_Attempt0()
    {
        var result = Run(230m, AllocationRuleSet.Bulk1, DefaultBins());

        AssertLines(result,
            Line("P1", 40m, AllocationAttempt.Attempt0),
            Line("P2", 30m, AllocationAttempt.Attempt0),
            Line("S1", 100m, AllocationAttempt.Attempt0),
            Line("S2", 60m, AllocationAttempt.Attempt0));
        Assert.Equal(0m, result.UnallocatedQty);
    }

    [Fact]
    public void AC02_Required250_AboveAllBins_AllocatesAllBinsInFull_Leaves20Unallocated()
    {
        var result = Run(250m, AllocationRuleSet.Bulk1, DefaultBins());

        AssertLines(result,
            Line("P1", 40m, AllocationAttempt.Attempt0),
            Line("P2", 30m, AllocationAttempt.Attempt0),
            Line("S1", 100m, AllocationAttempt.Attempt0),
            Line("S2", 60m, AllocationAttempt.Attempt0));
        Assert.Equal(20m, result.UnallocatedQty);
    }

    [Fact]
    public void AC03_Required100_PicksSingleFullBinS1_NotP1PlusS2()
    {
        var result = Run(100m, AllocationRuleSet.Bulk1, DefaultBins());

        AssertLines(result,
            Line("S1", 100m, AllocationAttempt.Attempt1));
        Assert.Equal(0m, result.UnallocatedQty);
    }

    [Fact]
    public void AC04_Required130_PicksS1PlusP2_FewestBins_NotP1P2S2()
    {
        var result = Run(130m, AllocationRuleSet.Bulk1, DefaultBins());

        AssertLines(result,
            Line("S1", 100m, AllocationAttempt.Attempt1),
            Line("P2", 30m, AllocationAttempt.Attempt1));
        Assert.Equal(0m, result.UnallocatedQty);
    }

    [Fact]
    public void AC05_EqualFullBins_PrefersPickingBinP9()
    {
        var bins = new[]
        {
            Bin("P9", 100m, picking: true),
            Bin("S9", 100m, picking: false),
        };

        var result = Run(100m, AllocationRuleSet.Bulk1, bins);

        AssertLines(result,
            Line("P9", 100m, AllocationAttempt.Attempt1));
        Assert.Equal(0m, result.UnallocatedQty);
    }

    [Fact]
    public void AC06_Required120_NoExactSet_TakesS1Full_ThenP2Partial_Attempt2()
    {
        var result = Run(120m, AllocationRuleSet.Bulk1, DefaultBins());

        AssertLines(result,
            Line("S1", 100m, AllocationAttempt.Attempt2),
            Line("P2", 20m, AllocationAttempt.Attempt2));
        Assert.Equal(0m, result.UnallocatedQty);
    }

    [Fact]
    public void AC07_Required180_TakesS1AndS2Full_ThenP2Partial_Attempt2()
    {
        var result = Run(180m, AllocationRuleSet.Bulk1, DefaultBins());

        AssertLines(result,
            Line("S1", 100m, AllocationAttempt.Attempt2),
            Line("S2", 60m, AllocationAttempt.Attempt2),
            Line("P2", 20m, AllocationAttempt.Attempt2));
        Assert.Equal(0m, result.UnallocatedQty);
    }

    [Fact]
    public void AC08_Required50_BelowSmallestStorageBin_TakesP2ThenP1_Attempt2()
    {
        var result = Run(50m, AllocationRuleSet.Bulk1, DefaultBins());

        AssertLines(result,
            Line("P2", 30m, AllocationAttempt.Attempt2),
            Line("P1", 20m, AllocationAttempt.Attempt2));
        Assert.Equal(0m, result.UnallocatedQty);
    }

    [Fact]
    public void AC09_PickingBinsCannotCoverBalance_FallsToAttempt3_MinimumMovement_S1Partial()
    {
        var bins = new[]
        {
            Bin("S1", 100m, picking: false),
            Bin("S2", 60m, picking: false),
            Bin("P1", 10m, picking: true),
        };

        var result = Run(90m, AllocationRuleSet.Bulk1, bins);

        AssertLines(result,
            Line("S1", 90m, AllocationAttempt.Attempt3));
        Assert.Equal(0m, result.UnallocatedQty);
    }

    // ---------------- Bulk = 0 / FROZEN / FRESH ----------------

    [Fact]
    public void AC10_Bulk0_SortsByQtyAscending_TakesP2P1ThenS2Partial()
    {
        var bins = new[]
        {
            Bin("P1", 40m, picking: true),
            Bin("P2", 30m, picking: true),
            Bin("S2", 60m, picking: false),
        };

        var result = Run(90m, AllocationRuleSet.Bulk0, bins);

        AssertLines(result,
            Line("P2", 30m, AllocationAttempt.Attempt1),
            Line("P1", 40m, AllocationAttempt.Attempt1),
            Line("S2", 20m, AllocationAttempt.Attempt1));
        Assert.Equal(0m, result.UnallocatedQty);
    }

    [Fact]
    public void AC11_Bulk0_EqualQty_PickingBinFirst_P7FullThenS7Partial()
    {
        var bins = new[]
        {
            Bin("S7", 30m, picking: false),
            Bin("P7", 30m, picking: true),
        };

        var result = Run(45m, AllocationRuleSet.Bulk0, bins);

        AssertLines(result,
            Line("P7", 30m, AllocationAttempt.Attempt1),
            Line("S7", 15m, AllocationAttempt.Attempt1));
        Assert.Equal(0m, result.UnallocatedQty);
    }

    // ---------------- Batch handling ----------------

    [Fact]
    public void AC12_Fefo_EarlierBatchBinsUsed_NotBetterMatchingLaterBatchBin()
    {
        var bins = new[]
        {
            Bin("L100", 100m, picking: false, batch: BatchLate, expiry: LateExpiry),
            Bin("E70", 70m, picking: false, batch: BatchEarly, expiry: EarlyExpiry),
            Bin("E30", 30m, picking: false, batch: BatchEarly, expiry: EarlyExpiry),
        };

        var result = Run(100m, AllocationRuleSet.Bulk1, bins);

        AssertLines(result,
            Line("E70", 70m, AllocationAttempt.Attempt0, BatchEarly),
            Line("E30", 30m, AllocationAttempt.Attempt0, BatchEarly));
        Assert.Equal(0m, result.UnallocatedQty);
    }

    [Fact]
    public void AC13_ExpiredBatchExcluded_Only60FromUnexpiredBin_40Unallocated()
    {
        var bins = new[]
        {
            Bin("X100", 100m, picking: false, batch: BatchExpired, expiry: Today.AddDays(-1)),
            Bin("U60", 60m, picking: false, batch: BatchLate, expiry: LateExpiry),
        };

        var result = Run(100m, AllocationRuleSet.Bulk1, bins);

        AssertLines(result,
            Line("U60", 60m, AllocationAttempt.Attempt0, BatchLate));
        Assert.Equal(40m, result.UnallocatedQty);
    }

    [Fact]
    public void AC14_Attempt3Tie_PrefersHigherVelocityStorageBinS2()
    {
        var bins = new[]
        {
            Bin("S1", 100m, picking: false, velocity: 5m),
            Bin("S2", 100m, picking: false, velocity: 9m),
            Bin("P1", 10m, picking: true),
        };

        var result = Run(95m, AllocationRuleSet.Bulk1, bins);

        AssertLines(result,
            Line("S2", 95m, AllocationAttempt.Attempt3));
        Assert.Equal(0m, result.UnallocatedQty);
    }

    [Fact]
    public void AC15_Bulk0_BalanceCarriesToNextBatch_P1FromEarly_S1PartialFromLate()
    {
        var bins = new[]
        {
            Bin("S1", 100m, picking: false, batch: BatchLate, expiry: LateExpiry),
            Bin("P1", 40m, picking: true, batch: BatchEarly, expiry: EarlyExpiry),
        };

        var result = Run(70m, AllocationRuleSet.Bulk0, bins);

        AssertLines(result,
            Line("P1", 40m, AllocationAttempt.Attempt0, BatchEarly),
            Line("S1", 30m, AllocationAttempt.Attempt1, BatchLate));
        Assert.Equal(0m, result.UnallocatedQty);
    }

    // ---------------- Rule-set choice ----------------

    [Fact]
    public void AC16_RuleSetChoice_Bulk1OnlyForBulkPickWithoutStorageType()
    {
        var chillerStorageType = new Guid("6f1c2a4e-0000-4000-8000-00000000c41e");
        var plain = new[] { Bin("S1", 100m, picking: false), Bin("P1", 40m, picking: true) };
        var chilled = new[]
        {
            Bin("S1", 100m, picking: false),
            Bin("P1", 40m, picking: true, storageType: chillerStorageType),
        };

        Assert.False(CombineBinAllocationPlanner.IsFrozenOrFresh(plain));
        Assert.True(CombineBinAllocationPlanner.IsFrozenOrFresh(chilled));

        Assert.Equal(AllocationRuleSet.Bulk1,
            CombineBinAllocationPlanner.SelectRuleSet(true, CombineBinAllocationPlanner.IsFrozenOrFresh(plain)));
        Assert.Equal(AllocationRuleSet.Bulk0,
            CombineBinAllocationPlanner.SelectRuleSet(true, CombineBinAllocationPlanner.IsFrozenOrFresh(chilled)));
        Assert.Equal(AllocationRuleSet.Bulk0,
            CombineBinAllocationPlanner.SelectRuleSet(false, CombineBinAllocationPlanner.IsFrozenOrFresh(plain)));
        Assert.Equal(AllocationRuleSet.Bulk0,
            CombineBinAllocationPlanner.SelectRuleSet(false, CombineBinAllocationPlanner.IsFrozenOrFresh(chilled)));
    }

    // ---------------- Fixture helpers ----------------

    private static CandidateBin[] DefaultBins() => new[]
    {
        Bin("P1", 40m, picking: true),
        Bin("P2", 30m, picking: true),
        Bin("S1", 100m, picking: false),
        Bin("S2", 60m, picking: false),
    };

    /// <summary>Fixed bin ids. The bin a rule should choose always has the higher id of any tied pair.</summary>
    private static long BinId(string label) => label switch
    {
        "S1" => 101,
        "S2" => 102,
        "S7" => 107,
        "S9" => 109,
        "P1" => 201,
        "P2" => 202,
        "P7" => 207,
        "P9" => 209,
        "L100" => 300,
        "E70" => 301,
        "E30" => 302,
        "X100" => 400,
        "U60" => 401,
        _ => throw new ArgumentOutOfRangeException(nameof(label), label, "Unknown bin label."),
    };

    private static CandidateBin Bin(
        string label,
        decimal qty,
        bool picking,
        decimal velocity = 1m,
        long batch = BatchEarly,
        DateOnly? expiry = null,
        Guid? storageType = null)
        => new CandidateBin(
            RowKey: 10_000 + BinId(label),
            BinId: BinId(label),
            BatchId: batch,
            BatchExpiry: expiry ?? EarlyExpiry,
            AvailableQty: qty,
            IsPickingBin: picking,
            Velocity: velocity,
            StorageTypeId: storageType);

    private static PlanResult Run(decimal required, AllocationRuleSet ruleSet, IReadOnlyList<CandidateBin> bins)
        => CombineBinAllocationPlanner.Plan(new PlanRequest(
            RequiredQty: required,
            RuleSet: ruleSet,
            Candidates: bins,
            Today: Today));

    private static (long BinId, long BatchId, decimal Qty, AllocationAttempt Attempt) Line(
        string label, decimal qty, AllocationAttempt attempt, long batch = BatchEarly)
        => (BinId(label), batch, qty, attempt);

    /// <summary>Asserts the planned lines exactly: BinId, BatchId, Qty and Attempt of every line, in any order.</summary>
    private static void AssertLines(
        PlanResult result,
        params (long BinId, long BatchId, decimal Qty, AllocationAttempt Attempt)[] expected)
    {
        var actual = result.Lines
            .Select(l => (l.BinId, l.BatchId, l.Qty, l.Attempt))
            .OrderBy(t => t.BinId).ThenBy(t => t.BatchId).ThenBy(t => t.Qty)
            .ToList();
        var want = expected
            .OrderBy(t => t.BinId).ThenBy(t => t.BatchId).ThenBy(t => t.Qty)
            .ToList();

        Assert.Equal(want, actual);
    }
}
