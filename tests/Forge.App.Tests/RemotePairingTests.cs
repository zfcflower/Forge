using Forge.App.Git;
using Forge.Workspace;
using Xunit;

namespace Forge.App.Tests;

public sealed class RemotePairingTests : IDisposable
{
    private readonly string directory = TempDirectories.Create("forge-pairing-");

    public void Dispose() => TempDirectories.Delete(directory);

    private static RemotePairing Pairing()
    {
        var git = new GitCli();
        return new RemotePairing(git, new ConfiguredGh(() => null, git, () => TimeSpan.FromSeconds(5)));
    }

    /// <summary>
    /// Three guards stand between a pasted address and <c>git ls-remote</c>, and each answers with its own sentence. The
    /// expected sentence is what proves the guard is the thing that refused: without the guard git refuses these addresses
    /// too (a remote helper only runs when <c>protocol.ext.allow</c> says so), so a bare "the pairing failed" would stay
    /// green through the removal of any one of them.
    /// </summary>
    [Theory]
    [InlineData("", Malformed)]
    [InlineData("   ", Malformed)]
    [InlineData("-oProxyCommand=x", Malformed)]
    [InlineData("https://host/a b.git", Malformed)]
    // A space is the first thing the guard rejects, so this one never reaches the remote-helper branch.
    [InlineData("ext::sh -c touch% /tmp/x", Malformed)]
    [InlineData("ext::sh", Helper)]
    [InlineData("Fd::17", Helper)]
    [InlineData("https://user:secret@host/a/b.git", Credentials)]
    [InlineData("http://token:x-oauth-basic@host/a/b.git", Credentials)]
    public async Task An_address_that_could_run_a_command_or_leak_a_secret_is_refused_before_git_is_asked(
        string url,
        string expected)
    {
        var result = await Pairing().PairByUrlAsync(directory, url, TestContext.Current.CancellationToken);

        Assert.Equal(expected, result.Message);
        // The refusal is echoed into a dialog and a log, so it must not hand the pasted credential back.
        Assert.DoesNotContain("secret", result.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("x-oauth-basic", result.Message, StringComparison.Ordinal);
        Assert.Empty(Directory.GetFileSystemEntries(directory));
    }

    private const string Malformed = "The remote URL is empty or malformed.";

    private const string Helper = "Remote-helper URLs (helper::address) are not accepted.";

    private const string Credentials =
        "A URL with an embedded password or token is not accepted: it would be stored in the repository config in plain "
        + "text. Use the plain URL and a git credential helper (or ssh) instead.";
}
