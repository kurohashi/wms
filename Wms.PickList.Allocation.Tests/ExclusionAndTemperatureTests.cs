using static Wms.PickList.Allocation.Tests.TestData;

namespace Wms.PickList.Allocation.Tests;

/// <summary>
/// BA-01 (expired batches), BA-03 (which rule set), AC5 (FROZEN filter) and AC6 (FRESH shelf life).
/// </summary>
public sealed class ExclusionAndTemperatureTests
{
    [Fact]
    public void BA01_ExpiredBatchesAreExcludedBeforeAnyAttempt()
    {
        var plan = Plan(
            Bulk(10),
            Reserve(1, 10, expiresInDays: -1),
            Reserve(2, 10, expiresInDays: 0),
            Reserve(3, 10, expiresInDays: 5));

        // Bin 1 expired yesterday; bin 2 expires today and is still allocatable.
        Assert.Equal("2:10", Describe(plan));
    }

    [Fact]
    public void BA01_OnlyExpiredStock_AllocatesNothing()
    {
        Assert.Empty(Plan(Bulk(10), Reserve(1, 50, expiresInDays: -3)));
        Assert.Empty(Plan(Standard(10), Picking(1, 50, expiresInDays: -1)));
    }

    [Fact]
    public void BA01_ExcludeUnusable_DropsExpiredAndEmptyRows()
    {
        var usable = CombineBinAllocationPlanner.ExcludeUnusable(
            [
                Reserve(1, 10, expiresInDays: -1),
                Reserve(2, 10, expiresInDays: 0),
                Reserve(3, 0.5m),
                Reserve(4, 0),
                ReserveWithoutExpiry(5, 10)
            ],
            Today);

        Assert.Equal("2, 5", BinIds(usable));
    }

    [Theory]
    [InlineData(true, TemperatureClass.Ambient, true)]
    [InlineData(true, TemperatureClass.Frozen, false)]
    [InlineData(true, TemperatureClass.Fresh, false)]
    [InlineData(false, TemperatureClass.Ambient, false)]
    [InlineData(false, TemperatureClass.Frozen, false)]
    [InlineData(false, TemperatureClass.Fresh, false)]
    public void BA03_BulkRulesApplyOnlyToBulkPickSkusThatAreNotFrozenOrFresh(
        bool isBulkPick,
        TemperatureClass temperature,
        bool expected)
    {
        Assert.Equal(expected, CombineBinAllocationPlanner.UseBulkRules(isBulkPick, temperature));
    }

    [Fact]
    public void BA03_FrozenBulkPickSku_IsAllocatedWithTheStandardRules()
    {
        BinAllocationCandidate[] candidates =
        [
            Reserve(1, 50, expiresInDays: 1, storageType: "FROZEN"),
            Picking(2, 10, expiresInDays: 30, storageType: "FROZEN")
        ];
        var temperature = CombineBinAllocationPlanner.ClassifyTemperature(candidates, Options);
        var request = new BinAllocationRequest(
            SkuId,
            10,
            CombineBinAllocationPlanner.UseBulkRules(isBulkPick: true, temperature),
            temperature);

        var plan = CombineBinAllocationPlanner.Plan(request, candidates, Options, Today);

        Assert.Equal(TemperatureClass.Frozen, temperature);
        Assert.Equal("2:10", Describe(plan));
        Assert.All(plan, l => Assert.Null(l.BulkAttempt));
        Assert.All(plan, l => Assert.Equal("FEFO_FROZEN_STD", l.StrategyCode));
    }

    [Fact]
    public void AC5_Frozen_KeepsOnlyFrozenStorageTypes_CaseInsensitive()
    {
        var kept = CombineBinAllocationPlanner.ApplyTemperatureFilter(
            [
                Reserve(1, 10, storageType: "FROZEN"),
                Reserve(2, 10, storageType: "frozen"),
                Reserve(3, 50),
                Reserve(4, 50, storageType: "CHILLED"),
                Reserve(5, 10, storageType: "Freezer")
            ],
            Standard(10, TemperatureClass.Frozen),
            Options,
            Today);

        Assert.Equal("1, 2, 5", BinIds(kept));
    }

