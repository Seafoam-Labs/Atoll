using Atoll.Api.Services.Catalog;
using Atoll.Api.Services.Catalog.Indexing;
using Microsoft.Extensions.Options;
using TUnit.Assertions.Enums;

namespace Atoll.Api.Tests.Catalog;

public class PackageSearchRelevanceTests
{
    [Test]
    public async Task Rank_SingleTerm_OrdersByTheTierLadder()
    {
        var snapshot = Index(
            Pkg("vim"),
            Pkg("editor-x", provides: ["vim"]),
            Pkg("vim-extra"),
            Pkg("foo-vim-bar"),
            Pkg("foo-vimtool"),
            Pkg("editor-plus", description: "vim editor"));

        var hits = PackageSearchEngine.Rank(snapshot, "vim");

        await Assert.That(Names(hits)).IsEquivalentTo(["vim", "editor-x", "vim-extra", "foo-vim-bar", "foo-vimtool", "editor-plus"], CollectionOrdering.Matching);
        await Assert.That([.. hits.Select(hit => hit.Tier)]).IsEquivalentTo([
                SearchTier.ExactName, SearchTier.ExactProvides, SearchTier.NamePrefix, SearchTier.NameToken,
                SearchTier.NameTokenPrefix, SearchTier.WordPosting
            ], CollectionOrdering.Matching);
    }

    [Test]
    public async Task Rank_BareInfixNames_AreNotCandidates()
    {
        // A substring that is neither a name prefix nor a cleaned name token resolves nothing: the
        // infix tier was dropped when retrieval moved onto the index structures.
        var snapshot = Index(Pkg("neovim-git"), Pkg("crust-git"), Pkg("vim"), Pkg("rust"));

        using (Assert.Multiple())
        {
            await Assert.That(Names(PackageSearchEngine.Rank(snapshot, "vim"))).IsEquivalentTo(["vim"], CollectionOrdering.Matching);
            await Assert.That(Names(PackageSearchEngine.Rank(snapshot, "rust"))).IsEquivalentTo(["rust"], CollectionOrdering.Matching);
        }
    }

    [Test]
    public async Task Rank_CaseVariantsOfAName_ResolveAsExact()
    {
        // Case variants compare equal in the sorted-name order, so the exact run has to be walked in
        // full rather than stopped at the binary search's landing slot.
        var snapshot = Index(Pkg("Vim"), Pkg("vim"), Pkg("VIM"));

        var hits = PackageSearchEngine.Rank(snapshot, "vim");

        await Assert.That(Names(hits)).IsEquivalentTo(["VIM", "Vim", "vim"], CollectionOrdering.Matching);
        await Assert.That(hits).All(hit => hit.Tier == SearchTier.ExactName);
    }

    [Test]
    public async Task Rank_NameMatching_FoldsOnlyByOrdinalIgnoreCase()
    {
        // OrdinalIgnoreCase folds a dotted i to I but keeps dotless ı and dotted İ apart. The sorted
        // run is located with the same comparison the walk re-tests, so the index cannot widen or
        // narrow the served set relative to the predicate it replaced.
        var snapshot = Index(Pkg("İstanbul-theme"), Pkg("istanbul-theme"), Pkg("ıspanak-theme"));

        using (Assert.Multiple())
        {
            await Assert.That(Names(PackageSearchEngine.Rank(snapshot, "istanbul"))).IsEquivalentTo(["istanbul-theme"], CollectionOrdering.Matching);
            await Assert.That(Names(PackageSearchEngine.Rank(snapshot, "I"))).IsEquivalentTo(["istanbul-theme"], CollectionOrdering.Matching);
            await Assert.That(Names(PackageSearchEngine.Rank(snapshot, "ıspanak"))).IsEquivalentTo(["ıspanak-theme"], CollectionOrdering.Matching);
        }
    }

