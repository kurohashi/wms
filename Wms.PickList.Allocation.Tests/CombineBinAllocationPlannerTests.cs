using System.Globalization;
using Wms.PickList.Application.Services.Allocation;

namespace Wms.PickList.Allocation.Tests;

/// <summary>
/// DEMO-3 acceptance tests for the Combine Bin Allocation engine. One [Fact] per ticket AC (AC01_ to AC16_).
/// Unless an AC says otherwise: one SKU, one unexpired batch, equal velocity, Bulk = 1,
/// bins P1 40, P2 30, S1 100, S2 60 (P = picking bin, S = storage bin).
/// </summary>
public class CombineBinAllocationPlannerTests
{
    public class BulkAttemptOrder
    {
        [Fact]
        public void AC01_Required230_AllocatesAllFourBinsInFull_Attempt0()
        {
            var result = TestData.Plan(230, AllocationRuleSet.Bulk, TestData.DefaultBins());

            TestData.AssertUnordered(result, 0,
                (TestData.P1, 40, 0), (TestData.P2, 30, 0), (TestData.S1, 100, 0), (TestData.S2, 60, 0));
        }

        [Fact]
        public void AC02_Required250_AllocatesAllFourBinsInFull_Leaves20Unallocated()
        {
            var result = TestData.Plan(250, AllocationRuleSet.Bulk, TestData.DefaultBins());

            TestData.AssertUnordered(result, 20,
                (TestData.P1, 40, 0), (TestData.P2, 30, 0), (TestData.S1, 100, 0), (TestData.S2, 60, 0));
        }

        [Fact]
        public void AC12_EarlierBatchInBinsOf70And30_CoversRequired100_LaterBatchOf100IsUntouched()
        {
            var earlier = TestData.Today.AddDays(10);
            var later = TestData.Today.AddDays(40);

            var result = TestData.Plan(
                100,
                AllocationRuleSet.Bulk,
                TestData.Bin(TestData.S1, 70, picking: false, batchId: TestData.EarlierBatch, expiry: earlier),
                TestData.Bin(TestData.P1, 30, picking: true, batchId: TestData.EarlierBatch, expiry: earlier),
                TestData.Bin(TestData.S2, 100, picking: false, batchId: TestData.LaterBatch, expiry: later));

            TestData.AssertUnordered(result, 0,
                (TestData.S1, 70, 0), (TestData.P1, 30, 0));
            Assert.All(result.Lines, l => Assert.Equal(TestData.EarlierBatch, l.BatchId));
        }
    }

    public class BulkAttemptSelection
    {
        [Fact]
        public void AC03_Required100_GivesS1_100_NotP1PlusS2()
        {
            var result = TestData.Plan(100, AllocationRuleSet.Bulk, TestData.DefaultBins());

            TestData.AssertUnordered(result, 0, (TestData.S1, 100, 1));
        }

        [Fact]
        public void AC04_Required130_GivesS1_100_PlusP2_30_NotP1PlusP2PlusS2()
        {
            var result = TestData.Plan(130, AllocationRuleSet.Bulk, TestData.DefaultBins());

            TestData.AssertUnordered(result, 0, (TestData.S1, 100, 1), (TestData.P2, 30, 1));
        }

        [Fact]
        public void AC05_BinsP9_100_AndS9_100_Required100_GivesThePickingBinP9()
        {
            var result = TestData.Plan(
                100,
                AllocationRuleSet.Bulk,
                TestData.Bin(TestData.P9, 100, picking: true),
                TestData.Bin(TestData.S9, 100, picking: false));

            TestData.AssertUnordered(result, 0, (TestData.P9, 100, 1));
        }

        [Fact]
        public void AC06_Required120_GivesS1_100_ThenP2_20_Attempt2()
        {
            var result = TestData.Plan(120, AllocationRuleSet.Bulk, TestData.DefaultBins());

            TestData.AssertOrdered(result, 0, (TestData.S1, 100, 2), (TestData.P2, 20, 2));
        }

        [Fact]
        public void AC07_Required180_GivesS1_100_S2_60_ThenP2_20_Attempt2()
        {
            var result = TestData.Plan(180, AllocationRuleSet.Bulk, TestData.DefaultBins());

            TestData.AssertOrdered(result, 0,
                (TestData.S1, 100, 2), (TestData.S2, 60, 2), (TestData.P2, 20, 2));
        }

