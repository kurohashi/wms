using System.Globalization;
using Wms.PickList.Application.Services.Allocation;

namespace Wms.PickList.Allocation.Tests;

/// <summary>
/// DEMO-3 acceptance tests for the Combine Bin Allocation engine, one [Fact] per ticket AC (AC01_ to AC16_).
/// Unless a test says otherwise: one SKU, one unexpired batch, velocity 1, and the default bins
/// P1 40 and P2 30 (picking bins), S1 100 and S2 60 (storage bins).
/// Every test checks each planned line's BinId, Qty and Attempt in emission order, and the UnallocatedQty.
/// </summary>
public class CombineBinAllocationPlannerTests
{
    private static readonly DateOnly Today = new(2026, 12, 14);

    private const long P1 = 1;
    private const long P2 = 2;
    private const long P7 = 7;
    private const long P9 = 9;
    private const long S1 = 11;
    private const long S2 = 12;
    private const long S7 = 17;
    private const long S9 = 19;

    private const long ExpiredBatch = 50;
    private const long EarlierBatch = 100;
    private const long LaterBatch = 200;

    [Fact]
    public void AC01_Bulk1_RequiredEqualsAllBinsOfTheBatch_TakesEveryBinInFull_Attempt0()
    {
        var result = Plan(230, AllocationRuleSet.Bulk1, DefaultBins());

        AssertPlan(result, 0,
            (S1, 100, AllocationAttempt.Attempt0),
            (S2, 60, AllocationAttempt.Attempt0),
            (P2, 30, AllocationAttempt.Attempt0),
            (P1, 40, AllocationAttempt.Attempt0));
    }

    [Fact]
    public void AC02_Bulk1_RequiredAboveAllBinsOfTheBatch_TakesEveryBinInFull_LeavesTheRestUnallocated()
    {
        var result = Plan(250, AllocationRuleSet.Bulk1, DefaultBins());

        AssertPlan(result, 20,
            (S1, 100, AllocationAttempt.Attempt0),
            (S2, 60, AllocationAttempt.Attempt0),
            (P2, 30, AllocationAttempt.Attempt0),
            (P1, 40, AllocationAttempt.Attempt0));
    }

    [Fact]
    public void AC03_Bulk1_Required100_ExactSetWithFewestBins_GivesS1_100_NotP1PlusS2()
    {
        var result = Plan(100, AllocationRuleSet.Bulk1, DefaultBins());

        AssertPlan(result, 0, (S1, 100, AllocationAttempt.Attempt1));
    }

    [Fact]
    public void AC04_Bulk1_Required130_SearchesCombinations_GivesS1_100_PlusP2_30()
    {
        // Largest-first would take S1 100 then S2 60 and overshoot; the combination search finds S1 + P2.
        var result = Plan(130, AllocationRuleSet.Bulk1, DefaultBins());

        AssertPlan(result, 0,
            (S1, 100, AllocationAttempt.Attempt1),
            (P2, 30, AllocationAttempt.Attempt1));
    }

    [Fact]
    public void AC05_Bulk1_TwoExactSetsOfOneBin_PrefersThePickingBin_GivesP9_100()
    {
        var result = Plan(
            100,
            AllocationRuleSet.Bulk1,
            Bin(S9, 100, picking: false),
            Bin(P9, 100, picking: true));

        AssertPlan(result, 0, (P9, 100, AllocationAttempt.Attempt1));
    }

    [Fact]
    public void AC06_Bulk1_Required120_NoExactSet_StorageBinS1InFull_ThenP2_20_Attempt2()
    {
        var result = Plan(120, AllocationRuleSet.Bulk1, DefaultBins());

        AssertPlan(result, 0,
            (S1, 100, AllocationAttempt.Attempt2),
            (P2, 20, AllocationAttempt.Attempt2));
    }

    [Fact]
    public void AC07_Bulk1_Required180_StorageBinsS1AndS2InFull_ThenP2_20_Attempt2()
    {
        var result = Plan(180, AllocationRuleSet.Bulk1, DefaultBins());

        AssertPlan(result, 0,
            (S1, 100, AllocationAttempt.Attempt2),
            (S2, 60, AllocationAttempt.Attempt2),
            (P2, 20, AllocationAttempt.Attempt2));
    }

    [Fact]
    public void AC08_Bulk1_Required50_BelowEveryStorageBin_PickingBinsQtyLowToHigh_GivesP2_30_ThenP1_20()
    {
        var result = Plan(50, AllocationRuleSet.Bulk1, DefaultBins());

        AssertPlan(result, 0,
            (P2, 30, AllocationAttempt.Attempt2),
            (P1, 20, AllocationAttempt.Attempt2));
    }

