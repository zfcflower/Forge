using Forge.Abstractions;

namespace Forge.IO.Tools;

/// <summary>
/// The file and shell tools an agent runs with, built once and shared by every session: they are stateless, take the
/// workspace from each call's <see cref="ToolContext"/>, and read their bounds through <see cref="Func{ToolOptions}"/> so a
/// preference change applies to the next call.
/// <para>The set is <c>read</c>, <c>write</c>, <c>edit</c>, <c>patch</c>, <c>ls</c>, <c>find</c>, <c>grep</c>,
/// <c>copy</c>, <c>move</c>, <c>delete</c> and <c>shell</c>. The non-direct tools move into the <c>run_code</c> catalog
/// when an agent holds the script tool (see <see cref="ToolExposure"/>), while keeping their boundary and version ledger.</para>
/// </summary>
public sealed class FileTools
{
    public FileTools()
        : this(ToolOptions.Default)
    {
    }

    public FileTools(ToolOptions options)
        : this(FixedOptions(options), null)
    {
    }

    /// <param name="options">The bounds to read on every call.</param>
    /// <param name="runner">The process runner to share; null creates one for this set.</param>
    public FileTools(Func<ToolOptions> options, IProcessRunner? runner = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        var processes = runner ?? new ProcessRunner(options().MaxConcurrentProcesses);

        Read = new ReadTool(options);
        Write = new WriteTool();
        Edit = new EditTool(options);
        Patch = new PatchTool(options);
        List = new ListTool(options);
        Find = new FindTool(options);
        Grep = new GrepTool(options, processes);
        Copy = new CopyTool();
        Move = new MoveTool();
        Delete = new DeleteTool(options);
        Shell = new ShellTool(processes, options);
        RepoMap = new RepoMapTool(options);

        All = [Read, Write, Edit, Patch, List, Find, Grep, Copy, Move, Delete, Shell];
    }

    public ITool Read { get; }

    public ITool Write { get; }

    public ITool Edit { get; }

    public ITool Patch { get; }

    public ITool List { get; }

    public ITool Find { get; }

    public ITool Grep { get; }

    public ITool Copy { get; }

    public ITool Move { get; }

    public ITool Delete { get; }

    public ITool Shell { get; }

    /// <summary>
    /// The repository map (<c>repo_map</c>): the directory skeleton, the build entry points and the file counts, in one
    /// answer. It is not part of <see cref="All"/>, because that list is the ordinary file/shell surface published in the
    /// fixed tool segment; the map is offered by name like the spec tools and moves into the script catalog under the
    /// same Code Mode placement rule (see <see cref="ToolExposure"/>).
    /// </summary>
    public ITool RepoMap { get; }

    /// <summary>
    /// Every tool in the order the model reads them: the file and directory tools first, the shell last (the published tool
    /// array keeps this declaration order, so `shell` is never the first thing a model sees in the list).
    /// </summary>
    public IReadOnlyList<ITool> All { get; }

    private static Func<ToolOptions> FixedOptions(ToolOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return () => options;
    }
}
