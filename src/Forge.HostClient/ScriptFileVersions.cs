using Forge.Abstractions;

namespace Forge.HostClient;

/// <summary>
/// The file-version ledger of one <c>run_code</c> run, so a script's whole-file <c>write</c> is checked exactly like a direct
/// one. It starts from what the calling agent read (its own ledger answers every path the run has not touched) and keeps
/// what the script itself read to the run: the script saw that text, the agent did not, so stamping the agent's ledger with
/// it would let a later call overwrite a file on content only an earlier script held. A script's write goes to the agent's
/// ledger too unless the state it replaced was one only the script had read - an edit or overwrite of such a file is
/// built on text the agent never saw, the same reason a direct <c>edit</c> of an unread file leaves the record alone.
/// </summary>
internal sealed class ScriptFileVersions(IFileVersionLedger agent)
{
    private readonly IFileVersionLedger agent = agent;

    private static readonly StringComparer PathComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private readonly Dictionary<string, FileVersion> seen = new(PathComparer);

    /// <summary>Paths whose recorded state only the script has seen; guarded by <see cref="seen"/>.</summary>
    private readonly HashSet<string> scriptOnly = new(PathComparer);

    /// <summary>The ledger one inner call uses: a call with side effects records into the agent's ledger as well.</summary>
    internal IFileVersionLedger For(ToolSideEffect sideEffect) => new View(this, sideEffect != ToolSideEffect.ReadOnly);

    private sealed class View(ScriptFileVersions run, bool writes) : IFileVersionLedger
    {
        public bool TryGet(string path, out FileVersion version)
        {
            lock (run.seen)
            {
                if (run.seen.TryGetValue(path, out version))
                {
                    return true;
                }
            }

            return run.agent.TryGet(path, out version);
        }

        public void Record(string path, FileVersion version)
        {
            bool throughToAgent;
            lock (run.seen)
            {
                run.seen[path] = version;
                if (writes)
                {
                    throughToAgent = !run.scriptOnly.Contains(path);
                }
                else
                {
                    throughToAgent = false;
                    if (run.agent.TryGet(path, out var known) && known == version)
                    {
                        run.scriptOnly.Remove(path);
                    }
                    else
                    {
                        run.scriptOnly.Add(path);
                    }
                }
            }

            if (throughToAgent)
            {
                run.agent.Record(path, version);
            }
        }
    }
}