    [Fact]
    public void AC09_Bulk1_PickingBinsCannotCoverTheBalance_Attempt3MinimumMovement_GivesS1_90()
    {
        // Attempt 2 takes S2 60 and leaves 30, more than picking bin P1 10 holds, so Attempt 3 restarts:
        // S1 (100) is the smallest total that covers 90.
        var result = Plan(
            90,
            AllocationRuleSet.Bulk1,
            Bin(S1, 100, picking: false),
            Bin(S2, 60, picking: false),
            Bin(P1, 10, picking: true));

        AssertPlan(result, 0, (S1, 90, AllocationAttempt.Attempt3));
    }

    [Fact]
    public void AC10_Bulk0_Required90_BinsQtyLowToHigh_GivesP2_30_P1_40_ThenS2_20()
    {
        var result = Plan(
            90,
            AllocationRuleSet.Bulk0,
            Bin(P1, 40, picking: true),
            Bin(P2, 30, picking: true),
            Bin(S2, 60, picking: false));

        AssertPlan(result, 0,
            (P2, 30, AllocationAttempt.Attempt1),
            (P1, 40, AllocationAttempt.Attempt1),
            (S2, 20, AllocationAttempt.Attempt1));
    }

    [Fact]
    public void AC11_Bulk0_EqualQty_PickingBinFirst_GivesP7_30_ThenS7_15()
    {
        var result = Plan(
            45,
            AllocationRuleSet.Bulk0,
            Bin(S7, 30, picking: false),
            Bin(P7, 30, picking: true));

        AssertPlan(result, 0,
            (P7, 30, AllocationAttempt.Attempt1),
            (S7, 15, AllocationAttempt.Attempt1));
    }

    [Fact]
    public void AC12_Bulk1_Fefo_EarlierBatchCoversTheQty_LaterBatchWithABetterSingleBinIsUntouched()
    {
        // The later batch has one exact bin of 100; FEFO still takes the earlier batch's 70 + 30 (BA-02).
        var result = Plan(
            100,
            AllocationRuleSet.Bulk1,
            Bin(S2, 100, picking: false, batchId: LaterBatch, expiry: Today.AddDays(40)),
            Bin(S1, 70, picking: false, batchId: EarlierBatch, expiry: Today.AddDays(10)),
            Bin(P1, 30, picking: true, batchId: EarlierBatch, expiry: Today.AddDays(10)));

        AssertPlan(result, 0,
            (S1, 70, AllocationAttempt.Attempt0),
            (P1, 30, AllocationAttempt.Attempt0));
        Assert.All(result.Lines, line => Assert.Equal(EarlierBatch, line.BatchId));
    }

    [Fact]
    public void AC13_ExpiredBatchIsExcludedBeforeAnyAttempt_Gives60FromTheUnexpiredBin_Leaves40()
    {
        var result = Plan(
            100,
            AllocationRuleSet.Bulk1,
            Bin(S1, 100, picking: false, batchId: ExpiredBatch, expiry: Today.AddDays(-1)),
            Bin(S2, 60, picking: false, batchId: EarlierBatch, expiry: Today));

        AssertPlan(result, 40, (S2, 60, AllocationAttempt.Attempt0));
        Assert.DoesNotContain(result.Lines, line => line.BatchId == ExpiredBatch);
    }

    [Fact]
    public void AC14_Bulk1_Attempt3_EqualTotals_PrefersHigherVelocity_GivesS2_95()
    {
        var result = Plan(
            95,
            AllocationRuleSet.Bulk1,
            Bin(S1, 100, picking: false, velocity: 5),
            Bin(S2, 100, picking: false, velocity: 9),
            Bin(P1, 10, picking: true));

        AssertPlan(result, 0, (S2, 95, AllocationAttempt.Attempt3));
    }

    [Fact]
    public void AC15_Bulk0_BatchDoesNotCover_BalanceRunsAgainOnTheNextBatch_GivesP1_40_ThenS1_30()
    {
        var result = Plan(
            70,
            AllocationRuleSet.Bulk0,
            Bin(S1, 100, picking: false, batchId: LaterBatch, expiry: Today.AddDays(40)),
            Bin(P1, 40, picking: true, batchId: EarlierBatch, expiry: Today.AddDays(10)));

        AssertPlan(result, 0,
            (P1, 40, AllocationAttempt.Attempt0),
            (S1, 30, AllocationAttempt.Attempt1));
        Assert.Equal(new[] { EarlierBatch, LaterBatch }, result.Lines.Select(line => line.BatchId).ToArray());
    }

