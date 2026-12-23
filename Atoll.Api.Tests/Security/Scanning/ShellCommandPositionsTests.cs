using Atoll.Api.Services.Security.Scanning;

namespace Atoll.Api.Tests.Security.Scanning;

public class ShellCommandPositionsTests
{
    private static async Task<bool> IsInvokedAsync(string line, string word)
    {
        var positions = ShellSyntax.ComputeQuotePositions(line);
        var (normalized, sourceIndices) = ShellSyntax.NormalizeForMatching(line);
        var index = normalized.IndexOf(word, StringComparison.Ordinal);
        await Assert.That(index >= 0).IsTrue().Because($"test case is malformed: no '{word}' in '{line}'");

        return ShellCommandPositions.IsInvokedWord(normalized, index, positions, sourceIndices);
    }

    [Test]
    // argument of another command
    [Arguments("cd sudo", "sudo", false)]
    // argument past the command's options
    [Arguments("install -Dm755 sudo /f", "sudo", false)]
    // word list element
    [Arguments("for f in sudo; do", "sudo", false)]
    // prose word
    [Arguments("avahi needs sudo installed", "sudo", false)]
    // prompt illustration after a bare $
    [Arguments("echo $ sudo", "sudo", false)]
    // redirect target is a file name
    [Arguments("echo x > sudo", "sudo", false)]
    public async Task IsInvokedWord_ArgumentPositions_ReturnsFalse(string line, string word, bool expected)
    {
        await Assert.That(await IsInvokedAsync(line, word)).IsEqualTo(expected);
    }

    [Test]
    [Arguments("sudo ls", "sudo", true)]
    // after a list separator
    [Arguments("ls; sudo ls", "sudo", true)]
    // after an AND list
    [Arguments("ls && sudo ls", "sudo", true)]
    // after a pipe
    [Arguments("ls | sudo tee f", "sudo", true)]
    // subshell body
    [Arguments("(sudo ls)", "sudo", true)]
    // case branch body
    [Arguments("3) sudo pacman ;;", "sudo", true)]
    // after control words
    [Arguments("if ! sudo -n true; then", "sudo", true)]
    [Arguments("then do sudo ls", "sudo", true)]
    // command modifier
    [Arguments("time sudo ls", "sudo", true)]
    // chain of privilege tools
    [Arguments("sudo -u yay sudo ls", "sudo", true)]
    // command substitution body
    [Arguments("echo \"$(sudo ls)\"", "sudo", true)]
    public async Task IsInvokedWord_CommandPositions_ReturnsTrue(string line, string word, bool expected)
    {
        await Assert.That(await IsInvokedAsync(line, word)).IsEqualTo(expected);
    }

    [Test]
    // assignment prefix runs the command
    [Arguments("FOO=bar sudo ls", "sudo", true)]
    // through options and assignments
    [Arguments("env -i FOO=bar sudo ls", "sudo", true)]
    // past the option value of a modifier
    [Arguments("nice -n 10 sudo ls", "sudo", true)]
    // xargs runs what it is handed
    [Arguments("xargs curl -s url", "curl", true)]
    // python executes the -m module
    [Arguments("python -m pip install x", "pip", true)]
    // makepkg does not run its arguments
    [Arguments("makepkg sudo ls", "sudo", false)]
    public async Task IsInvokedWord_NonGoverningTokens_WalksBackToCommandPosition(string line, string word, bool expected)
    {
        await Assert.That(await IsInvokedAsync(line, word)).IsEqualTo(expected);
    }

    [Test]
    public async Task IsInvokedWord_AfterClosedCommandSubstitution_StaysInCommandPosition()
    {
        // A word after an unquoted $( … ) is normally its consumer's argument, which the
        // consumer list decides. Command position is kept here because the alternative drops
        // the genuine 'VAR=$(…) sudo cmd' assignment prefix, where the shell does run cmd.
        await Assert.That(await IsInvokedAsync("cmd $(y) sudo x", "sudo")).IsTrue();
    }
}
