using System.Diagnostics;
using System.Globalization;
using Forge.Abstractions;
using Forge.Logging;
using Forge.App.Approval;
using Forge.App.Git;
using Forge.Core.Agents;
using Forge.Core.Prompts;
using Forge.Core.Prompts.Templates;
using Forge.Core.Providers;
using Forge.Core.Storage;
using Forge.Core.Tools;
using Forge.Acp;
using Forge.IO;
using Forge.Mcp;
using Forge.RunCodeHost;
using Forge.Workspace;
using Forge.App.Logging;
using Forge.App.Localization;
using Forge.App.Providers;
using Forge.App.Verification;
using ZLogger;

namespace Forge.App.Agents;

/// <summary>Everything a session runtime needs from the composition root, shared by every session.</summary>
internal sealed record AgentRuntimeServices(
    Func<ModelSettings, IChatProvider> ProviderFactory,
    RunCodeService? RunCode,
    ISessionStore Store,
    ISessionCatalog Catalog,
    ITodoStore Todos,
    ModelSettings Model,
    GitTools? Git = null)
{
    /// <summary>
    /// Every tool this installation registers, with where each belongs on the <c>tools</c> page. The page and the resource
    /// window's tool sizes both read it, so one enumeration decides what a tool is; a session-specific list is not needed and
    /// could disagree.
    /// </summary>
    public IReadOnlyList<ToolDescriptor> Inventory() => ToolCatalog.Describe(this);

    /// <summary>
    /// The shell's approval wiring (queue, remembered rules and the extension authoring adapter). Null when the runtime was
    /// assembled without the composition root, : the session then has no approval handler and an ask is a
    /// denial, exactly as before the queue existed.
    /// </summary>
    public ApprovalServices? Approvals { get; set; }

    /// <summary>The plugin tool surface: its snapshot provides the runnable declarative plugin tools and changes after every plugin mutation.</summary>
    public PluginToolCatalog? PluginTools { get; set; }

    /// <summary>
    /// The prompt template store. A session resolves a snapshot from it (for its worktree) when its agent host is built:
    /// the system slot and the agent kinds then stay fixed for that host. Null without the composition root: the
    /// compiled-in texts are used.
    /// </summary>
    public Prompts.PromptTemplateService? PromptTemplates { get; set; }

    /// <summary>Agent defaults resolved from settings.json; null when the runtime has no store.</summary>
    public Func<string, ModelSettings?>? AgentDefaults { get; set; }

    /// <summary>
    /// Sub-agent and review defaults resolved from settings.json: the chain of
    /// <see cref="AgentDefaults"/> plus the unavailable-model fallback. Null when the runtime has no
    /// store, like <see cref="AgentDefaults"/>.
    /// </summary>
    public Func<string, ModelSettings?>? SubAgentDefaults { get; set; }

    /// <summary>
    /// The request-time fallback for a model-spawned sub-agent or a review whose request was refused because its model is
    /// unavailable (forge-core-loop「轮内模型回退」); handed to <c>AgentHostOptions.ModelFallback</c>. Null = no fallback.
    /// </summary>
    public Func<AgentDefinition, ModelSettings?>? ModelFallback { get; set; }

    /// <summary>
    /// The live provider catalogue (<c>ProviderServices.Catalog</c>): the models tool lists it and a per-spawn model
    /// override is matched against it. Read on every use rather than captured, so a provider saved while a session runs
    /// is visible to the next tool call. Null without the composition root, which then has neither the models tool nor
    /// an override parameter on <c>spawn_agent</c>.
    /// </summary>
    public Func<ProviderCatalog>? Providers { get; set; }

    /// <summary>
    /// Whether the user hid a model from the pickers (<c>preferences.modelsHidden</c>); the models tool skips those, the
    /// same rule the agent-defaults row applies. Null = nothing is hidden.
    /// </summary>
    public Func<string, bool>? IsModelHidden { get; set; }

    /// <summary>
    /// Resolves <c>spawn_agent</c>'s optional per-spawn model override against the catalogue. Null = the tool carries no
    /// <c>model</c>/<c>provider</c>/<c>thinking</c> parameters at all.
    /// </summary>
    public Func<SpawnModelRequest, SpawnModelChoice>? SpawnModels { get; set; }

    /// <summary>
    /// The Forge version an ACP provider sends as <c>clientInfo.version</c> in <c>initialize</c> (forge-acp). Set by the
    /// composition root; the placeholder only matters for a runtime assembled in code.
    /// </summary>
    public string ClientVersion { get; set; } = "0.0.0";

    /// <summary>
    /// Where ACP provider sessions are continued (<c>provider_sessions</c>). The session store is the
    /// same <c>forge.db</c>; null when it does not implement the table (a test store), which keeps the continuation in memory.
    /// </summary>
    public IProviderSessionStore? ProviderSessions { get; set; }

    /// <summary>Resolves an ACP environment secret reference (<c>acp-env:&lt;providerId&gt;:&lt;VAR&gt;</c>) to plaintext.</summary>
    public Func<string, string?>? AcpSecretResolver { get; set; }

    /// <summary>
    /// Commits a TODO step when the agent marks it done (handed to <c>AgentHostOptions.StepCommitter</c>). Null when the
    /// runtime was assembled without the composition root, : marking an item done then commits nothing.
    /// </summary>
    public IStepCommitter? StepCommitter { get; set; }

    /// <summary>The git side of the review pipeline (handed to <c>AgentHostOptions.Reviews</c>, which offers the review object). Null without the composition root: the session then has no review at all.</summary>
    public IReviewChangeSetSource? Reviews { get; set; }

    /// <summary>The working tree's changed files (handed to <c>AgentHostOptions.WorkingTree</c>), read around every call that
    /// runs a command so the files it changed are pinned in the turn's evidence. Null = argument-named files only.</summary>
    public Forge.Core.Agents.IWorkingTreeChanges? WorkingTreeChanges { get; set; }

    /// <summary>The write journal (handed to <c>AgentHostOptions.SessionWrites</c>): the paths each session's own tool calls
    /// changed, recorded batch by batch so another session's concurrent edits in the shared worktree stay out of this
    /// session's commit scope and review narrowing. Null records nothing.</summary>
    public Forge.Core.Agents.ISessionWriteJournal? SessionWrites { get; set; }

    /// <summary>Snapshots the worktree around a model-spawned sub-agent run that can modify files (handed to
    /// <c>AgentHostOptions.SubAgentCheckpoint</c>), so background <c>Worker</c> edits stay in their parent's commit scope.
    /// Null skips child checkpointing.</summary>
    public Forge.Core.Agents.ISubAgentCheckpoint? SubAgentCheckpoint { get; set; }

    /// <summary>
    /// Resolves the summary model used by session titles and compaction from the explicit <c>agents.compaction</c> entry;
    /// null keeps the session's own model, exactly like compaction.
    /// </summary>
    public Func<ModelSettings, ModelSettings?>? SummaryModel { get; set; }

    /// <summary>
    /// Whether the agent may trigger step reviews itself (<c>preferences.agentReviewEnabled</c>). Gates the model-side review
    /// entry and its system-prompt guidance live; the review pipeline, auto-fix, automatic re-review and the review panel stay
    /// independent. Null = off (matching the settings default).
    /// </summary>
    public Func<bool>? AgentReviewEnabled { get; set; }

    /// <summary>The auto-fix loop settings (<c>preferences.reviewAutoFix</c>, <c>reviewAutoFixRounds</c>), read on every review result. Null = defaults.</summary>
    public Func<ReviewFixPolicy>? ReviewFix { get; set; }

    /// <summary>Commits no plan step owns, handed to <c>AgentHostOptions.AdoptedCommits</c>; null reads no adopted commits.</summary>
    public IAdoptedCommitSource? AdoptedCommits { get; set; }

    /// <summary>
    /// The directory the product's own skills were materialized into (<c>&lt;UserData&gt;/builtin-skills/&lt;version&gt;</c>),
    /// published once by the composition root at startup; null when they could not be written. Process-wide because an
    /// installation has one data root. The lowest-priority skill source: a same-named workspace or user skill wins.
    /// </summary>
    public static string? ProductSkillsDirectory { get; set; }

    /// <summary>How much of a change set the review package carries, read per review from the settings (handed to <c>AgentHostOptions.ReviewLimits</c>). Null: the package defaults.</summary>
    public Func<ReviewPackageLimits>? ReviewLimits { get; set; }

    /// <summary>Where the review pipeline records each finished review (handed to <c>AgentHostOptions.ReviewConclusions</c>). Null: nothing is recorded.</summary>
    public IReviewConclusionStore? ReviewConclusions { get; set; }

    /// <summary>Raised when a review ends (handed to <c>AgentHostOptions.ReviewCompleted</c>); null says nothing to anybody.</summary>
    public Action<ReviewCompletion>? ReviewCompleted { get; set; }

    /// <summary>Raised when a step's in-flight review mark changes (handed to <c>AgentHostOptions.ReviewPendingChanged</c>).</summary>
    public Action<string>? ReviewPendingChanged { get; set; }

    /// <summary>
    /// What the review pipeline reads the step's unresolved reviewer findings from before recording an approving
    /// verdict (handed to <c>AgentHostOptions.ReviewFindings</c>). Null: this condition does not exist.
    /// </summary>
    public Forge.Core.Tools.IReviewFindings? ReviewFindings { get; set; }

    /// <summary>
    /// Where the review pipeline stores the reviewer's structured findings (handed to
    /// <c>AgentHostOptions.ReviewFindingWriter</c>), so each one reaches the review panel. Null: findings are
    /// not stored and the review report says so.
    /// </summary>
    public Forge.Core.Tools.IReviewFindingWriter? ReviewFindingWriter { get; set; }

    /// <summary>
    /// Where the review pipeline stores the reviewer's guide - its summary of the change and the order that makes it readable
    /// (handed to <c>AgentHostOptions.ReviewGuideWriter</c>) - so the review panel and the changes view can show it when the
    /// review is reopened. Null: no guide is stored and the review is unchanged.
    /// </summary>
    public Forge.Core.Tools.IReviewGuideWriter? ReviewGuideWriter { get; set; }

    /// <summary>
    /// The window's side of session-to-session delivery (forge-core "session messaging"): running a root turn, the checkpoint numbering
    /// of a delivered user-session turn and the receipt's way into a transcript. Handed to
    /// <see cref="AgentHostOptions.SessionMessages"/> as a lookup because the window is created after this record is built;
    /// null leaves the host without the app behind it (scripts, tests).
    /// </summary>
    public Func<ISessionMessageEndpoint?>? SessionMessages { get; set; }

    /// <summary>Where the step review ledger is persisted (handed to <c>AgentHostOptions.StepReviewStore</c>). Null: in memory only.</summary>
    public IStepReviewStore? StepReviewStore { get; set; }

    /// <summary>
    /// Where an oversized tool result's full text is saved (handed to <c>AgentHostOptions.ToolOutputs</c>). Null when the
    /// runtime was assembled without the composition root: the text is still bounded and the save failure named in the cut
    /// note.
    /// </summary>
    public IToolOutputStore? ToolOutputs { get; set; }

    /// <summary>
    /// The UTF-8 byte budget of one tool result kept inline (head plus tail) before its full text is saved. Read when a host
    /// is built (lives in <c>AgentOptions</c>), so a change applies to the next host rather than to the next request. Null
    /// keeps Core's default.
    /// </summary>
    public Func<int>? OutputInlineBytes { get; set; }

    /// <summary>
    /// The local review-comment tools (<c>review_comments</c>, <c>review_comment_resolve</c>), registered after the git
    /// tools for a repository session. Stateless across sessions like <see cref="Git"/>; empty without the composition root
    /// or without a review store. The read-only one passes through the policy's read-only rule, and the write one names no
    /// path, so the workspace boundary counts it as inside and neither needs a card.
    /// </summary>
    public IReadOnlyList<ITool> ReviewTools { get; set; } = [];

    /// <summary>
    /// The project registry, used once per host build to tell a general-area session (no git tools) from a repository
    /// one. Null without the composition root: every session is then treated as a repository session.
    /// </summary>
    public IProjectRegistry? Projects { get; set; }

    /// <summary>
    /// The workspace file and shell tools (<c>read</c>, <c>write</c>, <c>edit</c>, <c>patch</c>, <c>ls</c>, <c>find</c>,
    /// <c>grep</c>, <c>copy</c>, <c>move</c>, <c>delete</c>, <c>shell</c>) from <c>Forge.IO</c>. Stateless across
    /// sessions: every call takes the session's worktree from its <see cref="ToolContext"/>. Empty without the composition
    /// root, where an agent therefore cannot touch files at all. The read-only ones pass through the policy's read-only
    /// rule; <c>write</c>/<c>edit</c>/<c>patch</c>/<c>copy</c>/<c>move</c>/<c>delete</c> and <c>shell</c> (as
    /// <see cref="ToolSideEffect.Execute"/>) answer their own scope, so a call that names a path outside the workspace asks
    /// once and one that stays inside needs no card. All eleven are candidates for a <c>run_code</c> script's tool
    /// surface: direct-only ones (see <see cref="Forge.Core.Agents.ToolExposure"/>) stay offered directly and remain
    /// callable inside scripts for chains, while the rest move into the script catalog when <c>run_code</c> is active;
    /// each inner call goes through the same approval path a direct call does.
    /// </summary>
    public IReadOnlyList<ITool> FileTools { get; set; } = [];

    /// <summary>
    /// The repository map (<c>repo_map</c>): the directory skeleton, the build entry points and the file counts in one
    /// answer. Offered to every session that has file tools and — unlike the five language-server tools — needs no server to
    /// answer, because it reads the filesystem through the same walker and ignore rule as <c>ls</c>/<c>find</c>. Null when the
    /// runtime was assembled without the composition root, which then has no map to offer.
    /// <para>Kept apart from <see cref="FileTools"/> because that list is the fixed workspace file/shell contract the
    /// prompt permissions and <c>run_code</c>'s script surface name; the map is a separate read that uses the policy's
    /// direct (+ scriptable) placement rule (see <see cref="Forge.Core.Agents.ToolExposure"/>).</para>
    /// </summary>
    public ITool? RepoMap { get; set; }

    /// <summary>
    /// The code-intelligence tools (<c>file_symbols</c>, <c>find_symbol</c>, <c>find_references</c>), which ask the editor's
    /// language servers the questions a lexical search cannot answer. Empty without the composition root, or when the
    /// session's workspace has no language with a server at all — a tool that could only report "no server" is worse than no
    /// tool, because its definition is still bytes of the cached prefix.
    /// <para>Read when a host is built, like the spec tools: whether a workspace has a language server is a property of the
    /// workspace, and the definitions must not move under a running turn.</para>
    /// </summary>
    public Func<string?, IReadOnlyList<ITool>>? CodeTools { get; set; }

    /// <summary>
    /// The spec-graph tools (<c>spec_get</c>, <c>spec_graph</c>, <c>spec_search</c>, <c>spec_validate</c>, and the writing
    /// <c>spec_edit</c>). Stateless across sessions
    /// like <see cref="FileTools"/>: every call resolves the graph of its <see cref="ToolContext"/> directory, and the resolver
    /// caches one index per directory for the whole app. A host without specs gets only <c>spec_edit</c> and
    /// <c>spec_validate</c>; the <c>tools</c> page lists the family regardless, because its switch is global.
    /// </summary>
    public SpecTools SpecTools { get; set; } = new();

    // --- web tools (web_fetch / web_search) ---
    /// <summary>
    /// Produces the web tools when a session assembles its tool surface: <c>web_fetch</c> always, <c>web_search</c> only
    /// while a backend is configured with its key or URL. Called again at the start of every turn: when the names it
    /// returns differ from what the session's host holds, the external set is republished (otherwise nothing changes,
    /// so the prompt cache stays). Should be cheap and return shared instances. Null without the composition root: no web tools. Both
    /// are read-only and need no card - the workspace is the boundary, not the network.
    /// </summary>
    public Func<IReadOnlyList<ITool>>? WebTools { get; set; }
    // --- end web tools ---

    /// <summary>
    /// The MCP servers of the app; null when the runtime was assembled without the composition root, which then
    /// has no MCP tools at all. The catalog, the per-turn limit and the search tool all come from here.
    /// </summary>
    public Composition.McpServices? Mcp { get; set; }

    /// <summary>
    /// The <c>tools</c> section's four <c>run_code</c> dials (wave W14): the inner-call concurrency, the two result sizes and
    /// the visible-tool list. A lookup rather than a value because all four are settings, and every consumer reads them on
    /// use: the description states the numbers and the registry filters by the list, so a change reaches the next turn
    /// without rebuilding a session host. Null = <see cref="CodeModeSettings.Default"/>.
    /// </summary>
    public Func<CodeModeSettings>? CodeMode { get; set; }

    /// <summary>
    /// The router plugin tools and scripts use for their <c>host.tool_call</c> requests; each session registers its tool
    /// set and approval handler here when its host is built. Null without the composition root: nothing is registered.
    /// </summary>
    public SessionToolCallRouter? ToolRouter { get; set; }

    /// <summary>The shared verification engine: Spec/static audit and the layer test runner.</summary>
    public VerificationEngine? Verification { get; set; }

    /// <summary>The live effective verification policy for a workspace path; reread on every request/call.</summary>
    public Func<string, VerificationPolicy>? VerificationPolicy { get; set; }

    /// <summary>
    /// Names of the tools the user switched off in the Tools settings section; read before every turn and handed to
    /// <see cref="AgentHost.SetDisabledTools"/> (a no-op when unchanged). Null = no stored switch, in which case
    /// only <see cref="SubAgents"/>' switch can disable anything.
    /// </summary>
    public Func<IReadOnlyList<string>>? DisabledTools { get; set; }

    /// <summary>
    /// The four skill preferences (<c>preferences.skillImports</c>, <c>skillsDisabled</c>, <c>skillRootTypes</c>,
    /// <c>agentSkills</c>), read once when a session host is built: the discovered set, the root-type gate and the per-kind
    /// sets are baked into that host's prompt prefix and <c>skill</c> tool. A change applies to the next host or to a reload.
    /// Null = <see cref="Skills.SkillPreferences.Default"/>: only the workspace's, the user's and the product's own skills.
    /// </summary>
    public Func<Skills.SkillPreferences>? SkillSettings { get; set; }

    /// <summary>
    /// The user's global tool permission setting (the <c>tools</c> section's 「工作区授权 / 全部授权」); read on every approval
    /// evaluation, so a change reaches the next call of every running session. Null = <see cref="ToolPermissionMode.Workspace"/>.
    /// </summary>
    public Func<ToolPermissionMode>? ToolPermissionMode { get; set; }

    /// <summary>
    /// The <c>agents</c> section's two dials: how many agents of a session tree may run at once, and whether a session may
    /// spawn sub-agents at all. Read when a host is built and again before every turn, so a change reaches a running session
    /// from its next turn: a raised cap lets agents that are already queued start at once, a lower one only stops new ones
    /// from starting, and switching spawning off takes <c>spawn_agent</c> (and with it the Reviewer) out of the model's tool set while the control tools
    /// a parent already needs (steer, follow-up, stop) stay. Null = <see cref="SubAgentLimits.Default"/> (or
    /// a runtime assembled without the settings store).
    /// </summary>
    public Func<SubAgentLimits>? SubAgents { get; set; }

    /// <summary>
    /// The prompt-cache lifetime policy of a provider (<c>provider.promptCacheTtl</c>) handed to <see cref="AgentOptions.CacheTtl"/>:
    /// <c>"auto"</c>/null, <c>"5m"</c> or <c>"1h"</c>. A lookup rather than a value because the policy belongs to the provider the
    /// session is pointed at, and that can change between hosts.
    /// </summary>
    public Func<string?, string?>? PromptCacheTtl { get; set; }

    // --- compaction ---
    /// <summary>Effective input window of a model (the catalog's resolution chain); null = unknown, no automatic compaction.</summary>
    public Func<ModelSettings, int?>? ContextWindow { get; set; }

    /// <summary>
    /// The model's raw context window (<c>limit.context</c>, without the global default window), used to fit a summary
    /// request's output limit; null = unknown, fall back to <see cref="ContextWindow"/>.
    /// </summary>
    public Func<ModelSettings, int?>? ContextLimit { get; set; }

    /// <summary>Largest output of a model when its settings do not pin one; null = unknown (compaction assumes 32k).</summary>
    public Func<ModelSettings, int?>? MaxOutputTokens { get; set; }

    /// <summary>
    /// What a model accepts from the catalog, handed to <see cref="AgentOptions.ModelInputs"/>: a model known to take no
    /// image input receives a tool result's text instead of its pictures. A lookup rather than a value because the session
    /// can be pointed at another provider between hosts.
    /// </summary>
    public Func<ModelSettings, ModelInputs?>? ModelInputs { get; set; }

    /// <summary>
    /// Whether a model's Chat Completions route carries chronological system updates as native <c>system</c> role messages
    /// (the catalog/override <c>systemUpdates</c> capability), read per model.
    /// </summary>
    public Func<ModelSettings, bool>? NativeSystemUpdates { get; set; }

    /// <summary>Whether a model's route compacts natively (<c>compaction.type = native</c>), read per model.</summary>
    public Func<ModelSettings, bool>? NativeCompaction { get; set; }

    /// <summary>Host hook consulted before a compaction request is sent (OpenCode's <c>session.compaction</c>); null when none.</summary>
    public Func<CompactionHookRequest, CompactionHookResult?>? CompactionHook { get; set; }

    /// <summary>Host hook consulted before a title request is sent (OpenCode's <c>session.title</c>); null when none.</summary>
    public Func<TitleHookRequest, TitleHookResult?>? TitleHook { get; set; }

    /// <summary>Creates one ACP channel for this runtime's provider (tests inject a scripted peer here).</summary>
    internal Func<AcpSessionOptions, AcpChannel>? AcpChannelFactory { get; set; }

    /// <summary>Host override for compaction retry decisions (OpenCode's <c>session.retry</c>); null uses the built-in ModelRetry policy.</summary>
    public Func<CompactionRetryRequest, CompactionRetryDecision?>? CompactionRetry { get; set; }

    /// <summary>Opaque credential identity serving a model, used to scope provider-native compaction windows.</summary>
    public Func<ModelSettings, string?>? CredentialId { get; set; }

    /// <summary>Whether a provider's wire format carries a media type for a model, read per request.</summary>
    public Func<ModelSettings, string, bool>? WireCarriesMedia { get; set; }

    /// <summary>
    /// Whether tool results may send their images to the model (the <c>chat</c> settings switch), handed to
    /// <see cref="AgentOptions.SendToolImagesToModel"/> as the live lookup it is — the loop asks it before every request, so
    /// a flip applies from the next turn. Null means on.
    /// </summary>
    public Func<bool>? SendToolImages { get; set; }

    /// <summary>
    /// The <c>compaction</c> settings, read when a session's host is built, again before every turn and whenever
    /// <see cref="CompactionChanges"/> reports a save; null = the defaults (or the store's current value when only the store
    /// is set).
    /// </summary>
    public Func<CompactionSettings>? Compaction { get; set; }

    /// <summary>
    /// The settings store read again when a session resolves its host, so a file edit applies from the next turn without a
    /// restart. Null without the composition root.
    /// </summary>
    public CompactionSettingsStore? CompactionChanges { get; set; }

    /// <summary>The settings in force: <see cref="Compaction"/>, else the store's refreshed value, else the defaults.</summary>
    internal CompactionSettings CurrentCompaction()
    {
        CompactionChanges?.Refresh();
        return Compaction?.Invoke() ?? CompactionChanges?.Current ?? CompactionSettings.Default;
    }
    // --- end compaction ---

    public static string? UserDirectory()
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return string.IsNullOrEmpty(profile) ? null : Path.Combine(profile, ".forge");
    }
}
