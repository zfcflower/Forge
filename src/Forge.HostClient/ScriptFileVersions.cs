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
internal sealed class ScriptFileVersions
{
    private readonly IFileVersionLedger agent;
    private readonly View readView;
    private readonly View writeView;

    private static readonly StringComparer PathComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private readonly Dictionary<string, FileVersion> seen = new(PathComparer);

    /// <summary>Paths whose recorded state only the script has seen; guarded by <see cref="seen"/>.</summary>
    private readonly HashSet<string> scriptOnly = new(PathComparer);

    internal ScriptFileVersions(IFileVersionLedger agent)
    {
        this.agent = agent;
        readView = new View(this, writes: false);
        writeView = new View(this, writes: true);
    }

    /// <summary>The ledger one inner call uses: a call with side effects records into the agent's ledger as well.</summary>
    internal IFileVersionLedger For(ToolSideEffect sideEffect) =>
        sideEffect != ToolSideEffect.ReadOnly ? writeView : readView;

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

        public void Record(string path, FileVersion version) => Forward(path, version, static (agent, p, v) => agent.Record(p, v));

        public void RecordWrite(string path, FileVersion version) =>
            Forward(path, version with { Complete = true }, static (agent, p, v) => agent.RecordWrite(p, v));

        public void RecordRead(string path, FileVersion version, int first, int last, bool reachedEnd)
        {
            // The run keeps its own coverage so a script that read a file whole may then write it whole; only a read of the
            // whole file counts, and the agent is credited nothing a script alone saw.
            var whole = reachedEnd && first == 1;
            var own = version with { Complete = whole };
            bool forward;
            lock (run.seen)
            {
                run.seen[path] = own;
                // A read the agent itself has not made leaves the path script-only: a later script write over it must not credit
                // the agent with lines it never saw, or its own whole-file write would pass a gate it should fail.
                if (!writes)
                {
                    if (run.agent.TryGet(path, out var known) && known.SameFileAs(version))
                    {
                        run.scriptOnly.Remove(path);
                    }
                    else
                    {
                        run.scriptOnly.Add(path);
                    }
                }

                forward = writes && !run.scriptOnly.Contains(path);
            }

            if (forward)
            {
                run.agent.RecordRead(path, version, first, last, reachedEnd);
            }
        }

        /// <summary>
        /// What the agent has not read: a line only the script read does not count for it, so the answer is always the agent's
        /// own record and never the script's coverage.
        /// </summary>
        public IReadOnlyList<(int First, int Last)> UnreadLines(string path) => run.agent.UnreadLines(path);

        public void Forget(string path)
        {
            lock (run.seen)
            {
                run.seen.Remove(path);
                run.scriptOnly.Remove(path);
            }

            run.agent.Forget(path);
        }

        /// <summary>Marks the state as seen by this run and says whether it may reach the agent's ledger.</summary>
        private bool Note(string path, FileVersion version)
        {
            lock (run.seen)
            {
                run.seen[path] = version;
                if (writes)
                {
                    return !run.scriptOnly.Contains(path);
                }

                if (run.agent.TryGet(path, out var known) && known.SameFileAs(version))
                {
                    run.scriptOnly.Remove(path);
                    return false;
                }

                run.scriptOnly.Add(path);
                return false;
            }
        }

        private void Forward(string path, FileVersion version, Action<IFileVersionLedger, string, FileVersion> record)
        {
            if (Note(path, version))
            {
                record(run.agent, path, version);
            }
        }
    }
}
