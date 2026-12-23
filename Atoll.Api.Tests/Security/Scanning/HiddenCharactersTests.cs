using Atoll.Api.Services.Security.Scanning;

namespace Atoll.Api.Tests.Security.Scanning;

public class HiddenCharactersTests
{
    [Test]
    public async Task FindHiddenCharacters_SingleControlPerLine_ReturnsOneEach()
    {
        await Assert.That(HiddenCharacters.FindHiddenCharacters("rm\u200B -rf /")).HasSingleItem();
        await Assert.That(HiddenCharacters.FindHiddenCharacters("safe\u202Etext")).HasSingleItem();
        await Assert.That(HiddenCharacters.FindHiddenCharacters("plain text")).IsEmpty();
    }

    [Test]
    // zero-width space
    [Arguments("zwsp\u200B", true)]
    // zero-width non-joiner
    [Arguments("zwnj\u200C", true)]
    // zero-width joiner
    [Arguments("zwj\u200D", true)]
    // byte-order mark / zero-width no-break space
    [Arguments("bom\uFEFF", true)]
    // left-to-right embedding
    [Arguments("lre\u202A", true)]
    // right-to-left embedding
    [Arguments("rle\u202B", true)]
    // pop directional formatting
    [Arguments("pdf\u202C", true)]
    // right-to-left override
    [Arguments("rlo\u202E", true)]
    // left-to-right isolate
    [Arguments("lri\u2066", true)]
    // right-to-left isolate
    [Arguments("rli\u2067", true)]
    // first strong isolate
    [Arguments("fsi\u2068", true)]
    // pop directional isolate
    [Arguments("pdi\u2069", true)]
    public async Task FindHiddenCharacters_KnownBidiAndZeroWidthCharacters_Flagged(string text, bool expected)
    {
        var found = HiddenCharacters.FindHiddenCharacters(text);
        if (expected)
        {
            await Assert.That(found).IsNotEmpty();
        }
        else
        {
            await Assert.That(found).IsEmpty();
        }
    }

    [Test]
    // null byte
    [Arguments("nul\u0000", true)]
    // bell
    [Arguments("bel\u0007", true)]
    // delete
    [Arguments("del\u007F", true)]
    // C1 control 0x80
    [Arguments("c1\u0080", true)]
    // C1 control 0x9F
    [Arguments("c1\u009F", true)]
    public async Task FindHiddenCharacters_KnownControlCharacters_Flagged(string text, bool expected)
    {
        var found = HiddenCharacters.FindHiddenCharacters(text);
        if (expected)
        {
            await Assert.That(found).IsNotEmpty();
        }
        else
        {
            await Assert.That(found).IsEmpty();
        }
    }

    [Test]
    // tab is allowed
    [Arguments("tab\there", false)]
    // carriage return is allowed
    [Arguments("cr\rtext", false)]
    [Arguments("plain ascii ~", false)]
    // surrogate pair (astral plane) is allowed
    [Arguments("unicode emoji \uD83C\uDF89", false)]
    // non-breaking space (0xA0) is outside the C1 control range
    [Arguments("nbsp\u00A0", false)]
    public async Task FindHiddenCharacters_WhitespaceAndNormalText_Allowed(string text, bool expected)
    {
        var found = HiddenCharacters.FindHiddenCharacters(text);
        if (expected)
        {
            await Assert.That(found).IsNotEmpty();
        }
        else
        {
            await Assert.That(found).IsEmpty();
        }
    }

    [Test]
    // complete CSI sequence is skipped
    [Arguments("green\u001b[32mtext")]
    // multi-parameter sequence
    [Arguments("\u001b[1;33;40m")]
    // several sequences on one line
    [Arguments("a\u001b[0mb\u001b[96mc")]
    public async Task FindHiddenCharacters_CompleteAnsiCsiSequences_Skipped(string text)
    {
        await Assert.That(HiddenCharacters.FindHiddenCharacters(text)).IsEmpty();
    }

    [Test]
    // OSC sequences are not CSI - the ESC is kept
    [Arguments("link \u001b]8;;http://x")]
    // unterminated sequence - the ESC is kept
    [Arguments("cut \u001b[32")]
    // ESC without '[' is kept
    [Arguments("bare \u001bx")]
    public async Task FindHiddenCharacters_NonCsiEscapes_Kept(string text)
    {
        await Assert.That(HiddenCharacters.FindHiddenCharacters(text)).IsNotEmpty();
    }

    [Test]
    public async Task FindHiddenCharacters_EmptyLine_ReturnsEmpty()
    {
        await Assert.That(HiddenCharacters.FindHiddenCharacters("")).IsEmpty();
    }

    private static async Task<bool> FirstHiddenCharacterIsBenignAsync(string text)
    {
        var found = HiddenCharacters.FindHiddenCharacters(text);
        await Assert.That(found).IsNotEmpty();
        return HiddenCharacters.IsBenignHiddenCharacter(text, found[0], ShellSyntax.ComputeQuotePositions(text));
    }

    [Test]
    // zero-width chars are inert even unquoted
    [Arguments("rm\u200B -rf /")]
    // control byte inside quotes is display data
    [Arguments("echo 'x\u0016y'")]
    // C1 byte next to a Latin-1 char is mojibake
    [Arguments("mv {\u00d1\u0082.cfg,\u0442.cfg}")]
    public async Task IsBenignHiddenCharacter_InertContexts_Accepted(string text)
    {
        await Assert.That(await FirstHiddenCharacterIsBenignAsync(text)).IsTrue();
    }

    [Test]
    // bidi overrides never qualify
    [Arguments("evil\u202Esh")]
    // control byte outside quotes can alter the parsed word
    [Arguments("echo x\u0016y")]
    // isolated C1 byte is not mojibake
    [Arguments("x\u0082y")]
    // bare ESC (not CSI) drives terminal escapes even in quotes
    [Arguments("echo \"\u001b]0;title\u0007\"")]
    public async Task IsBenignHiddenCharacter_GenuinelyHiddenContexts_Rejected(string text)
    {
        await Assert.That(await FirstHiddenCharacterIsBenignAsync(text)).IsFalse();
    }
}
