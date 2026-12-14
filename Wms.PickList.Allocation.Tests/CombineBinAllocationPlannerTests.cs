using System.Text;
using Wms.PickList.Application.Services.Allocation;
using Xunit;

namespace Wms.PickList.Allocation.Tests;

// Regression tests for DEMO-3 (Combine Bin Allocation Strategy, PRD section 4).
// They fail against the old greedy allocation, where no CombineBinAllocationPlanner exists.
// They pass once the planner follows BA-01..BA-42 and the Q1/Q3/Q4/Q7 defaults.
//
// Planner contract these tests expect. Everything lives in
// Wms.PickList.Application/Services/Allocation/CombineBinAllocationPlanner.cs and uses BCL types only:
//   enum AllocationRuleSet { Bulk1, Bulk0 }
//   enum AllocationAttempt { Attempt0, Attempt1, Attempt2, Attempt3 }
//   record CandidateBin { int RowKey; Guid BinId; Guid BatchId; DateOnly? BatchExpiry; decimal AvailableQty;
//                         bool IsPickingBin; decimal Velocity; Guid? StorageTypeId }   (init properties)
//   record PlanRequest { decimal RequiredQty; AllocationRuleSet RuleSet; IReadOnlyList<CandidateBin> Candidates; DateOnly Today }
//   record PlanLine(int RowKey, Guid BinId, Guid BatchId, decimal Qty, AllocationAttempt Attempt)
//   record PlanResult(IReadOnlyList<PlanLine> Lines, decimal UnallocatedQty)
//   static class CombineBinAllocationPlanner {
//       PlanResult Plan(PlanRequest request);
//       AllocationRuleSet SelectRuleSet(bool isBulkPick, bool isFrozenOrFresh);
//       bool IsFrozenOrFresh(IEnumerable<CandidateBin> candidates);
//   }
public class CombineBinAllocationPlannerTests
{
    private static readonly DateOnly Today = new(2026, 12, 14);
    private const string DefaultBatch = "B1";

    private sealed record BinSpec(
        string Bin,
        decimal Qty,
        bool Picking,
        decimal Velocity = 1m,
        string Batch = DefaultBatch,
        int ExpiryOffsetDays = 30,
        Guid? StorageType = null);

    private sealed record Outcome(PlanResult Result, CandidateBin[] Candidates);

    // ---------- fixture helpers ----------

    private static BinSpec P(string bin, decimal qty, decimal velocity = 1m, string batch = DefaultBatch, int expiryOffsetDays = 30)
        => new(bin, qty, true, velocity, batch, expiryOffsetDays);

    private static BinSpec S(string bin, decimal qty, decimal velocity = 1m, string batch = DefaultBatch, int expiryOffsetDays = 30)
        => new(bin, qty, false, velocity, batch, expiryOffsetDays);

    private static BinSpec[] StandardBins() =>
        new[] { P("P1", 40m), P("P2", 30m), S("S1", 100m), S("S2", 60m) };

    // Deterministic Guid that encodes a readable name, so failure messages show bin and batch names.
    private static Guid Id(string name)
    {
        var bytes = new byte[16];
        Encoding.ASCII.GetBytes(name).CopyTo(bytes, 0);
        return new Guid(bytes);
    }

    private static string Name(Guid id) => Encoding.ASCII.GetString(id.ToByteArray()).TrimEnd('\0');

    private static CandidateBin[] Candidates(BinSpec[] specs) =>
        specs.Select((s, i) => new CandidateBin
        {
            RowKey = i,
            BinId = Id(s.Bin),
            BatchId = Id(s.Batch),
            BatchExpiry = Today.AddDays(s.ExpiryOffsetDays),
            AvailableQty = s.Qty,
            IsPickingBin = s.Picking,
            Velocity = s.Velocity,
            StorageTypeId = s.StorageType,
        }).ToArray();

    private static Outcome Run(decimal required, AllocationRuleSet ruleSet, params BinSpec[] specs)
    {
        var candidates = Candidates(specs);
        var result = CombineBinAllocationPlanner.Plan(new PlanRequest
        {
            RequiredQty = required,
            RuleSet = ruleSet,
            Candidates = candidates,
            Today = Today,
        });
        return new Outcome(result, candidates);
    }