        [Fact]
        public void AC08_Required50_GivesP2_30_ThenP1_20_Attempt2()
        {
            var result = TestData.Plan(50, AllocationRuleSet.Bulk, TestData.DefaultBins());

            TestData.AssertOrdered(result, 0, (TestData.P2, 30, 2), (TestData.P1, 20, 2));
        }

        [Fact]
        public void AC09_Required90_ReachesAttempt3_AllocatesS1_90()
        {
            var result = TestData.Plan(
                90,
                AllocationRuleSet.Bulk,
                TestData.Bin(TestData.S1, 100, picking: false),
                TestData.Bin(TestData.S2, 60, picking: false),
                TestData.Bin(TestData.P1, 10, picking: true));

            TestData.AssertUnordered(result, 0, (TestData.S1, 90, 3));
        }

        [Fact]
        public void AC14_Attempt3Tie_PrefersHigherVelocity_GivesS2_95()
        {
            var result = TestData.Plan(
                95,
                AllocationRuleSet.Bulk,
                TestData.Bin(TestData.S1, 100, picking: false, velocity: 5),
                TestData.Bin(TestData.S2, 100, picking: false, velocity: 9),
                TestData.Bin(TestData.P1, 10, picking: true));

            TestData.AssertUnordered(result, 0, (TestData.S2, 95, 3));
        }
    }

    public class StandardRules
    {
        [Fact]
        public void AC10_Bulk0_Required90_GivesP2_30_P1_40_ThenS2_20()
        {
            var result = TestData.Plan(
                90,
                AllocationRuleSet.Standard,
                TestData.Bin(TestData.P1, 40, picking: true),
                TestData.Bin(TestData.P2, 30, picking: true),
                TestData.Bin(TestData.S2, 60, picking: false));

            TestData.AssertOrdered(result, 0,
                (TestData.P2, 30, 1), (TestData.P1, 40, 1), (TestData.S2, 20, 1));
        }

        [Fact]
        public void AC11_Bulk0_BinsP7_30_AndS7_30_Required45_GivesP7_30_ThenS7_15()
        {
            var result = TestData.Plan(
                45,
                AllocationRuleSet.Standard,
                TestData.Bin(TestData.P7, 30, picking: true),
                TestData.Bin(TestData.S7, 30, picking: false));

            TestData.AssertOrdered(result, 0, (TestData.P7, 30, 1), (TestData.S7, 15, 1));
        }

        [Fact]
        public void AC15_Bulk0_EarlierBatchP1_40_First_ThenS1_30_FromTheLaterBatch()
        {
            var result = TestData.Plan(
                70,
                AllocationRuleSet.Standard,
                TestData.Bin(TestData.P1, 40, picking: true, batchId: TestData.EarlierBatch, expiry: TestData.Today.AddDays(10)),
                TestData.Bin(TestData.S1, 100, picking: false, batchId: TestData.LaterBatch, expiry: TestData.Today.AddDays(40)));

            TestData.AssertOrdered(result, 0, (TestData.P1, 40, 0), (TestData.S1, 30, 1));
            Assert.Equal(
                $"{TestData.EarlierBatch}, {TestData.LaterBatch}",
                string.Join(", ", result.Lines.Select(l => l.BatchId)));
        }
    }

    public class ExclusionAndTemperature
    {
        [Fact]
        public void AC13_ExpiredBinOf100_IsExcluded_Gives60FromTheUnexpiredBin_Leaves40()
        {
            var result = TestData.Plan(
                100,
                AllocationRuleSet.Bulk,
                TestData.Bin(TestData.S1, 100, picking: false, batchId: TestData.ExpiredBatch, expiry: TestData.Today.AddDays(-1)),
                TestData.Bin(TestData.S2, 60, picking: false, batchId: TestData.EarlierBatch));

            TestData.AssertUnordered(result, 40, (TestData.S2, 60, 0));
        }

        [Fact]
        public void AC16_SelectRuleSet_Bulk1OnlyForBulkPickWithoutStorageType()
        {
            Assert.Equal(AllocationRuleSet.Bulk, CombineBinAllocationPlanner.SelectRuleSet(isBulkPick: true, isTemperatureControlled: false));
            Assert.Equal(AllocationRuleSet.Standard, CombineBinAllocationPlanner.SelectRuleSet(isBulkPick: true, isTemperatureControlled: true));
            Assert.Equal(AllocationRuleSet.Standard, CombineBinAllocationPlanner.SelectRuleSet(isBulkPick: false, isTemperatureControlled: false));
            Assert.Equal(AllocationRuleSet.Standard, CombineBinAllocationPlanner.SelectRuleSet(isBulkPick: false, isTemperatureControlled: true));
        }

