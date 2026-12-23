using Atoll.Api.Services.Security.Scanning;
using TUnit.Assertions.Enums;

namespace Atoll.Api.Tests.Security.Scanning;

public class ShellSyntaxTests
{
    [Test]
    [Arguments("curl example # comment", "curl example ")]
    [Arguments("echo '# not a comment'", "echo '# not a comment'")]
    [Arguments("echo \"# not a comment\"", "echo \"# not a comment\"")]
    [Arguments("# whole line is a comment", "")]
    [Arguments("echo 'done' # trailing", "echo 'done' ")]
    [Arguments("no comment here", "no comment here")]
    [Arguments("", "")]
    public async Task StripComment_UnquotedHash_RemovesHashAndTrailingText(string line, string expected)
    {
        await Assert.That(ShellSyntax.StripComment(line)).IsEqualTo(expected);
    }

    [Test]
    public async Task StripComment_HashInsideSingleQuotes_IsPreserved()
    {
        await Assert.That(ShellSyntax.StripComment("url='https://x/#fragment'")).IsEqualTo("url='https://x/#fragment'");
    }

    [Test]
    public async Task StripComment_HashAfterClosingSingleQuote_StartsComment()
    {
        await Assert.That(ShellSyntax.StripComment("echo 'ok'# comment")).IsEqualTo("echo 'ok'");
    }

    [Test]
    public async Task NormalizeForMatching_EmptySingleQuoteObfuscation_RejoinsTheWord()
    {
        await Assert.That(ShellSyntax.NormalizeForMatching("c''u''rl example").Text).IsEqualTo("curl example");
    }

    [Test]
    public async Task NormalizeForMatching_EmptyDoubleQuoteObfuscation_RejoinsTheWord()
    {
        await Assert.That(ShellSyntax.NormalizeForMatching("s\"\"u\"\"do whoami").Text).IsEqualTo("sudo whoami");
    }

    [Test]
    public async Task NormalizeForMatching_BackslashBeforeNonWhitespace_DropsTheBackslash()
    {
        // \$ outside quotes is just $ to the shell, so the de-obfuscator drops the backslash.
        await Assert.That(ShellSyntax.NormalizeForMatching("echo \\$HOME").Text).IsEqualTo("echo $HOME");
    }

    [Test]
    public async Task NormalizeForMatching_BackslashBeforeWhitespace_KeepsTheEscape()
    {
        // \<space> is a literal escaped space in shell - keep it intact so word boundaries survive.
        await Assert.That(ShellSyntax.NormalizeForMatching("echo\\ cat").Text).IsEqualTo("echo\\ cat");
    }

    [Test]
    public async Task NormalizeForMatching_DoubleBackslash_IsPreserved()
    {
        await Assert.That(ShellSyntax.NormalizeForMatching("echo \\\\").Text).IsEqualTo("echo \\\\");
    }

    [Test]
    public async Task NormalizeForMatching_QuoteAndEscapeObfuscation_RejoinsTheWord()
    {
        await Assert.That(ShellSyntax.NormalizeForMatching("c''u\\rl example").Text).IsEqualTo("curl example");
    }

    [Test]
    public async Task NormalizeForMatching_IntraWordSingleQuotes_AreStripped()
    {
        // The shell removes quotes between word characters via quote removal: c'u'rl is curl.
        await Assert.That(ShellSyntax.NormalizeForMatching("c'u'rl example").Text).IsEqualTo("curl example");
    }

    [Test]
    public async Task NormalizeForMatching_IntraWordDoubleQuotes_AreStripped()
    {
        await Assert.That(ShellSyntax.NormalizeForMatching("s\"u\"do whoami").Text).IsEqualTo("sudo whoami");
    }

    [Test]
    public async Task NormalizeForMatching_QuotesAtWordEdges_AreKept()
    {
        // Edge quotes make the whole word a quoted string (display/argument text), so they
        // must survive normalization: 'npm' is not an invocation of npm.
        await Assert.That(ShellSyntax.NormalizeForMatching("echo 'npm' install").Text).IsEqualTo("echo 'npm' install");
        await Assert.That(ShellSyntax.NormalizeForMatching("echo \"curl\" x").Text).IsEqualTo("echo \"curl\" x");
    }

    [Test]
    public async Task NormalizeForMatching_QuoteBetweenWordAndNonWordCharacter_IsKept()
    {
        await Assert.That(ShellSyntax.NormalizeForMatching("echo done'!'").Text).IsEqualTo("echo done'!'");
    }

    [Test]
    public async Task NormalizeForMatching_IntraWordAndAdjacentPairQuotes_AreStripped()
    {
        await Assert.That(ShellSyntax.NormalizeForMatching("cu'r''l example").Text).IsEqualTo("curl example");
    }

    [Test]
    public async Task NormalizeForMatching_IntraWordQuoteStripping_KeepsSourceIndices()
    {
        var (text, sourceIndices) = ShellSyntax.NormalizeForMatching("c'u'rl");

        await Assert.That(text).IsEqualTo("curl");
        await Assert.That(sourceIndices).IsEquivalentTo([0, 2, 4, 5], CollectionOrdering.Matching);
    }

