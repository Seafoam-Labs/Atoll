using Atoll.Api.Services.Packages;

namespace Atoll.Api.Tests.Packages;

public class PackageIndexSortTests
{
    // Same Enum.TryParse shape as By: numerics bind, comma-separated names OR into one value, and
    // the binder comma-joins repeated parameters, so a combination never fails to parse on its own.
    [Test]
    [Arguments("name", PackageIndexSortBy.Name)]
    [Arguments("VOTES", PackageIndexSortBy.Votes)]
    [Arguments(" name", PackageIndexSortBy.Name)]
    [Arguments("0", PackageIndexSortBy.Name)]
    [Arguments("3", PackageIndexSortBy.Version)]
    [Arguments("8", (PackageIndexSortBy)8)]
    [Arguments("votes,popularity", PackageIndexSortBy.Version)]
    [Arguments("name,version", PackageIndexSortBy.Version)]
    public async Task TryParse_SortByNamesNumericsAndFlagCombinations_SetsSortBy(string input, PackageIndexSortBy expected)
    {
        var parsed = PackageIndexSortByQuery.TryParse(input, out var result);

        await Assert.That(parsed).IsTrue();
        await Assert.That(result.SortBy).IsEqualTo(expected);
    }

    [Test]
    [Arguments("asc", PackageIndexSortOrder.Asc)]
    [Arguments("DESC", PackageIndexSortOrder.Desc)]
    [Arguments(" desc ", PackageIndexSortOrder.Desc)]
    [Arguments("0", PackageIndexSortOrder.Asc)]
    [Arguments("1", PackageIndexSortOrder.Desc)]
    [Arguments("asc,desc", PackageIndexSortOrder.Desc)]
    [Arguments("2", (PackageIndexSortOrder)2)]
    public async Task TryParse_SortOrderNamesNumericsAndFlagCombinations_SetsOrder(string input, PackageIndexSortOrder expected)
    {
        var parsed = PackageIndexSortOrderQuery.TryParse(input, out var result);

        await Assert.That(parsed).IsTrue();
        await Assert.That(result.Order).IsEqualTo(expected);
    }

    [Test]
    [Arguments(null)]
    [Arguments("")]
    [Arguments("   ")]
    [Arguments("bogus")]
    public async Task TryParse_UnparseableSortAndOrderValues_ReturnsFalse(string? input)
    {
        await Assert.That(PackageIndexSortByQuery.TryParse(input, out _)).IsFalse();
        await Assert.That(PackageIndexSortOrderQuery.TryParse(input, out _)).IsFalse();
    }
}
