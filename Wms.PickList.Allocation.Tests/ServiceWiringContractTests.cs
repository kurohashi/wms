namespace Wms.PickList.Allocation.Tests;

/// <summary>
/// AC1, AC7 and AC8 concern files in Wms.PickList.Application, which cannot build in this repository
/// (its Wms.Domain / Wms.Persistence / Dit.* dependencies are not in it). These guards read the source so the
/// wiring cannot silently drift back to the greedy loop.
/// </summary>
public sealed class ServiceWiringContractTests
{
    private const string ServicePath = "Wms.PickList.Application/Services/OrderInventoryAllocationService.cs";
    private const string SettingsPath = "Wms.PickList.Application/Common/PickListSettings.cs";

    [Fact]
    public void AC1_PickListSettings_DeclaresTheAllocationSettings_NextToMaxUniqueSkus()
    {
        var source = ReadRepoFile(SettingsPath);

        Assert.Contains("public int MaxUniqueSkus { get; set; }", source, StringComparison.Ordinal);
        Assert.Contains("public string[] FrozenStorageTypeCodes { get; set; }", source, StringComparison.Ordinal);
        Assert.Contains("public string[] FreshStorageTypeCodes { get; set; }", source, StringComparison.Ordinal);
        Assert.Contains("public int FreshMinRemainingShelfLifeDays { get; set; }", source, StringComparison.Ordinal);
    }

    [Fact]
    public void AC7_AllocateAsyncAndAllocateShortfallAsync_BothDelegateToAllocateLinesAsync()
    {
        var source = ReadRepoFile(ServicePath);

        var allocate = MemberBody(source, "public async Task<AllocateOrderInventoryResult> AllocateAsync(");
        var shortfall = MemberBody(source, "public async Task<int> AllocateShortfallAsync(");

        Assert.Contains("await AllocateLinesAsync(", allocate, StringComparison.Ordinal);
        Assert.Contains("await AllocateLinesAsync(", shortfall, StringComparison.Ordinal);
    }

    [Fact]
    public void AC7_AllocateLinesAsync_CallsTheCombineBinAllocationPlanner()
    {
        var core = MemberBody(ReadRepoFile(ServicePath), "private async Task<int> AllocateLinesAsync(");

        Assert.Contains("CombineBinAllocationPlanner.Plan(", core, StringComparison.Ordinal);
    }

    [Fact]
    public void AC8_StrategyUsed_ComesFromThePlannedLine_AndNoPlainFefoAssignmentRemains()
    {
        var source = ReadRepoFile(ServicePath);
        var core = MemberBody(source, "private async Task<int> AllocateLinesAsync(");

        Assert.Contains("StrategyUsed = line.StrategyCode", core, StringComparison.Ordinal);
        Assert.DoesNotContain("nameof(PickStrategy.FEFO)", source, StringComparison.Ordinal);
    }

    private static string ReadRepoFile(string relativePath)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            var candidate = Path.Combine(directory.FullName, relativePath);
            if (File.Exists(candidate))
                return File.ReadAllText(candidate);

            directory = directory.Parent;
        }

        throw new FileNotFoundException($"Could not find {relativePath} above {AppContext.BaseDirectory}.");
    }

    /// <summary>The text from a member signature to the next member declared at class level.</summary>
    private static string MemberBody(string source, string signature)
    {
        var start = source.IndexOf(signature, StringComparison.Ordinal);
        Assert.True(start >= 0, $"Signature not found: {signature}");

        var bodyStart = start + signature.Length;
        var ends = new[] { "\n    public ", "\n    private ", "\n    internal ", "\n}" }
            .Select(marker => source.IndexOf(marker, bodyStart, StringComparison.Ordinal))
            .Where(index => index >= 0)
            .DefaultIfEmpty(source.Length)
            .Min();

        return source[start..ends];
    }
}