    [Test]
    // intra-word quotes split the tool name
    [Arguments("c'u'rl", true)]
    // edge quotes make it a quoted string
    [Arguments("'curl'", false)]
    // quoted argument is display text
    [Arguments("echo 'npm'", false)]
    // adjacent-pair obfuscation still works
    [Arguments("c''u''rl", true)]
    public async Task MatchesUnquotedTool_AfterNormalization_DetectsOnlyIntraWordObfuscation(string text, bool expected)
    {
        var normalized = ShellSyntax.NormalizeForMatching(text).Text;

        await Assert.That(ShellSyntax.MatchesUnquotedTool(normalized, "curl") ||
                    ShellSyntax.MatchesUnquotedTool(normalized, "npm")).IsEqualTo(expected);
    }

    [Test]
    public async Task NormalizeForMatching_SurvivingCharacters_MapBackToOriginalIndices()
    {
        // c''u''rl -> curl; each normalized character keeps its original position.
        var (text, sourceIndices) = ShellSyntax.NormalizeForMatching("c''u''rl");

        await Assert.That(text).IsEqualTo("curl");
        await Assert.That(sourceIndices).IsEquivalentTo([0, 3, 6, 7], CollectionOrdering.Matching);
    }

    [Test]
    public async Task NormalizeForMatching_DroppedEscape_SkipsItsSourceIndex()
    {
        var (text, sourceIndices) = ShellSyntax.NormalizeForMatching("\\$(x)");

        await Assert.That(text).IsEqualTo("$(x)");
        await Assert.That(sourceIndices).IsEquivalentTo([1, 2, 3, 4], CollectionOrdering.Matching);
    }

    [Test]
    public async Task MatchesUnquotedTool_DisplayTextIgnored_CommandSubstitutionDetected()
    {
        await Assert.That(ShellSyntax.MatchesUnquotedTool("echo 'sudo whoami'", "sudo")).IsFalse();
        await Assert.That(ShellSyntax.MatchesUnquotedTool("echo \"$(sudo whoami)\"", "sudo")).IsTrue();
    }

    [Test]
    [Arguments("sudo whoami", true)]
    [Arguments("sudo", true)]
    [Arguments("echo sudo", true)]
    // tool followed by non-whitespace boundary is not matched
    [Arguments("sudo; ls", false)]
    public async Task MatchesUnquotedTool_ToolPositioning_RequiresWordBoundary(string text, bool expected)
    {
        await Assert.That(ShellSyntax.MatchesUnquotedTool(text, "sudo")).IsEqualTo(expected);
    }

    [Test]
    // inside double quotes - display text
    [Arguments("echo \"sudo is great\"", false)]
    // inside single quotes - display text
    [Arguments("echo 'sudo'", false)]
    // inside command substitution in double quotes - executed
    [Arguments("echo \"$(sudo whoami)\"", true)]
    // bare command substitution - executed
    [Arguments("$(sudo whoami)", true)]
    public async Task MatchesUnquotedTool_DisplayVersusExecution_Distinguishes(string text, bool expected)
    {
        await Assert.That(ShellSyntax.MatchesUnquotedTool(text, "sudo")).IsEqualTo(expected);
    }

    [Test]
    [Arguments("pseudo", false)]
    [Arguments("mysudo", false)]
    [Arguments("sudopy", false)]
    // substring matches must not be flagged
    [Arguments("echo pseudo sudoku", false)]
    public async Task MatchesUnquotedTool_SubstringOccurrences_AreRejected(string text, bool expected)
    {
        await Assert.That(ShellSyntax.MatchesUnquotedTool(text, "sudo")).IsEqualTo(expected);
    }

    [Test]
    public async Task MatchesUnquotedTool_OneUnquotedOccurrence_ReturnsTrue()
    {
        // First occurrence is display text inside quotes; second is a real invocation.
        await Assert.That(ShellSyntax.MatchesUnquotedTool("echo 'sudo'; sudo whoami", "sudo")).IsTrue();
    }

    [Test]
    public async Task MatchesUnquotedTool_ToolAbsent_ReturnsFalse()
    {
        await Assert.That(ShellSyntax.MatchesUnquotedTool("echo hello", "sudo")).IsFalse();
    }

    [Test]
    public async Task ComputeQuotePositions_SingleQuotedCharacters_ClassifiedAsSingleQuoted()
    {
        var positions = ShellSyntax.ComputeQuotePositions("a='x' b");

        await Assert.That(positions[0].Region).IsEqualTo(ShellSyntax.QuoteRegion.Normal);
        await Assert.That(positions[3].Region).IsEqualTo(ShellSyntax.QuoteRegion.SingleQuoted);
        await Assert.That(positions[6].Region).IsEqualTo(ShellSyntax.QuoteRegion.Normal);
    }

