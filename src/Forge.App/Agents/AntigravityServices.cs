using Forge.App.Preferences;
using Forge.IO;
using Forge.IO.Antigravity;

namespace Forge.App.Agents;

/// <summary>
/// The Antigravity delegation as the app owns it: whether the CLI is installed, the one process runner its two query
/// commands share, and the settings default each call reads.
/// <para>
/// Installation is an installation-level fact, resolved once at startup like the extension host's presence: the tool and its
/// catalog row exist exactly while this object does, and installing <c>agy</c> later takes a restart. Everything else — the
/// default model, and each session's conversation — is read or built per use, so a settings change reaches the next
/// delegation without rebuilding a host.
/// </para>
/// </summary>
internal sealed class AntigravityServices : IDisposable
{
    private readonly ProcessRunner processes = new(1);
    private readonly PreferencesStore preferences;

    private AntigravityServices(string executable, string clientVersion, PreferencesStore preferences)
    {
        Executable = executable;
        ClientVersion = clientVersion;
        this.preferences = preferences;
    }

    /// <summary>The absolute path of the official <c>agy</c> CLI.</summary>
    public string Executable { get; }

    /// <summary>The Forge version the ACP <c>initialize</c> claims as <c>clientInfo.version</c>.</summary>
    public string ClientVersion { get; }

    /// <summary>Null when this machine has no Antigravity CLI; nothing then offers or lists the tool.</summary>
    public static AntigravityServices? Create(string clientVersion, PreferencesStore preferences)
    {
        ArgumentNullException.ThrowIfNull(preferences);
        var executable = AntigravityInstallation.Locate();
        return executable is null ? null : new AntigravityServices(executable, clientVersion, preferences);
    }

    /// <summary>One Forge session's conversation: the child starts on the first call, not here.</summary>
    public AntigravityChannel CreateChannel(string workspace) =>
        new(
            new AntigravityOptions { Executable = Executable, ClientVersion = ClientVersion },
            processes,
            workspace);

    /// <summary>
    /// The settings default, read on every call. An empty model means the agent's own current model — which is what the
    /// settings page shows as "follow Antigravity" and what the agent reports in <c>session/new</c>.
    /// </summary>
    public AntigravityDefaults Defaults()
    {
        var model = preferences.Current.AntigravityModel;
        return new AntigravityDefaults(model.Length == 0 ? null : model, Thinking: null);
    }

    /// <summary>What the settings page lists, read from the installed CLI; empty when it could not answer.</summary>
    public Task<IReadOnlyList<AntigravityModel>> ReadModelsAsync(string workspace, CancellationToken cancellationToken) =>
        AntigravityInstallation.ReadModelsAsync(Executable, processes, workspace, cancellationToken);

    public void Dispose() => processes.Dispose();
}
