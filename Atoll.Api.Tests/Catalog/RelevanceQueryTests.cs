using Atoll.Api.Services.Catalog;
using TUnit.Assertions.Enums;

namespace Atoll.Api.Tests.Catalog;

public class RelevanceQueryTests
{
    [Test]
    [Arguments(null)]
    [Arguments("")]
    [Arguments("   ")]
    public async Task Parse_EmptyOrWhitespace_IsEmpty(string? raw)
    {
        await Assert.That(RelevanceQueryParser.Parse(raw).IsEmpty).IsTrue();
    }

    [Test]
    public async Task Parse_WhitespaceAndCommaSeparators_SplitIntoSegments()
    {
        var query = RelevanceQueryParser.Parse("vim editor,gui");

        await Assert.That(Raw(query)).IsEquivalentTo(["vim", "editor", "gui"], CollectionOrdering.Matching);
    }

    [Test]
    public async Task Parse_PaddedSegments_AreTrimmedAndEmptyDropped()
    {
        var query = RelevanceQueryParser.Parse("  vim ,, editor  ");

        await Assert.That(Raw(query)).IsEquivalentTo(["vim", "editor"], CollectionOrdering.Matching);
    }

    [Test]
    public async Task Parse_CaseVariantSegments_CollapseToOneTerm()
    {
        var query = RelevanceQueryParser.Parse("Vim vim VIM");

        await Assert.That(Raw(query)).IsEquivalentTo(["Vim"], CollectionOrdering.Matching);
    }

    [Test]
    public async Task Parse_Terms_CarryRawPostingsAndDenseOrdinal()
    {
        var terms = RelevanceQueryParser.Parse("Foo bar").Terms;

        await Assert.That(terms.Length).IsEqualTo(2);
        using (Assert.Multiple())
        {
            await Assert.That(terms[0].Raw).IsEqualTo("Foo");
            await Assert.That(terms[0].Postings).IsEquivalentTo(["foo"], CollectionOrdering.Matching);
            await Assert.That(terms[0].Ordinal).IsEqualTo(0);
            await Assert.That(terms[1].Ordinal).IsEqualTo(1);
        }
    }

    [Test]
    [Arguments("vim")]
    [Arguments("i3")]
    [Arguments("3dfoo")]
    public async Task Parse_SinglePartSegment_KeepsOneLowercasedPosting(string raw)
    {
        await Assert.That(await PostingsAsync(raw)).IsEquivalentTo([raw.ToLowerInvariant()], CollectionOrdering.Matching);
    }

    [Test]
    [Arguments("the")]
    [Arguments("qt")]
    [Arguments("1337")]
    [Arguments("café")]
    public async Task Parse_UnusableSegment_KeepsRawWithNoPostings(string raw)
    {
        var term = await Assert.That(RelevanceQueryParser.Parse(raw).Terms).HasSingleItem();

        using (Assert.Multiple())
        {
            await Assert.That(term.Raw).IsEqualTo(raw);
            await Assert.That(term.Postings).IsEmpty();
        }
    }

    [Test]
    [Arguments("vim-extra", "vim-extra", "vim", "extra")]
    [Arguments("linux-zen-headers", "linux-zen-headers", "linux", "zen", "headers")]
    [Arguments("portable+pro", "portable+pro", "portable", "pro")]
    [Arguments("NeovimNightly", "neovimnightly", "neovim", "nightly")]
    [Arguments("neovim-git", "neovim-git", "neovim", "git")]
    [Arguments("XmlHttpRequest", "xmlhttprequest", "xml", "http", "request")]
    // Prose stays stop-listed, so "the" drops while the name tokens around it survive.
    [Arguments("the-git-tool", "the-git-tool", "git", "tool")]
    public async Task Parse_CompoundSegment_ResolvesWholeFormAndParts(
        string raw, params string[] expected)
    {
        await Assert.That(await PostingsAsync(raw)).IsEquivalentTo(expected, CollectionOrdering.Matching);
    }

    [Test]
    public async Task Parse_HyphenatedCompoundSegment_RemainsOneTerm()
    {
        var term = await Assert.That(RelevanceQueryParser.Parse("neovim-git").Terms).HasSingleItem();

        await Assert.That(term.Ordinal).IsEqualTo(0);
    }

    [Test]
    public async Task Parse_CaseVariantCompoundSegments_CollapseToOneTerm()
    {
        await Assert.That(Raw(RelevanceQueryParser.Parse("neovim-git Neovim-Git"))).IsEquivalentTo(["neovim-git"], CollectionOrdering.Matching);
    }

    [Test]
    public async Task Parse_SubPostings_TruncateAtPerTermCap()
    {
        var postings = await PostingsAsync("aaa-bbb-ccc-ddd-eee-fff-ggg");

        using (Assert.Multiple())
        {
            await Assert.That(postings.Length).IsEqualTo(RelevanceQueryParser.MaxPostingsPerTerm);
            await Assert.That(postings).IsEquivalentTo(["aaa-bbb-ccc-ddd-eee-fff-ggg", "aaa", "bbb", "ccc", "ddd", "eee"], CollectionOrdering.Matching);
        }
    }

    [Test]
    public async Task Parse_QueryAtMaxLength_IsAccepted()
    {
        var query = RelevanceQueryParser.Parse(new string('a', RelevanceQueryParser.MaxQueryLength));

        await Assert.That(query.IsEmpty).IsFalse();
    }

    [Test]
    public void Parse_QueryOverMaxLength_Throws()
    {
        var raw = new string('a', RelevanceQueryParser.MaxQueryLength + 1);

        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => RelevanceQueryParser.Parse(raw));
    }

    [Test]
    public async Task Parse_TermsAtMax_AreAccepted()
    {
        var query = RelevanceQueryParser.Parse("aaa bbb ccc ddd eee fff ggg hhh");

        await Assert.That(query.Terms.Length).IsEqualTo(RelevanceQueryParser.MaxTerms);
    }

    [Test]
    public void Parse_TermsOverMax_Throw()
    {
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => RelevanceQueryParser.Parse("aaa bbb ccc ddd eee fff ggg hhh iii"));
    }

    private static string[] Raw(RelevanceQuery query) => [.. query.Terms.Select(term => term.Raw)];

    private static async Task<string[]> PostingsAsync(string raw)
    {
        var term = await Assert.That(RelevanceQueryParser.Parse(raw).Terms).HasSingleItem();
        return term.Postings;
    }
}
