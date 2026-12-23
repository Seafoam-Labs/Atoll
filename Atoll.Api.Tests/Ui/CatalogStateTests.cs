using Atoll.Api.Services.Ui;

namespace Atoll.Api.Tests.Ui;

public sealed class CatalogStateTests
{
    [Test]
    [Arguments(null, null, null, CatalogSearchMode.Relevance, CatalogSort.NameAsc)]
    [Arguments("", "name", null, CatalogSearchMode.Name, CatalogSort.NameAsc)]
    [Arguments("x", null, null, CatalogSearchMode.Relevance, CatalogSort.Relevance)]
    [Arguments("x", "name", null, CatalogSearchMode.Name, CatalogSort.NameAsc)]
    [Arguments("x", null, "votes-desc", CatalogSearchMode.Relevance, CatalogSort.VotesDesc)]
    [Arguments("x", "relevance", "relevance", CatalogSearchMode.Relevance, CatalogSort.Relevance)]
    [Arguments("x", "words", "relevance", CatalogSearchMode.Words, CatalogSort.NameAsc)]
    [Arguments("", "relevance", null, CatalogSearchMode.Relevance, CatalogSort.NameAsc)]
    [Arguments("  ", null, null, CatalogSearchMode.Relevance, CatalogSort.NameAsc)]
    public async Task FromQuery_MissingModeAndSort_ResolvesDefaults(
        string? q, string? mode, string? sort, CatalogSearchMode expectedMode, CatalogSort expectedSort)
    {
        var state = CatalogState.FromQuery(q, null, mode, null, null, sort);

        using (Assert.Multiple())
        {
            await Assert.That(state.Mode).IsEqualTo(expectedMode);
            await Assert.That(state.Sort).IsEqualTo(expectedSort);
        }
    }

    [Test]
    public async Task ToQueryParameters_DefaultState_SerializesNoParameters()
    {
        var state = CatalogState.FromQuery(null, null, null, null, null, null);

        using (Assert.Multiple())
        {
            await Assert.That(state).IsEqualTo(CatalogState.Default);
            await Assert.That(state.ToQueryParameters().Values).All(v => v == null);
        }
    }

    [Test]
    public async Task ToQueryParameters_RankedQuery_OmitsModeAndSort()
    {
        var parameters = CatalogState.FromQuery("x", null, null, null, null, null).ToQueryParameters();

        using (Assert.Multiple())
        {
            var q = await Assert.That(parameters["q"]).IsTypeOf<string>();
            await Assert.That(q).IsEqualTo("x");
            await Assert.That(parameters["mode"]).IsNull();
            await Assert.That(parameters["sort"]).IsNull();
        }
    }

    [Test]
    public async Task ToQueryParameters_LegacyModeWithQuery_SerializesMode()
    {
        var state = CatalogState.FromQuery("x", null, "name", null, null, null);
        var parameters = state.ToQueryParameters();

        using (Assert.Multiple())
        {
            await Assert.That(state.Mode).IsEqualTo(CatalogSearchMode.Name);
            var mode = await Assert.That(parameters["mode"]).IsTypeOf<string>();
            await Assert.That(mode).IsEqualTo("name");
            await Assert.That(parameters["sort"]).IsNull();
        }
    }

    [Test]
    public async Task ToQueryParameters_NameSortWithQuery_SerializesSort()
    {
        var state = CatalogState.FromQuery("x", null, null, null, null, "name-asc");
        var parameters = state.ToQueryParameters();

        using (Assert.Multiple())
        {
            await Assert.That(state.Mode).IsEqualTo(CatalogSearchMode.Relevance);
            await Assert.That(parameters["mode"]).IsNull();
            var sort = await Assert.That(parameters["sort"]).IsTypeOf<string>();
            await Assert.That(sort).IsEqualTo("name-asc");
        }
    }

    [Test]
    public async Task ToQueryParameters_BlankQueryWithRelevanceMode_SerializesBare()
    {
        var state = CatalogState.FromQuery("", null, "relevance", null, null, null);
        var parameters = state.ToQueryParameters();

        using (Assert.Multiple())
        {
            await Assert.That(state.Mode).IsEqualTo(CatalogSearchMode.Relevance);
            await Assert.That(state.Sort).IsEqualTo(CatalogSort.NameAsc);
            await Assert.That(parameters.Values).All(v => v == null);
        }
    }

    [Test]
    public async Task FromQuery_RelevanceSortWithoutRankedQuery_NormalizesToNameOrder()
    {
        var legacyMode = CatalogState.FromQuery("x", null, "words", null, null, "relevance");
        var blankQuery = CatalogState.FromQuery("", null, "relevance", null, null, "relevance");
        var ranked = CatalogState.FromQuery("x", null, null, null, null, "relevance");

        using (Assert.Multiple())
        {
            await Assert.That(legacyMode.Sort).IsEqualTo(CatalogSort.NameAsc);
            await Assert.That(legacyMode.ToQueryParameters()["sort"]).IsNull();
            await Assert.That(blankQuery.Sort).IsEqualTo(CatalogSort.NameAsc);
            await Assert.That(blankQuery.ToQueryParameters()["sort"]).IsNull();
            await Assert.That(ranked.Sort).IsEqualTo(CatalogSort.Relevance);
            await Assert.That(ranked.ToQueryParameters()["sort"]).IsNull();
        }
    }

    [Test]
    public async Task ToQueryParameters_FiltersAndPage_RoundTripEachParameter()
    {
        var parameters = CatalogState.FromQuery("x", 3, "words", "seeded", "flagged", null).ToQueryParameters();

        using (Assert.Multiple())
        {
            var q = await Assert.That(parameters["q"]).IsTypeOf<string>();
            await Assert.That(q).IsEqualTo("x");
            var page = await Assert.That(parameters["page"]).IsTypeOf<int>();
            await Assert.That(page).IsEqualTo(3);
            var mode = await Assert.That(parameters["mode"]).IsTypeOf<string>();
            await Assert.That(mode).IsEqualTo("words");
            var seeded = await Assert.That(parameters["seeded"]).IsTypeOf<string>();
            await Assert.That(seeded).IsEqualTo("seeded");
            var security = await Assert.That(parameters["security"]).IsTypeOf<string>();
            await Assert.That(security).IsEqualTo("flagged");
            await Assert.That(parameters["sort"]).IsNull();
        }
    }

    [Test]
    public async Task FromQuery_PageZero_ClampsToOneAndDropsPageFromUrl()
    {
        var parameters = CatalogState.FromQuery("x", 0, null, null, null, null).ToQueryParameters();

        await Assert.That(parameters["page"]).IsNull();
    }
}