    [Fact]
    public void AC5_Frozen_HasNoFallback_WhenNoFrozenBinHasStock()
    {
        var request = Standard(10, TemperatureClass.Frozen);

        var kept = CombineBinAllocationPlanner.ApplyTemperatureFilter(
            [Reserve(1, 50), Picking(2, 50, storageType: "CHILLED")], request, Options, Today);
        var plan = Plan(request, Reserve(1, 50), Picking(2, 50, storageType: "CHILLED"));

        Assert.Empty(kept);
        Assert.Empty(plan);
    }

    [Fact]
    public void AC5_Frozen_AllocatesFromFrozenBinsOnly()
    {
        var plan = Plan(
            Standard(15, TemperatureClass.Frozen),
            Picking(9, 100),
            Reserve(1, 10, storageType: "FROZEN"),
            Reserve(2, 10, storageType: "FROZEN"));

        Assert.Equal("1:10, 2:5", Describe(plan));
        Assert.All(plan, l => Assert.Equal("FEFO_FROZEN_STD", l.StrategyCode));
    }

    [Fact]
    public void AC6_Fresh_DropsBatchesExpiringBeforeTodayPlusMinShelfLife()
    {
        var kept = CombineBinAllocationPlanner.ApplyTemperatureFilter(
            [
                Reserve(1, 10, expiresInDays: 0, storageType: "FRESH"),
                Reserve(2, 10, expiresInDays: 1, storageType: "FRESH"),
                Reserve(3, 10, expiresInDays: 2, storageType: "FRESH"),
                Reserve(4, 10, expiresInDays: 5, storageType: "chilled"),
                new BinAllocationCandidate(5, 5, "FRESH", false, null, 10),
                Reserve(6, 10, expiresInDays: 10)
            ],
            Standard(10, TemperatureClass.Fresh),
            Options,
            Today);

        // today + 2 days = 2026-12-16: bins 1 and 2 expire earlier; bin 3 expires on that day and is kept.
        // Bin 6 is not a fresh storage type.
        Assert.Equal("3, 4, 5", BinIds(kept));
    }

    [Fact]
    public void AC6_Fresh_UsesTheConfiguredShelfLife()
    {
        var options = Options with { FreshMinRemainingShelfLifeDays = 0 };

        var kept = CombineBinAllocationPlanner.ApplyTemperatureFilter(
            [Reserve(1, 10, expiresInDays: 0, storageType: "FRESH"), Reserve(2, 10, expiresInDays: 1, storageType: "FRESH")],
            Standard(10, TemperatureClass.Fresh),
            options,
            Today);

        Assert.Equal("1, 2", BinIds(kept));
    }

    [Fact]
    public void AC6_Fresh_PlanAllocatesOnlyBatchesWithEnoughShelfLife()
    {
        var plan = Plan(
            Standard(10, TemperatureClass.Fresh),
            Picking(1, 10, expiresInDays: 1, storageType: "CHILLER"),
            Picking(2, 10, expiresInDays: 3, storageType: "CHILLER"));

        Assert.Equal("2:10", Describe(plan));
        Assert.All(plan, l => Assert.Equal("FEFO_FRESH_STD", l.StrategyCode));
    }

    [Fact]
    public void Ambient_HasNoTemperatureFilter()
    {
        var kept = CombineBinAllocationPlanner.ApplyTemperatureFilter(
            [Reserve(1, 10), Reserve(2, 10, storageType: "FROZEN")],
            Standard(10),
            Options,
            Today);

        Assert.Equal("1, 2", BinIds(kept));
    }

    [Fact]
    public void ClassifyTemperature_FrozenBeatsFresh_FreshBeatsAmbient()
    {
        Assert.Equal(
            TemperatureClass.Frozen,
            CombineBinAllocationPlanner.ClassifyTemperature(
                [Reserve(1, 1, storageType: "CHILLED"), Reserve(2, 1, storageType: "freezer")], Options));
        Assert.Equal(
            TemperatureClass.Fresh,
            CombineBinAllocationPlanner.ClassifyTemperature(
                [Reserve(1, 1), Reserve(2, 1, storageType: " Chiller ")], Options));
        Assert.Equal(
            TemperatureClass.Ambient,
            CombineBinAllocationPlanner.ClassifyTemperature(
                [Reserve(1, 1), Reserve(2, 1, storageType: "AMBIENT")], Options));
    }
}