        [Fact]
        public void BatchExpiringToday_IsStillAllocatable()
        {
            var result = TestData.Plan(
                10,
                AllocationRuleSet.Bulk,
                TestData.Bin(TestData.S1, 10, picking: false, expiry: TestData.Today));

            TestData.AssertUnordered(result, 0, (TestData.S1, 10, 0));
        }

        [Fact]
        public void OnlyExpiredOrEmptyStock_AllocatesNothing()
        {
            var result = TestData.Plan(
                50,
                AllocationRuleSet.Standard,
                TestData.Bin(TestData.S1, 100, picking: false, expiry: TestData.Today.AddDays(-3)),
                TestData.Bin(TestData.P1, 0, picking: true));

            Assert.Empty(result.Lines);
            Assert.Equal(50m, result.UnallocatedQty);
        }
    }

    public class StrategyCodeAndDeterminism
    {
        private static readonly decimal[] RequiredQuantities = [50, 100, 120, 130, 180, 230, 250];

        [Fact]
        public void Plan_IsDeterministic_UnderTenSeededShufflesOfTheDefaultLayout()
        {
            var random = new Random(42);

            foreach (var required in RequiredQuantities)
            {
                var expected = TestData.Plan(required, AllocationRuleSet.Bulk, TestData.DefaultBins()).Lines;

                for (var shuffle = 0; shuffle < 10; shuffle++)
                {
                    var bins = TestData.DefaultBins();
                    random.Shuffle(bins);

                    var actual = TestData.Plan(required, AllocationRuleSet.Bulk, bins).Lines;

                    Assert.True(expected.SequenceEqual(actual), $"Shuffle {shuffle} changed the plan for required {required}.");
                }
            }
        }

        [Fact]
        public void Plan_ConservesQty_ForRequired1To260_OnTheDefaultLayout()
        {
            foreach (var ruleSet in new[] { AllocationRuleSet.Bulk, AllocationRuleSet.Standard })
            {
                for (var required = 1; required <= 260; required++)
                {
                    var result = TestData.Plan(required, ruleSet, TestData.DefaultBins());

                    Assert.Equal((decimal)required, result.Lines.Sum(l => l.Qty) + result.UnallocatedQty);
                    Assert.All(result.Lines, l => Assert.True(l.Qty > 0m));
                }
            }
        }

        [Fact]
        public void Plan_ZeroOrNegativeRequired_ReturnsNoLinesAndNothingUnallocated()
        {
            Assert.Empty(TestData.Plan(0, AllocationRuleSet.Bulk, TestData.DefaultBins()).Lines);
            Assert.Equal(0m, TestData.Plan(-5, AllocationRuleSet.Bulk, TestData.DefaultBins()).UnallocatedQty);
        }

        [Fact]
        public void Plan_WithoutCandidates_LeavesTheWholeQtyUnallocated()
        {
            var result = TestData.Plan(40, AllocationRuleSet.Bulk);

            Assert.Empty(result.Lines);
            Assert.Equal(40m, result.UnallocatedQty);
        }

        [Fact]
        public void Plan_RejectsANullRequest()
        {
            Assert.Throws<ArgumentNullException>(() => CombineBinAllocationPlanner.Plan(null!));
        }
    }

    public class ServiceWiring
    {
        private const string ServicePath = "Wms.PickList.Application/Services/OrderInventoryAllocationService.cs";

        [Fact]
        public void BothServiceMethods_RouteThroughPlanItemAllocation_IntoTheEngine()
        {
            var source = ReadRepoFile(ServicePath);

            Assert.Contains("CombineBinAllocationPlanner.Plan(", source, StringComparison.Ordinal);
            Assert.Contains("CombineBinAllocationPlanner.SelectRuleSet(", source, StringComparison.Ordinal);

            var planItemAllocationCount = CountOccurrences(source, "PlanItemAllocation(");
            Assert.True(planItemAllocationCount >= 3, $"PlanItemAllocation( appears {planItemAllocationCount} times; expected 1 definition and 2 calls.");

            Assert.Contains("PlanItemAllocation(", MemberBody(source, "public async Task<AllocateOrderInventoryResult> AllocateAsync("), StringComparison.Ordinal);
            Assert.Contains("PlanItemAllocation(", MemberBody(source, "public async Task<int> AllocateShortfallAsync("), StringComparison.Ordinal);
        }