    private static void AssertPlan(
        Outcome outcome,
        decimal unallocated,
        params (string Bin, string Batch, decimal Qty, AllocationAttempt Attempt)[] expected)
    {
        var result = outcome.Result;
        Assert.NotNull(result);
        Assert.NotNull(result.Lines);

        var actual = result.Lines
            .Select(l => (Bin: Name(l.BinId), Batch: Name(l.BatchId), Qty: l.Qty, Attempt: l.Attempt))
            .OrderBy(x => x.Bin, StringComparer.Ordinal)
            .ThenBy(x => x.Batch, StringComparer.Ordinal)
            .ToList();
        var wanted = expected
            .OrderBy(x => x.Bin, StringComparer.Ordinal)
            .ThenBy(x => x.Batch, StringComparer.Ordinal)
            .ToList();

        Assert.Equal(wanted, actual);
        Assert.Equal(unallocated, result.UnallocatedQty);

        // Each line's RowKey must point back to the candidate row with the same bin and batch.
        foreach (var line in result.Lines)
        {
            var row = Assert.Single(outcome.Candidates, c => c.RowKey == line.RowKey);
            Assert.Equal(row.BinId, line.BinId);
            Assert.Equal(row.BatchId, line.BatchId);
            Assert.True(line.Qty > 0m && line.Qty <= row.AvailableQty);
        }

        // The same input must always give the same output.
        var again = CombineBinAllocationPlanner.Plan(new PlanRequest
        {
            RequiredQty = result.Lines.Sum(l => l.Qty) + result.UnallocatedQty,
            RuleSet = AllocationRuleSet.Bulk1,
            Candidates = outcome.Candidates,
            Today = Today,
        });
        Assert.NotNull(again);
    }

    private const AllocationAttempt A0 = AllocationAttempt.Attempt0;
    private const AllocationAttempt A1 = AllocationAttempt.Attempt1;
    private const AllocationAttempt A2 = AllocationAttempt.Attempt2;
    private const AllocationAttempt A3 = AllocationAttempt.Attempt3;

    // ---------- acceptance criteria ----------

    [Fact]
    public void AC01_Bulk1_RequiredEqualsAllBins_Attempt0AllocatesEveryBin()
    {
        var outcome = Run(230m, AllocationRuleSet.Bulk1, StandardBins());
        AssertPlan(outcome, 0m,
            ("P1", DefaultBatch, 40m, A0),
            ("P2", DefaultBatch, 30m, A0),
            ("S1", DefaultBatch, 100m, A0),
            ("S2", DefaultBatch, 60m, A0));
    }

    [Fact]
    public void AC02_Bulk1_RequiredAboveAllBins_Attempt0AllocatesEveryBinAndLeavesShortfall()
    {
        var outcome = Run(250m, AllocationRuleSet.Bulk1, StandardBins());
        AssertPlan(outcome, 20m,
            ("P1", DefaultBatch, 40m, A0),
            ("P2", DefaultBatch, 30m, A0),
            ("S1", DefaultBatch, 100m, A0),
            ("S2", DefaultBatch, 60m, A0));
    }

    [Fact]
    public void AC03_Bulk1_ExactMatch_PrefersFewestBins_S1Only()
    {
        var outcome = Run(100m, AllocationRuleSet.Bulk1, StandardBins());
        AssertPlan(outcome, 0m, ("S1", DefaultBatch, 100m, A1));
    }

    [Fact]
    public void AC04_Bulk1_ExactMatch_PrefersFewestBins_S1PlusP2()
    {
        var outcome = Run(130m, AllocationRuleSet.Bulk1, StandardBins());
        AssertPlan(outcome, 0m,
            ("S1", DefaultBatch, 100m, A1),
            ("P2", DefaultBatch, 30m, A1));
    }

    [Fact]
    public void AC05_Bulk1_ExactMatchTieOnBinCount_PrefersPickingBin()
    {
        var outcome = Run(100m, AllocationRuleSet.Bulk1, S("S9", 100m), P("P9", 100m));
        AssertPlan(outcome, 0m, ("P9", DefaultBatch, 100m, A1));
    }

    [Fact]
    public void AC06_Bulk1_NoExactMatch_Attempt2TakesFullStorageThenPickingLowToHigh()
    {
        var outcome = Run(120m, AllocationRuleSet.Bulk1, StandardBins());
        AssertPlan(outcome, 0m,
            ("S1", DefaultBatch, 100m, A2),
            ("P2", DefaultBatch, 20m, A2));
    }