    [Test]
    public async Task ComputeQuotePositions_DoubleQuotedCharacters_ClassifiedAsDoubleQuoted()
    {
        var positions = ShellSyntax.ComputeQuotePositions("echo \"a b\" x");

        await Assert.That(positions[6].Region).IsEqualTo(ShellSyntax.QuoteRegion.DoubleQuoted);
        await Assert.That(positions[11].Region).IsEqualTo(ShellSyntax.QuoteRegion.Normal);
    }

    [Test]
    public async Task ComputeQuotePositions_CommandSubstitutionCharacters_ClassifiedAsCommandSubstitution()
    {
        var positions = ShellSyntax.ComputeQuotePositions("$(cmd) x");

        await Assert.That(positions[0].Region).IsEqualTo(ShellSyntax.QuoteRegion.Normal);
        await Assert.That(positions[2].Region).IsEqualTo(ShellSyntax.QuoteRegion.CommandSubstitution);
        await Assert.That(positions[7].Region).IsEqualTo(ShellSyntax.QuoteRegion.Normal);
    }

    [Test]
    public async Task ComputeQuotePositions_CommandSubstitutionInsideDoubleQuotes_IsNotQuotedContent()
    {
        // "$(x)" executes: the substitution body must not be classified as quoted text.
        var positions = ShellSyntax.ComputeQuotePositions("\"$(x)\"");

        await Assert.That(positions[1].Region).IsEqualTo(ShellSyntax.QuoteRegion.DoubleQuoted);
        await Assert.That(positions[3].Region).IsEqualTo(ShellSyntax.QuoteRegion.CommandSubstitution);
    }

    [Test]
    public async Task ComputeQuotePositions_BackslashEscapedCharacters_AreMarkedEscaped()
    {
        var positions = ShellSyntax.ComputeQuotePositions("\\$(x)");

        await Assert.That(positions[1].Escaped).IsTrue().Because("the escaped '$'");
        await Assert.That(positions[2].Escaped).IsFalse();
    }

    [Test]
    public async Task ComputeQuotePositions_BackslashInsideSingleQuotes_IsNotAnEscape()
    {
        var positions = ShellSyntax.ComputeQuotePositions("'\\$'");

        await Assert.That(positions[2].Escaped).IsFalse();
        await Assert.That(positions[2].Region).IsEqualTo(ShellSyntax.QuoteRegion.SingleQuoted);
    }

    [Test]
    public async Task IsEntirelyInQuotes_EscapeStrippedMatchInsideQuotes_ReturnsTrue()
    {
        // The normalized $( only exists because the load-bearing backslash was dropped;
        // it sits inside double quotes of the original line.
        const string original = "echo \"\\$(date)\"";
        var positions = ShellSyntax.ComputeQuotePositions(original);
        var (normalized, sourceIndices) = ShellSyntax.NormalizeForMatching(original);
        var matchIndex = normalized.IndexOf("$(", StringComparison.Ordinal);

        await Assert.That(ShellSyntax.IsEntirelyInQuotes(positions, sourceIndices, matchIndex, 2)).IsTrue();
    }

    [Test]
    public async Task IsEntirelyInQuotes_UnquotedMatch_ReturnsFalse()
    {
        const string original = "s''u''d''o rm";
        var positions = ShellSyntax.ComputeQuotePositions(original);
        var (normalized, sourceIndices) = ShellSyntax.NormalizeForMatching(original);

        await Assert.That(normalized).StartsWith("sudo");
        await Assert.That(ShellSyntax.IsEntirelyInQuotes(positions, sourceIndices, 0, 4)).IsFalse();
    }

    [Test]
    public async Task IsEntirelyInQuotes_CommandSubstitutionBodyUnderDoubleQuotes_ReturnsFalse()
    {
        // Code inside $(...) executes even under double quotes, so it is not "quoted text".
        const string original = "echo \"$(c\\url x)\"";
        var positions = ShellSyntax.ComputeQuotePositions(original);
        var (normalized, sourceIndices) = ShellSyntax.NormalizeForMatching(original);
        var matchIndex = normalized.IndexOf("curl", StringComparison.Ordinal);

        await Assert.That(ShellSyntax.IsEntirelyInQuotes(positions, sourceIndices, matchIndex, 4)).IsFalse();
    }

    [Test]
    public async Task FindUnquotedTool_Invocation_ReturnsIndex()
    {
        await Assert.That(ShellSyntax.FindUnquotedTool("echo x; sudo whoami", "sudo")).IsEqualTo(8);
    }

    [Test]
    public async Task FindUnquotedTool_QuotedDisplayText_ReturnsMinusOne()
    {
        await Assert.That(ShellSyntax.FindUnquotedTool("echo 'sudo whoami'", "sudo")).IsEqualTo(-1);
    }

    [Test]
    public async Task FindUnquotedTool_ToolAbsent_ReturnsMinusOne()
    {
        await Assert.That(ShellSyntax.FindUnquotedTool("echo hello", "sudo")).IsEqualTo(-1);
    }
}