        private static int CountOccurrences(string source, string token)
        {
            var count = 0;
            var index = source.IndexOf(token, StringComparison.Ordinal);
            while (index >= 0)
            {
                count++;
                index = source.IndexOf(token, index + token.Length, StringComparison.Ordinal);
            }

            return count;
        }

        private static string ReadRepoFile(string relativePath)
        {
            var directory = new DirectoryInfo(AppContext.BaseDirectory);
            while (directory is not null)
            {
                if (Directory.Exists(Path.Combine(directory.FullName, "Wms.PickList.Application")))
                    return File.ReadAllText(Path.Combine(directory.FullName, relativePath));

                directory = directory.Parent;
            }

            throw new DirectoryNotFoundException($"No Wms.PickList.Application folder above {AppContext.BaseDirectory}.");
        }

        private static string MemberBody(string source, string signature)
        {
            var start = source.IndexOf(signature, StringComparison.Ordinal);
            Assert.True(start >= 0, $"Signature not found: {signature}");

            var bodyStart = start + signature.Length;
            var end = new[] { "\n    public ", "\n    private ", "\n}" }
                .Select(marker => source.IndexOf(marker, bodyStart, StringComparison.Ordinal))
                .Where(index => index >= 0)
                .DefaultIfEmpty(source.Length)
                .Min();

            return source[start..end];
        }
    }

    private static class TestData
    {
        public static readonly DateOnly Today = new(2026, 12, 14);

        public const long P1 = 1;
        public const long P2 = 2;
        public const long P7 = 7;
        public const long P9 = 9;
        public const long S1 = 11;
        public const long S2 = 12;
        public const long S7 = 17;
        public const long S9 = 19;

        public const long ExpiredBatch = 50;
        public const long EarlierBatch = 100;
        public const long LaterBatch = 200;

        /// <summary>One bin + batch row. Defaults: velocity 1, batch 100, expiry today + 30 days.</summary>
        public static CandidateBin Bin(
            long binId,
            decimal qty,
            bool picking,
            decimal velocity = 1,
            long batchId = EarlierBatch,
            DateOnly? expiry = null) =>
            new(binId * 1000 + batchId, binId, batchId, expiry ?? Today.AddDays(30), qty, picking, velocity);

        public static CandidateBin[] DefaultBins() =>
        [
            Bin(P1, 40, picking: true),
            Bin(P2, 30, picking: true),
            Bin(S1, 100, picking: false),
            Bin(S2, 60, picking: false)
        ];

        public static PlanResult Plan(decimal required, AllocationRuleSet ruleSet, params CandidateBin[] bins) =>
            CombineBinAllocationPlanner.Plan(new PlanRequest(required, ruleSet, bins, Today));

        /// <summary>Asserts the exact (BinId, Qty, Attempt) lines in emission order, and UnallocatedQty.</summary>
        public static void AssertOrdered(
            PlanResult result,
            decimal unallocatedQty,
            params (long BinId, decimal Qty, int Attempt)[] expected) =>
            AssertLines(result, unallocatedQty, ordered: true, expected);

        /// <summary>Asserts the exact multiset of (BinId, Qty, Attempt) lines, and UnallocatedQty.</summary>
        public static void AssertUnordered(
            PlanResult result,
            decimal unallocatedQty,
            params (long BinId, decimal Qty, int Attempt)[] expected) =>
            AssertLines(result, unallocatedQty, ordered: false, expected);

        private static void AssertLines(
            PlanResult result,
            decimal unallocatedQty,
            bool ordered,
            (long BinId, decimal Qty, int Attempt)[] expected)
        {
            var actualLines = result.Lines.Select(l => Format(l.BinId, l.Qty, l.Attempt)).ToList();
            var expectedLines = expected.Select(e => Format(e.BinId, e.Qty, e.Attempt)).ToList();

            if (!ordered)
            {
                actualLines.Sort(StringComparer.Ordinal);
                expectedLines.Sort(StringComparer.Ordinal);
            }

            Assert.Equal(string.Join(", ", expectedLines), string.Join(", ", actualLines));
            Assert.Equal(unallocatedQty, result.UnallocatedQty);
        }

        private static string Format(long binId, decimal qty, int attempt) =>
            binId.ToString(CultureInfo.InvariantCulture) + ":" + qty.ToString("0.####", CultureInfo.InvariantCulture)
            + "@A" + attempt.ToString(CultureInfo.InvariantCulture);
    }
}