    [Test]
    public async Task Rank_MultiTerm_OrdersFullCoverageAbovePartialThenByName()
    {
        var snapshot = Index(
            Pkg("vim-editor"),
            Pkg("vim-only"),
            Pkg("editor-only"));

        var hits = PackageSearchEngine.Rank(snapshot, "vim editor");

        await Assert.That(Names(hits)).IsEquivalentTo(["vim-editor", "editor-only", "vim-only"], CollectionOrdering.Matching);
        using (Assert.Multiple())
        {
            await Assert.That(hits[0].MatchedTermCount).IsEqualTo(2);
            await Assert.That(hits[1].MatchedTermCount).IsEqualTo(1);
            await Assert.That(hits[2].MatchedTermCount).IsEqualTo(1);
        }
    }

    [Test]
    [Arguments("neovim-git")]
    [Arguments("yay-git")]
    [Arguments("paru-git")]
    [Arguments("visual-studio-code-bin")]
    public async Task Rank_ExactCompoundName_RanksFirstAndStaysOneTerm(string name)
    {
        // The segment resolves through its parts too, so the wider family becomes a candidate; the
        // exact name still wins on the raw-segment tier, and coverage stays one bit because the
        // compound is one term rather than two.
        var snapshot = Index(
            Pkg("neovim-git", votes: 263), Pkg("neovim-gitsigns"), Pkg("neovim-gitsigns-git"),
            Pkg("yay", votes: 900), Pkg("yay-git", votes: 12),
            Pkg("paru", votes: 300), Pkg("paru-git", votes: 40),
            Pkg("visual-studio-code-bin", votes: 800), Pkg("code-marketplace", votes: 60));

        var hits = PackageSearchEngine.Rank(snapshot, name);

        using (Assert.Multiple())
        {
            await Assert.That(hits[0].Package.Name).IsEqualTo(name);
            await Assert.That(hits[0].Tier).IsEqualTo(SearchTier.ExactName);
            await Assert.That(hits[0].MatchedTermCount).IsEqualTo(1);
        }
    }

    [Test]
    public async Task Rank_CompoundNameAbsent_ReachesItsTokenFamily()
    {
        var snapshot = Index(
            Pkg("arc-gtk-theme", votes: 100), Pkg("arc-gtk-theme-git", votes: 5), Pkg("gtk-theme-numix"));

        var hits = PackageSearchEngine.Rank(snapshot, "gtk-theme-arc");

        await Assert.That(Names(hits)).IsEquivalentTo(["arc-gtk-theme", "arc-gtk-theme-git", "gtk-theme-numix"], CollectionOrdering.Matching);
        await Assert.That(hits).All(hit => hit.Tier == SearchTier.NameToken);
    }

    [Test]
    public async Task Rank_CompoundNamePrefix_BeatsTheTokenFamily()
    {
        // "linux-zen-headers-bin" is a name-prefix hit on the raw segment, so it outranks the
        // token-only matches the parts bring in.
        var snapshot = Index(
            Pkg("linux-zen-git-headers", votes: 30),
            Pkg("linux-zen-headers-bin", votes: 10),
            Pkg("linux-headers", votes: 5));

        var hits = PackageSearchEngine.Rank(snapshot, "linux-zen-headers");

        await Assert.That(Names(hits)).IsEquivalentTo(["linux-zen-headers-bin", "linux-zen-git-headers", "linux-headers"], CollectionOrdering.Matching);
    }

    [Test]
    public async Task Rank_Provides_ReadsTheRawSegmentVerbatim()
    {
        var snapshot = Index(Pkg("libegl-provider", provides: ["libEGL.so"]));

        var hit = await Assert.That(PackageSearchEngine.Rank(snapshot, "libEGL.so")).HasSingleItem();

        await Assert.That(hit.Tier).IsEqualTo(SearchTier.ExactProvides);
    }

    [Test]
    public async Task Rank_SameTier_OrdersByVotesDescendingThenNameAscending()
    {
        var snapshot = Index(
            Pkg("aaa-tool", votes: 5),
            Pkg("bbb-tool", votes: 5),
            Pkg("ccc-tool", votes: 50));

        var hits = PackageSearchEngine.Rank(snapshot, "tool");

        await Assert.That(Names(hits)).IsEquivalentTo(["ccc-tool", "aaa-tool", "bbb-tool"], CollectionOrdering.Matching);
    }