    [Fact]
    public void AC16_RuleSet_Bulk1OnlyForBulkPickThatIsNotFrozenOrFresh()
    {
        Assert.Equal(AllocationRuleSet.Bulk1, CombineBinAllocationPlanner.SelectRuleSet(isBulkPick: true, isFrozenOrFresh: false));
        Assert.Equal(AllocationRuleSet.Bulk0, CombineBinAllocationPlanner.SelectRuleSet(isBulkPick: true, isFrozenOrFresh: true));
        Assert.Equal(AllocationRuleSet.Bulk0, CombineBinAllocationPlanner.SelectRuleSet(isBulkPick: false, isFrozenOrFresh: false));
        Assert.Equal(AllocationRuleSet.Bulk0, CombineBinAllocationPlanner.SelectRuleSet(isBulkPick: false, isFrozenOrFresh: true));

        var ambientBins = DefaultBins();
        var chilledBins = new[] { Bin(P1, 40, picking: true), Bin(S1, 100, picking: false, storageTypeId: Guid.Parse("8f6c1a52-3c1e-4f8e-9a51-2d7b0c4e9f10")) };

        Assert.False(CombineBinAllocationPlanner.IsFrozenOrFresh(ambientBins));
        Assert.True(CombineBinAllocationPlanner.IsFrozenOrFresh(chilledBins));
        Assert.Equal(
            AllocationRuleSet.Bulk1,
            CombineBinAllocationPlanner.SelectRuleSet(isBulkPick: true, CombineBinAllocationPlanner.IsFrozenOrFresh(ambientBins)));
        Assert.Equal(
            AllocationRuleSet.Bulk0,
            CombineBinAllocationPlanner.SelectRuleSet(isBulkPick: true, CombineBinAllocationPlanner.IsFrozenOrFresh(chilledBins)));
    }

    /// <summary>One bin + batch row. Defaults: velocity 1, the earlier batch, expiry today + 30 days, no storage type.</summary>
    private static CandidateBin Bin(
        long binId,
        decimal qty,
        bool picking,
        decimal velocity = 1m,
        long batchId = EarlierBatch,
        DateOnly? expiry = null,
        Guid? storageTypeId = null) =>
        new(
            RowKey: binId * 1000 + batchId,
            BinId: binId,
            BatchId: batchId,
            BatchExpiry: expiry ?? Today.AddDays(30),
            AvailableQty: qty,
            IsPickingBin: picking,
            Velocity: velocity,
            StorageTypeId: storageTypeId);

    private static CandidateBin[] DefaultBins() =>
    [
        Bin(P1, 40, picking: true),
        Bin(P2, 30, picking: true),
        Bin(S1, 100, picking: false),
        Bin(S2, 60, picking: false)
    ];

    private static PlanResult Plan(decimal requiredQty, AllocationRuleSet ruleSet, params CandidateBin[] bins) =>
        CombineBinAllocationPlanner.Plan(new PlanRequest(requiredQty, ruleSet, bins, Today));

    /// <summary>Asserts every line's BinId, Qty and Attempt in emission order, then the UnallocatedQty.</summary>
    private static void AssertPlan(
        PlanResult result,
        decimal expectedUnallocatedQty,
        params (long BinId, decimal Qty, AllocationAttempt Attempt)[] expectedLines)
    {
        // Readable diff first, then the field-by-field checks.
        Assert.Equal(
            string.Join(", ", expectedLines.Select(e => Describe(e.BinId, e.Qty, e.Attempt))),
            string.Join(", ", result.Lines.Select(l => Describe(l.BinId, l.Qty, l.Attempt))));

        Assert.Equal(expectedLines.Length, result.Lines.Count);
        for (var i = 0; i < expectedLines.Length; i++)
        {
            Assert.Equal(expectedLines[i].BinId, result.Lines[i].BinId);
            Assert.Equal(expectedLines[i].Qty, result.Lines[i].Qty);
            Assert.Equal(expectedLines[i].Attempt, result.Lines[i].Attempt);
        }

        Assert.Equal(expectedUnallocatedQty, result.UnallocatedQty);
    }

    private static string Describe(long binId, decimal qty, AllocationAttempt attempt) =>
        binId.ToString(CultureInfo.InvariantCulture) + ":" + qty.ToString("0.####", CultureInfo.InvariantCulture) + "@" + attempt;
}