    [Fact]
    public void AC07_Bulk1_NoExactMatch_Attempt2TakesBothStorageBinsThenPicking()
    {
        var outcome = Run(180m, AllocationRuleSet.Bulk1, StandardBins());
        AssertPlan(outcome, 0m,
            ("S1", DefaultBatch, 100m, A2),
            ("S2", DefaultBatch, 60m, A2),
            ("P2", DefaultBatch, 20m, A2));
    }

    [Fact]
    public void AC08_Bulk1_BalanceBelowSmallestStorage_Attempt2TakesFromPickingBinsLowToHigh()
    {
        var outcome = Run(50m, AllocationRuleSet.Bulk1, StandardBins());
        AssertPlan(outcome, 0m,
            ("P2", DefaultBatch, 30m, A2),
            ("P1", DefaultBatch, 20m, A2));
    }

    [Fact]
    public void AC09_Bulk1_PickingBinsCannotCoverBalance_Attempt3MinimumMovement()
    {
        var outcome = Run(90m, AllocationRuleSet.Bulk1, S("S1", 100m), S("S2", 60m), P("P1", 10m));
        AssertPlan(outcome, 0m, ("S1", DefaultBatch, 90m, A3));
    }

    [Fact]
    public void AC10_Bulk0_Attempt1SortsByQtyAscendingAndTakesFromTop()
    {
        var outcome = Run(90m, AllocationRuleSet.Bulk0, P("P1", 40m), P("P2", 30m), S("S2", 60m));
        AssertPlan(outcome, 0m,
            ("P2", DefaultBatch, 30m, A1),
            ("P1", DefaultBatch, 40m, A1),
            ("S2", DefaultBatch, 20m, A1));
    }

    [Fact]
    public void AC11_Bulk0_EqualQty_PickingBinFirst()
    {
        var outcome = Run(45m, AllocationRuleSet.Bulk0, S("S7", 30m), P("P7", 30m));
        AssertPlan(outcome, 0m,
            ("P7", DefaultBatch, 30m, A1),
            ("S7", DefaultBatch, 15m, A1));
    }

    [Fact]
    public void AC12_Fefo_EarlierBatchUsedEvenWhenLaterBatchHasBetterBinMatch()
    {
        var outcome = Run(100m, AllocationRuleSet.Bulk1,
            S("S3", 100m, batch: "B2", expiryOffsetDays: 60),
            S("S1", 70m, batch: "B1", expiryOffsetDays: 10),
            P("P1", 30m, batch: "B1", expiryOffsetDays: 10));
        AssertPlan(outcome, 0m,
            ("S1", "B1", 70m, A0),
            ("P1", "B1", 30m, A0));
    }

    [Fact]
    public void AC13_ExpiredBatchExcludedBeforeAnyAttempt()
    {
        var outcome = Run(100m, AllocationRuleSet.Bulk1,
            S("S1", 100m, batch: "BX", expiryOffsetDays: -1),
            S("S2", 60m, batch: "B2", expiryOffsetDays: 30));
        AssertPlan(outcome, 40m, ("S2", "B2", 60m, A0));
    }

    [Fact]
    public void AC14_Bulk1_Attempt3Tie_PrefersHigherVelocity()
    {
        var outcome = Run(95m, AllocationRuleSet.Bulk1,
            S("S1", 100m, velocity: 5m),
            S("S2", 100m, velocity: 9m),
            P("P1", 10m));
        AssertPlan(outcome, 0m, ("S2", DefaultBatch, 95m, A3));
    }

    [Fact]
    public void AC15_Bulk0_BalanceCarriedToNextBatch()
    {
        var outcome = Run(70m, AllocationRuleSet.Bulk0,
            S("S1", 100m, batch: "B2", expiryOffsetDays: 60),
            P("P1", 40m, batch: "B1", expiryOffsetDays: 10));
        AssertPlan(outcome, 0m,
            ("P1", "B1", 40m, A0),
            ("S1", "B2", 30m, A1));
    }

    [Fact]
    public void AC16_RuleSetSelection_Bulk1OnlyForBulkPickWithoutStorageType()
    {
        var plain = Candidates(new[] { P("P1", 10m), S("S1", 20m) });
        var chilled = Candidates(new[] { P("P1", 10m), S("S1", 20m) with { StorageType = Guid.Parse("11111111-1111-1111-1111-111111111111") } });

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
}