    [Test]
    public async Task Rank_NameMatch_IsCaseInsensitive()
    {
        var snapshot = Index(Pkg("shelly-bin"));

        var hits = PackageSearchEngine.Rank(snapshot, "SHELLY");

        await Assert.That(Names(hits)).IsEquivalentTo(["shelly-bin"], CollectionOrdering.Matching);
        var caseInsensitiveHit = await Assert.That(hits).HasSingleItem();
        await Assert.That(caseInsensitiveHit.Tier).IsEqualTo(SearchTier.NamePrefix);
    }

    [Test]
    public async Task Rank_ProvidesMatch_IsCaseSensitive()
    {
        var snapshot = Index(Pkg("provider", provides: ["SHELLY"]));

        await Assert.That(Names(PackageSearchEngine.Rank(snapshot, "SHELLY"))).IsEquivalentTo(["provider"], CollectionOrdering.Matching);
        await Assert.That(PackageSearchEngine.Rank(snapshot, "shelly")).IsEmpty();
    }

    [Test]
    public async Task Rank_ProvidesSelfNameFallback_ExactNameWins()
    {
        // A package with no provides gets a self-name provides entry; P0 must still win over P1.
        var snapshot = Index(Pkg("vim"));

        var hit = await Assert.That(PackageSearchEngine.Rank(snapshot, "vim")).HasSingleItem();

        await Assert.That(hit.Tier).IsEqualTo(SearchTier.ExactName);
    }

    [Test]
    public async Task Rank_NoMatch_ReturnsEmpty()
    {
        var snapshot = Index(Pkg("vim"), Pkg("neovim-git"));

        await Assert.That(PackageSearchEngine.Rank(snapshot, "brwose")).IsEmpty();
    }

    [Test]
    public async Task Rank_WhitespaceQuery_ReturnsEmpty()
    {
        var snapshot = Index(Pkg("vim"));

        await Assert.That(PackageSearchEngine.Rank(snapshot, "   ")).IsEmpty();
    }

    [Test]
    public async Task FindByRelevance_DefaultCap_CapsAtFifty()
    {
        // 60 name-prefix matches, identical tier/coverage/votes: the total order ends on ordinal name.
        var results = CreateService(Enumerable.Range(0, 60).Select(i => Pkg($"pkg-{i:00}")).ToArray())
            .FindByRelevance("pkg");

        using (Assert.Multiple())
        {
            await Assert.That(results.Length).IsEqualTo(50);
            await Assert.That(results[0].Name).IsEqualTo("pkg-00");
            await Assert.That(results[^1].Name).IsEqualTo("pkg-49");
        }
    }

    [Test]
    public async Task FindByRelevance_ConfiguredCap_CapsAtTheConfiguredLimit()
    {
        var results = CreateService(
                [.. Enumerable.Range(0, 60).Select(i => Pkg($"pkg-{i:00}"))],
                maxRankedResults: 20)
            .FindByRelevance("pkg");

        using (Assert.Multiple())
        {
            await Assert.That(results.Length).IsEqualTo(20);
            await Assert.That(results[0].Name).IsEqualTo("pkg-00");
            await Assert.That(results[^1].Name).IsEqualTo("pkg-19");
        }
    }

    private static PackageSearchService CreateService(AurPackageMetadata[] packages, int maxRankedResults = 50)
    {
        var store = new PackageIndexStore();
        store.Replace(Index(packages));

        return new PackageSearchService(
            new PackageSearchEngine(store),
            Options.Create(new AtollOptions { Search = new SearchOptions { MaxRankedResults = maxRankedResults } }));
    }

    private static SearchIndexData Index(params AurPackageMetadata[] packages) =>
        PackageIndexBuilder.BuildFromPackages(packages);

    private static AurPackageMetadata Pkg(
        string name, long votes = 0, string[]? provides = null, string description = "") =>
        new(0, name, 0, name, "1.0-1", description, null, votes, 0, null, null, null, 0, 0, "",
            [], [], [], [], provides ?? [], [], [], []);

    private static string[] Names(PackageSearchHit[] hits) => [.. hits.Select(hit => hit.Package.Name)];
}
