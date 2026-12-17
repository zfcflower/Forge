using System.Diagnostics;
using System.Globalization;
using Forge.Abstractions;
using Forge.Abstractions.Logging;
using Forge.App.Approval;
using Forge.App.Git;
using Forge.Core.Agents;
using Forge.Core.Prompts;
using Forge.Core.Prompts.Templates;
using Forge.Core.Providers;
using Forge.Core.Storage;
using Forge.Core.Tools;
using Forge.Acp;
using Forge.HostClient;
using Forge.IO;
using Forge.IO.Antigravity;
using Forge.Mcp;
using Forge.Workspace;
using Forge.App.Logging;
using Forge.App.Localization;
using Forge.App.Providers;
using ZLogger;

namespace Forge.App.Agents;

/// <summary>Everything a session runtime needs from the composition root, shared by every session.</summary>
internal sealed record AgentRuntimeServices(
    Func<ModelSettings, IChatProvider> ProviderFactory,
    ExtensionHostClient? HostClient,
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

    /// <summary>
    /// The prompt template store. A session resolves a snapshot from it (for its worktree) when its agent host is built:
    /// the system slot and the agent kinds then stay fixed for that host. Null without the composition root: the
    /// compiled-in texts are used.
    /// </summary>
    public Prompts.PromptTemplateService? PromptTemplates { get; set; }

    /// <summary>Agent defaults resolved from settings.json; null when the runtime has no store.</summary>
    public Func<string, ModelSettings?>? AgentDefaults { get; set; }

    /// <summary>
    /// Sub-agent and review defaults resolved from settings.json (forge-app-settings R11): the chain of
    /// <see cref="AgentDefaults"/> plus the unavailable-model fallback and the thinking floor. Null when the runtime has no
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
    /// Where ACP provider sessions are continued (<c>provider_sessions</c>, forge-core-storage R5). The session store is the
    /// same <c>forge.db</c>; null when it does not implement the table (a test store), which keeps the continuation in memory.
    /// </summary>
    public IProviderSessionStore? ProviderSessions { get; set; }

    /// <summary>
    /// Commits a TODO step when the agent marks it done (handed to <c>AgentHostOptions.StepCommitter</c>). Null when the
    /// runtime was assembled without the composition root, : marking an item done then commits nothing.
    /// </summary>
    public IStepCommitter? StepCommitter { get; set; }

    /// <summary>The git side of the review pipeline (handed to <c>AgentHostOptions.Reviews</c>, which offers the review arguments). Null without the composition root: the session then has no review at all.</summary>
    public IReviewChangeSetSource? Reviews { get; set; }

    /// <summary>
    /// The git side of the step-completion gate (handed to <c>AgentHostOptions.StepChanges</c>): whether the session's
    /// worktree holds changes a step has to answer for. Null without the composition root, or in a runtime assembled without git: the
    /// gate then does not exist and marking a step done behaves as it did before the gate.
    /// </summary>
    public IStepChangeProbe? StepChanges { get; set; }

    /// <summary>The working tree's changed files (handed to <c>AgentHostOptions.WorkingTree</c>), read around every call that
    /// runs a command so the files it changed are pinned in the turn's evidence. Null = argument-named files only.</summary>
    public Forge.Core.Agents.IWorkingTreeChanges? WorkingTreeChanges { get; set; }

    /// <summary>The write journal (handed to <c>AgentHostOptions.SessionWrites</c>): the paths each session's own tool calls
    /// changed, recorded batch by batch so another session's concurrent edits in the shared worktree stay out of this
    /// session's commit scope, step gate and review narrowing. Null records nothing.</summary>
    public Forge.Core.Agents.ISessionWriteJournal? SessionWrites { get; set; }

    /// <summary>Snapshots the worktree around a model-spawned sub-agent run that can modify files (handed to
    /// <c>AgentHostOptions.SubAgentCheckpoint</c>), so background <c>Worker</c> edits stay in their parent's commit scope.
    /// Null skips child checkpointing.</summary>
    public Forge.Core.Agents.ISubAgentCheckpoint? SubAgentCheckpoint { get; set; }

    /// <summary>
    /// The Antigravity delegation (its installation, process runner and settings default), when this machine has the
    /// official <c>agy</c> CLI. Null = the tool is not offered and not listed: a tool that could only answer "not installed"
    /// costs its definition in every request's cached prefix.
    /// </summary>
    public AntigravityServices? Antigravity { get; set; }

    /// <summary>
    /// Whether completing a checklist step that changed code needs an approving review (<c>preferences.stepReviewRequired</c>),
    /// read on every attempt by the step gate. Null = on.
    /// </summary>
    public Func<bool>? StepReviewRequired { get; set; }

    /// <summary>
    /// Whether a plan's steps need the user's approval of the plan (<c>preferences.planApprovalRequired</c>),
    /// read on every attempt. Null = off.
    /// </summary>
    public Func<bool>? PlanApprovalRequired { get; set; }

    /// <summary>
    /// Whether the agent is offered the review arguments of <c>spawn_agent</c> (<c>preferences.reviewToolEnabled</c>). Read when
    /// a host is built, like the other tool-set decisions: the tool definition is bytes of the cached prefix. Without them the
    /// step gate goes too (a gate would ask for a verdict nothing could earn), but the review pipeline stays: the Reviewer kind
    /// still reviews the branch, the panel still reviews a step and a person still approves one. Null = on.
    /// </summary>
    public Func<bool>? ReviewToolEnabled { get; set; }

    /// <summary>The auto-fix loop settings (<c>preferences.reviewAutoFix</c>, <c>reviewAutoFixMaxRounds</c>), read on every review result. Null = defaults.</summary>
    public Func<ReviewFixPolicy>? ReviewFix { get; set; }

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

    /// <summary>
    /// What the step completion gate reads the step's unresolved blocking review findings from (handed to
    /// <c>AgentHostOptions.ReviewFindings</c>). Null: this condition does not exist and the gate answers as it did before
    /// findings were stored.
    /// </summary>
    public Forge.Core.Tools.IReviewFindings? ReviewFindings { get; set; }

    /// <summary>
    /// Where the review pipeline stores the reviewer's structured findings (handed to
    /// <c>AgentHostOptions.ReviewFindingWriter</c>), so each one reaches the review panel and the gate. Null: findings are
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
    /// The per-turn state-facts ledger (handed to <c>AgentHostOptions.TurnLedger</c>): one row per task turn and the
    /// <c>evidence_receipt</c> tool, and the model's history is rebuilt from it. Null without the composition root: the
    /// session's turns then leave no ledger rows. Either way the prompt prefix carries no ledger section.
    /// </summary>
    public ITurnLedgerStore? TurnLedger { get; set; }

    /// <summary>
    /// Where oversized tool output is stored (handed to <c>AgentHostOptions.Artifacts</c>, which also adds the tool that
    /// reads it back). Null when the runtime was assembled without the composition root: output then stays inline.
    /// </summary>
    public IArtifactStore? Artifacts { get; set; }

    /// <summary>
    /// How much of one tool result stays inline before the rest is stored as an artifact, and how much preview the model
    /// still sees. Read when a host is built (both live in <c>AgentOptions</c>), so a change applies to the next host rather
    /// than to the next request. Null keeps Core's defaults.
    /// </summary>
    public Func<(int Threshold, int Preview)>? ArtifactLimits { get; set; }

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
    /// The workspace file and shell tools (<c>read</c>, <c>write</c>, <c>edit</c>, <c>ls</c>, <c>find</c>, <c>grep</c>,
    /// <c>shell</c>) from <c>Forge.IO</c>. Stateless across sessions: every call takes the session's worktree from its
    /// <see cref="ToolContext"/>. Empty without the composition root, where an agent therefore cannot touch files at all. The read-only
    /// ones pass through the policy's read-only rule; <c>write</c>/<c>edit</c>/<c>copy</c>/<c>move</c>/<c>delete</c> and <c>shell</c>
    /// (as <see cref="ToolSideEffect.Execute"/>) answer their own scope, so a call that names a path outside the workspace asks
    /// once and one that stays inside needs no card. All ten are the file half of a <c>run_code</c> script's tool surface
    /// (full Code Mode): a script may call every one its own agent holds, and each inner call goes through the same
    /// approval path a direct call does, so reaching a writer or <c>shell</c> from a script grants nothing new.
    /// </summary>
    public IReadOnlyList<ITool> FileTools { get; set; } = [];

    /// <summary>
    /// The repository map (<c>repo_map</c>): the directory skeleton, the build entry points and the file counts in one
    /// answer. Offered to every session that has file tools and — unlike the five language-server tools — needs no server to
    /// answer, because it reads the filesystem through the same walker and ignore rule as <c>ls</c>/<c>find</c>. Null when the
    /// runtime was assembled without the composition root, which then has no map to offer.
    /// <para>Kept apart from <see cref="FileTools"/> because that list is the ten-tool contract the prompt whitelist,
    /// <c>run_code</c>'s always-direct set and the published tool array all name exactly; a map that ends the step adds a
    /// tenth-and-a-half name there without being a file operation.</para>
    /// </summary>
    public ITool? RepoMap { get; set; }

    /// <summary>
    /// The five code-intelligence tools (<c>file_outline</c>, <c>find_symbol</c>, <c>hover</c>, <c>goto_definition</c>,
    /// <c>find_references</c>), which ask the editor's language servers the questions a lexical search
    /// cannot answer. Empty without the composition root, or when the session's workspace has no language with a server at
    /// all — a tool that could only report "no server" is worse than no tool, because its definition is still bytes of the
    /// cached prefix.
    /// <para>Read when a host is built, like the spec tools: whether a workspace has a language server is a property of the
    /// workspace, and the five definitions must not move under a running turn.</para>
    /// </summary>
    public Func<string?, IReadOnlyList<ITool>>? CodeTools { get; set; }

    /// <summary>
    /// The spec-graph tools (<c>spec_get</c>, <c>spec_graph</c>, <c>spec_validate</c>), all read-only. Stateless across sessions
    /// like <see cref="FileTools"/>: every call resolves the graph of its <see cref="ToolContext"/> directory, and the resolver
    /// caches one index per directory for the whole app. Handed to a host only while the session's workspace has specs (or the
    /// orchestration is on); the <c>tools</c> page lists it regardless, because its switch is global.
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
    /// The router the extension host client uses for plugin and workflow <c>host.tool_call</c>; each session registers its
    /// tool set and approval handler here when its host is built. Null without the composition root: nothing is registered.
    /// </summary>
    public SessionToolCallRouter? ToolRouter { get; set; }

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

    // --- compaction (feature B) ---
    /// <summary>Effective context window of a model (the catalog's resolution chain); null = unknown, no automatic compaction.</summary>
    public Func<ModelSettings, int?>? ContextWindow { get; set; }

    /// <summary>Largest output of a model when its settings do not pin one; null = unknown (the reserve is then 20% of the window).</summary>
    public Func<ModelSettings, int?>? MaxOutputTokens { get; set; }

    /// <summary>
    /// The output cap a request for the model is really sent with, when the protocol always carries one — the catalogue's
    /// limit with the adapter's own thinking lift applied. Compaction's output reserve has to be this figure, otherwise a
    /// trigger line can sit above the request's real prompt limit. Null = the protocol sends no cap unless the model pins one.
    /// </summary>
    public Func<ModelSettings, int?>? WireMaxOutputTokens { get; set; }

    /// <summary>
    /// What a model accepts from the catalog, handed to <see cref="AgentOptions.ModelInputs"/>: a model known to take no
    /// image input receives a tool result's text instead of its pictures. A lookup rather than a value because the session
    /// can be pointed at another provider between hosts.
    /// </summary>
    public Func<ModelSettings, ModelInputs?>? ModelInputs { get; set; }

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
    /// The settings store whose <see cref="CompactionSettingsStore.Changed"/> makes every live session re-apply the settings
    /// to its host at once, so a running turn uses them from its next model request. Null without the composition root that does not care.
    /// </summary>
    public CompactionSettingsStore? CompactionChanges { get; set; }

    /// <summary>The settings in force: <see cref="Compaction"/>, else the store's current value, else the defaults.</summary>
    internal CompactionSettings CurrentCompaction() =>
        Compaction?.Invoke() ?? CompactionChanges?.Current ?? CompactionSettings.Default;
    // --- end compaction ---

    public static string? UserDirectory()
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return string.IsNullOrEmpty(profile) ? null : Path.Combine(profile, ".forge");
    }
}

/// <summary>
/// One main session's agent runtime. The <see cref="AgentHost"/> is built once, from the tool surface the extension host
/// has registered at that moment, and reused because the root <see cref="AgentInstance"/> carries the conversation
/// history. A session that already has stored messages is resumed through <see cref="AgentHost.ResumeRootAsync"/>, so a
/// reopened or restarted session continues with its context.
/// </summary>
internal sealed class SessionRuntime : IDisposable, ISessionToolScope, IAgentSessionScope
{
    private readonly AgentRuntimeServices services;
    private readonly Lock gate = new();
    private AgentHost? host;
    private AgentInstance? root;
    private AgentInstance? activeRoot;
    private RootCounters turnBaseline = RootCounters.None;

    /// <summary>
    /// Which session's tab owns each agent, by agent id: the root session's id for the root and everything it spawned, a
    /// user-driven session's id for its own instance and the children that one spawned. Filled from the events themselves (every
    /// start names its parent), which is the only place both kinds of run pass through. Guarded by <see cref="gate"/>.
    /// </summary>
    private readonly Dictionary<string, string> agentOwners = new(StringComparer.Ordinal);

    /// <summary>
    /// The event funnel of every session this runtime serves, by session id: a tab registers its own on attach and withdraws it
    /// when it goes away, so an event never outlives the view that draws it (invoking a released view model is a leak, and a
    /// crash once it has released its images and instruments). Guarded by <see cref="gate"/>.
    /// </summary>
    private readonly Dictionary<string, Action<AgentEvent>> sinks = new(StringComparer.Ordinal);

    private AgentDefinition? rootDefinition;

    /// <summary>The orchestration block of the host being built; empty when the default orchestration is off or has no router.</summary>
    private string orchestration = string.Empty;

    /// <summary>
    /// Whether the read-only spec tools are offered to this host: decided once per host build (the tool definitions are bytes
    /// of the cached prefix), true when the orchestration is on or the workspace already holds specs with an id.
    /// </summary>
    private bool specToolsOn;

    /// <summary>False for a general-area session: its folder lives inside the shared General repository, so git tools would show every general session's changes at once.</summary>
    private bool gitToolsOn = true;

    /// <summary>The prompt layers of the host being built, kept so the resource window can size them.</summary>
    private PromptLayers? builtLayers;

    /// <summary>The files those layers and the system slot's override were read from, kept for the resource window's links.</summary>
    private PromptSourceFiles promptFiles = PromptSourceFiles.Empty;

    /// <summary>The orchestration block split into the parts it is composed of, kept so the window can list the skills it names.</summary>
    private OrchestrationBreakdown orchestrationBreakdown = OrchestrationBreakdown.Empty;

    /// <summary>The model a default root runs on, kept so the decorated root definition is the same agent as the undecorated one.</summary>
    private ModelSettings rootModel;

    /// <summary>The <c>skill</c> tool of this session; one instance, the snapshot it reads is replaced by every host build.</summary>
    private SkillTool? skillTool;

    /// <summary>
    /// The skills of the host being built (discovered - disabled - gated), kept for the index, the decorating of agent kinds and
    /// the <c>skill</c> tool. One snapshot per host: the names may not move under a running turn, and the tool has to answer
    /// from the same set the index was built from.
    /// </summary>
    private Skills.SkillSnapshot? skillSnapshot;

    /// <summary>The enabled skills the composer offers before the first host build exists (see <see cref="ComposerSkills"/>).</summary>
    private IReadOnlyList<Services.SlashEntry>? preHostSkills;
    private bool rootStale;
    private List<Interjection>? undelivered;
    private SessionApprovalHandler? approvalHandler;
    private SessionQuestionHandler? questionHandler;
    private AgentHost? builtHost;

    /// <summary>
    /// This session's Antigravity conversation, built on the first host that offers the tool and released with the session.
    /// It lives outside the host on purpose: a rebuilt host (prompt reload) must keep the conversation and its cache.
    /// </summary>
    private AntigravityChannel? antigravityChannel;
    private AcpChannel? acpChannel;
    private string? acpProviderId;
    private ExtensionHostClient? listenedClient;

    /// <summary>
    /// The decorated kind definitions the current host runs, with the refresh that applies a settings-page model change to them
    /// (the base it compares against is what the host actually received, so a value changed twice is applied twice).
    /// </summary>
    private AgentModelRefresh? builtAgentModelRefresh;

    /// <summary>
    /// The kinds whose model comes from the settings page (`ModelSettings("default", …)` in their template), with the template
    /// id the defaults are keyed by and whether the template pinned its thinking step. Read by <see cref="RefreshAgentModels"/>.
    /// </summary>
    private IReadOnlyDictionary<string, AgentModelDefault>? builtAgentModelRules;

    /// <summary>Watches the files the prompt snapshot was built from; replaced by every host build.</summary>
    private PromptSourceWatcher? promptWatcher;

    /// <summary>True once a prompt source changed after the current host's snapshot; cleared by <see cref="HotReloadPrompts"/>.</summary>
    private bool promptsStale;

    /// <summary>A hot reload was asked for: the next turn builds a fresh host (new snapshot) and resumes the root from the store.</summary>
    private bool reloadPending;

    /// <summary>
    /// The one recovery of continuable sub-agents this runtime does, not one per rebuilt host. It is a task rather than a flag
    /// because two callers resolve the host at the same time (a turn and an automation) and the second must wait for the first
    /// instead of spawning past a half-restored pool - an order that would hand out an id a stored child still holds.
    /// </summary>
    private Task? subAgentsRestore;

    /// <summary>The host <see cref="subAgentsRestore"/> recovered into: a rebuild newer than that task gets its own.</summary>
    private AgentHost? restoredHost;

    /// <summary>The rebuild a reload asked for has read the sources and armed its watcher: an edit from here on is real, even while the root agent is still being resumed.</summary>
    private bool reloadBuilt;

    /// <summary>Children started outside a turn (<see cref="SpawnChildAsync"/>) that are still running; they hold the host like a turn does.</summary>
    private int outsideChildren;
    private CompactionSettings? appliedCompaction;
    // Built eagerly / published once: the turn thread (RefreshMcpTools) and a tool thread (the search callback) both reach them,
    // and a second exposure instance created by a race would silently drop the pins the other one holds.
    private readonly McpToolExposure mcpExposure = new();
    private McpToolSearchTool? mcpSearchTool;
    private string mcpFocus = string.Empty;

    /// <summary>
    /// A tool-surface change arrived while something ran on the host (<see cref="ToolSurfaceBusy"/>): the external tools are
    /// bytes of the cached prompt prefix, so the change is applied at the next turn start (<see cref="ApplyStaleTools"/>).
    /// Guarded by <see cref="gate"/>.
    /// </summary>
    private bool toolsStale;

    /// <summary>The sub-agent cap last handed to the host; an unchanged value never touches it. Guarded by <see cref="gate"/>.</summary>
    private int appliedMaxParallel = SubAgentLimits.DefaultParallel;
    private bool disposed;

    // Sub-agent sessions aliased to this runtime in the router, by child agent id. Guarded by gate.
    private readonly Dictionary<string, string> childSessions = new(StringComparer.Ordinal);

    /// <summary>
    /// The user-driven child sessions of this root (forge-app "Agent 会话的界面与接线"), by session id, with the name their
    /// cards show. Guarded by gate; entries stay for the life of the runtime so a released runtime can withdraw every card.
    /// </summary>
    private readonly Dictionary<string, string> userChildren = new(StringComparer.Ordinal);

    /// <summary>
    /// The user-driven run of this runtime the current flow belongs to. An <see cref="AsyncLocal{T}"/> because an
    /// <c>ApprovalRequest</c> names no session and a child's run shares the root's host; the value is set around that run only,
    /// so the root's own turn and a model-spawned child's run keep asking under the root. One per runtime, so a flow that
    /// reaches another session's tools is never mistaken for one of those sessions' runs.
    /// </summary>
    private readonly AsyncLocal<UserChildRun?> currentUserChild = new();

    /// <summary>One user-driven run on its way; the session id arrives with the run's own <see cref="AgentSubAgentStarted"/>.</summary>
    private sealed class UserChildRun
    {
        public string? SessionId;
    }

    /// <summary>
    /// The trailing line each request carries, keyed by agent id: the view that answers for an instance installs its own
    /// provider (the root tab for the root, an agent-session tab for its child), so a sub-agent never gets the root's suffix
    /// and an agent session is remembered as unnamed just like its root. Null - the list is empty - appends nothing.
    /// </summary>
    private readonly List<(object Owner, Func<string, string?> Text)> dynamicContexts = [];

    /// <summary>
    /// Who named this session's title, as the store last accepted it: null until the first write, then the derived
    /// placeholder or the model's own name. Kept here because a write lands mid-turn and the <see cref="Session"/> snapshot
    /// the runtime was built from does not change with it.
    /// </summary>
    private string? titleSource;

    /// <summary>
    /// The session ids whose turn may still name them: only the turn that starts the session's first user message, so each
    /// session is named once and a reopened one never again. Keyed by session id because one runtime hosts a root and the
    /// user-driven sessions under it - the model of a child names that child, never the root.
    /// </summary>
    private readonly HashSet<string> namingWindows = new(StringComparer.Ordinal);

    /// <summary>
    /// The agent kind of each running child session, by session id: the name a child's model writes carries the kind after
    /// it (<c>SessionTitles.Name</c>), the same kind its row and tab already show.
    /// </summary>
    private readonly Dictionary<string, string> sessionKinds = new(StringComparer.Ordinal);

    /// <summary>
    /// Naming nudges already sent for each open child window, by session id: the same two-request cap the root's own tab
    /// keeps, spent only while the window is open and dropped when it closes.
    /// </summary>
    private readonly Dictionary<string, int> childNamingNudges = new(StringComparer.Ordinal);

    /// <summary>
    /// The name a session is now called, which session it was, and who wrote it (<c>derived</c> placeholder or <c>agent</c>),
    /// raised after the store accepted it. The shell relabels its tab and tree row from this; a write the store refused raises
    /// nothing.
    /// </summary>
    public event Action<string, string, string>? TitleNamed;

    public SessionRuntime(AgentRuntimeServices services, SessionInfo session)
    {
        this.services = services;
        Session = session;
        titleSource = session.TitleSource;
        rootModel = services.Model;
        if (services.CompactionChanges is { } changes)
        {
            changes.Changed += OnCompactionChanged;
        }

    }

    public SessionInfo Session { get; }

    public string SessionId => Session.Id;

    /// <summary>
    /// The <c>settings.json</c> per-agent defaults this runtime's hosts resolve a kind's model with, so a view that has to show
    /// the same model (the composer's agent chip) reads it through the one source instead of a second store. Null without the
    /// composition root, exactly like <see cref="AgentRuntimeServices.AgentDefaults"/>.
    /// </summary>
    internal Func<string, ModelSettings?>? AgentDefaults => services.AgentDefaults;

    /// <summary>Control surface over this host's live sub-agents; null until the host is built.</summary>
    public ISubAgentControl? SubAgentControl
    {
        get
        {
            lock (gate)
            {
                return host?.SubAgentControl;
            }
        }
    }

    /// <summary>Sub-agent sessions this session spawned, ordered by last activity.</summary>
    public Task<IReadOnlyList<SessionInfo>> QueryChildrenAsync(CancellationToken ct) =>
        QueryChildrenAsync(SessionId, ct);

    /// <summary>Sub-agent sessions of any session, so a restored tree can descend below its direct children.</summary>
    public Task<IReadOnlyList<SessionInfo>> QueryChildrenAsync(string parentSessionId, CancellationToken ct) =>
        services.Catalog.QueryAsync(new SessionQuery { ParentSessionId = parentSessionId }, ct);

    public Task RunTurnAsync(string userText, Action<AgentEvent> sink, CancellationToken ct) =>
        RunTurnAsync(userText, [], sink, ct);

    /// <summary>
    /// Writes the placeholder title a turn's first user message describes, unless someone named the session first - the store
    /// decides that, so a rename landing mid-turn wins. Nothing usable in the text (an attachment-only send, a pasted stack
    /// trace) writes nothing and the creation default stays.
    /// </summary>
    public async Task DeriveTitleAsync(string firstUserText, CancellationToken ct)
    {
        if (Volatile.Read(ref titleSource) is not null || SessionTitles.Derive(firstUserText) is not { } title)
        {
            return;
        }

        await TryWriteTitleAsync(SessionId, title, SessionTitleSource.Derived, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// A title someone else wrote - a person through the rename dialog - so a later turn does not try the placeholder again.
    /// The runtime keeps its own copy because the <see cref="Session"/> snapshot it was built from never changes with a write.
    /// </summary>
    public void NoteNamed(string source) => Volatile.Write(ref titleSource, source);

    /// <summary>True while the turn now running may still write the model's name for this runtime's own session.</summary>
    internal bool CanName => CanNameSession(SessionId);

    /// <summary>True while a turn of <paramref name="sessionId"/> may still write the model's name (its window is open).</summary>
    internal bool CanNameSession(string sessionId)
    {
        lock (gate)
        {
            return namingWindows.Contains(sessionId);
        }
    }

    /// <summary>
    /// Opens one session's naming window for the turn about to run: only that session's first turn may call it (the caller
    /// has already read the store), and the window closes with the turn whatever became of it.
    /// </summary>
    internal void OpenNamingWindow(string sessionId)
    {
        lock (gate)
        {
            if (!disposed)
            {
                namingWindows.Add(sessionId);
                childNamingNudges.Remove(sessionId);
            }
        }
    }

    /// <summary>Closes one session's naming window: the turn it belonged to has ended.</summary>
    internal void CloseNamingWindow(string sessionId)
    {
        lock (gate)
        {
            namingWindows.Remove(sessionId);
            childNamingNudges.Remove(sessionId);
        }
    }

    /// <summary>
    /// Installs the trailing line one view answers with, replacing its previous one: a view registers once when it starts showing
    /// something and clears on dispose. The agent id arrives per request, so a provider answers only for the instances it knows
    /// (the root's answer is not the child's, and a sub-agent's is neither).
    /// </summary>
    internal void SetDynamicContext(object owner, Func<string, string?> text)
    {
        lock (gate)
        {
            dynamicContexts.RemoveAll(entry => ReferenceEquals(entry.Owner, owner));
            dynamicContexts.Add((owner, text));
        }
    }

    /// <summary>Withdraws the line <paramref name="owner"/> installed; a disposed view must not answer a request.</summary>
    internal void ClearDynamicContext(object owner)
    {
        lock (gate)
        {
            dynamicContexts.RemoveAll(entry => ReferenceEquals(entry.Owner, owner));
        }
    }

    /// <summary>
    /// The trailing text one request carries: the first registered provider that answers for that agent id, else the naming
    /// line a model-spawned child's own open window owes it (its tab does not exist to answer).
    /// </summary>
    internal string? DynamicContext(string agentId)
    {
        (object Owner, Func<string, string?> Text)[] snapshot;
        lock (gate)
        {
            snapshot = [.. dynamicContexts];
        }

        foreach (var entry in snapshot)
        {
            if (entry.Text(agentId) is { Length: > 0 } line)
            {
                return line;
            }
        }

        return ChildNamingNudge(agentId);
    }

    /// <summary>
    /// The naming line a model-spawned child's request carries while its first run holds the window: the same cue the root
    /// and a user-driven session get, capped at two requests per run. A user-driven session's own tab answers for its
    /// instance, so only model-spawned children (the ones with no tab of their own) come here.
    /// </summary>
    private string? ChildNamingNudge(string agentId)
    {
        lock (gate)
        {
            if (!childSessions.TryGetValue(agentId, out var sessionId)
                || userChildren.ContainsKey(sessionId)
                || !namingWindows.Contains(sessionId))
            {
                return null;
            }

            var sent = childNamingNudges.GetValueOrDefault(sessionId);
            if (sent >= 2)
            {
                return null;
            }

            childNamingNudges[sessionId] = sent + 1;
        }

        return SessionTitles.Nudge(null);
    }

    /// <summary>
    /// The <c>set_title</c> seam: the name the model asked for, cut to one tab label (with the agent kind appended when the
    /// session has one) and written only for a session whose naming window is open - its first turn, and only while nobody
    /// else named it (the store decides that). Null when nothing was written.
    /// </summary>
    private async ValueTask<string?> NameSessionAsync(string sessionId, string title, CancellationToken ct)
    {
        if (!CanNameSession(sessionId) || SessionTitles.Name(title, KindOf(sessionId)) is not { } name)
        {
            return null;
        }

        return await TryWriteTitleAsync(sessionId, name, SessionTitleSource.Agent, ct).ConfigureAwait(false) ? name : null;
    }

    /// <summary>
    /// The agent kind a session is named after, or null for a root session that is no kind of agent: a running child's kind
    /// comes from its start event (user-driven sessions and model-spawned children alike), the root's from its own row.
    /// </summary>
    private string? KindOf(string sessionId)
    {
        lock (gate)
        {
            if (sessionKinds.TryGetValue(sessionId, out var kind))
            {
                return kind;
            }
        }

        return string.Equals(sessionId, SessionId, StringComparison.Ordinal) ? Session.AgentKind : null;
    }

    /// <summary>True while the title is still the creation default or the placeholder derived from the first message.</summary>
    private bool IsReplaceableTitle => Volatile.Read(ref titleSource) is null or SessionTitleSource.Derived;

    private async ValueTask<bool> TryWriteTitleAsync(string sessionId, string title, string source, CancellationToken ct)
    {
        var applied = await services.Catalog.TryTitleAsync(sessionId, title, source, ct).ConfigureAwait(false);
        if (applied)
        {
            // The runtime's own copy tracks the root's title only: a child's name is read back from the store when its tab is
            // rebuilt, and the placeholder is never derived for a child.
            if (string.Equals(sessionId, SessionId, StringComparison.Ordinal))
            {
                Volatile.Write(ref titleSource, source);
            }

            // A name that landed settles the window: the remaining requests of the same turn are not asked again (the store
            // would refuse them anyway, but the nudge would still ride every request up to the cap). A child's approval and
            // question cards carry the same name, so the runtime's own registry follows it here.
            CloseNamingWindow(sessionId);
            RenameUserChild(sessionId, title);
            TitleNamed?.Invoke(sessionId, title, source);
        }

        return applied;
    }

    /// <summary>
    /// Runs one user turn whose message is <paramref name="userText"/> followed by <paramref name="attachments"/> (images,
    /// files, inlined text files). The text may be empty only when at least one attachment is present.
    /// </summary>
    /// <param name="deriveTitle">Whether this turn's text may write the placeholder title. A user's message may; an automation
    /// turn may not - its session carries the automation's own name and was not created by a person typing a request.</param>
    /// <param name="turnSequence">The number this turn already owns - the one its checkpoint and metrics row are keyed by.
    /// Null when the caller allocated none, and the loop then takes the store's own next number.</param>
    /// <param name="turnNote">
    /// One instruction for this turn only - the mention directive of a message that pointed at another session. It rides the
    /// turn's requests as the last user message (out of the provider's cached prefix) and is never stored; the loop clears it
    /// when the turn ends.
    /// </param>
    public async Task RunTurnAsync(
        string userText,
        IReadOnlyList<ContentBlock> attachments,
        Action<AgentEvent> sink,
        CancellationToken ct,
        bool deriveTitle = true,
        long? turnSequence = null,
        string? turnNote = null,
        bool receiptTurn = false)
    {
        ArgumentNullException.ThrowIfNull(userText);
        ArgumentNullException.ThrowIfNull(attachments);
        if (attachments.Count == 0)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(userText);
        }

        ArgumentNullException.ThrowIfNull(sink);

        // The fallback baseline, in place before this turn's first await and before it resolves its own instance: naming the
        // session, reading its window or resolving the root can still fail or be cancelled, and measuring against what the
        // runtime already held is what stops such a zero-write turn from naming a message it never wrote - an idle delivery
        // may have appended to that instance since the previous turn. A resolved turn overwrites it below.
        var held = ReadRootCounters();
        lock (gate)
        {
            turnBaseline = held;
        }

        var message = UserMessage(userText, attachments);

        // This tab's funnel, registered by the session id its events are owned under: a background child outlives this turn, and
        // its events must find the tab after the turn's own channel is gone.
        SetSessionSink(SessionId, sink);

        // The first user message of an unnamed session is what its placeholder title describes: written here, before the host
        // is resolved, so the tab and the tree row already read as the task while the model streams its first token. A session
        // someone already named is left alone, and a message with nothing usable in it keeps the creation default.
        if (deriveTitle)
        {
            // The orchestration directive travels at the head of the message; the label describes what the person asked for,
            // not the instruction the composer wrapped around it.
            await DeriveTitleAsync(OrchestrationDirective.Strip(userText), ct).ConfigureAwait(false);
        }

        // Opened here, after the first await, so the caller's own flow does not inherit it (see ForgeLog.Scope): from this
        // point everything this turn logs — on the UI thread, across awaits, from the Core loop and every tool it runs —
        // carries the session it belongs to as a column of its own.
        using var turnScope = ForgeLog.Scope(SessionId);

        // set_title has one window: the turn that starts this session's first user message. The store says whether that turn
        // ever started, asked again every turn so a first turn that never wrote a message (cancelled, or failed before the
        // user turn landed) leaves the window open - and a session reopened after it already holds a message is neither named
        // nor nudged again. An automation turn never opens the window: the automation named the session.
        if (deriveTitle
            && IsReplaceableTitle
            && await services.Store.LastSeqAsync(SessionId, ct).ConfigureAwait(false) == 0)
        {
            OpenNamingWindow(SessionId);
        }

        // What this request is about decides which MCP tools are offered (see RefreshMcpTools); it is read when the tool
        // surface is refreshed at the start of the turn and never stored. A receipt keeps the previous focus: the other session's
        // answer is not this session's subject, and letting it pick a different MCP subset would rewrite the tools block - and with
        // it the cached prefix - once more.
        if (!receiptTurn)
        {
            Volatile.Write(ref mcpFocus, userText);
        }

        // The turn's own baseline replaces the fallback the moment its instance exists: sampled here, on the instance this
        // turn resolved and before it wrote anything, it is both what the row is differenced against and the position the
        // row may name. The view cannot supply it: on the first turn of a runtime (a reopened tab, a fresh session) there
        // is no instance yet, and the first turn after a rebuild (a model, agent or step switch) has another one - either
        // way the identity proof never held, so those rows stayed positionless and read "—" on every replay.
        // A host that is still starting decides where the work tools are offered: wait for it briefly, so the turn's first
        // request is sent with the surface it will keep instead of switching (and breaking the prompt cache) mid-turn.
        await WaitForScriptHostAsync(ct).ConfigureAwait(false);
        var (agentHost, agent) = await Task.Run(() => ResolveAsync(), ct).ConfigureAwait(false);
        var (baselineUsage, baselineStream) = agent.ReadCounters();
        // Set fresh on every turn, null included: an instance lives across turns, and a turn the caller did not number must
        // not inherit the previous turn's number (it would settle on that turn's ledger row).
        agent.TurnSequence = turnSequence;
        agent.TurnNote = turnNote;
        agent.ReceiptTurn = receiptTurn;
        lock (gate)
        {
            activeRoot = agent;
            turnBaseline = new RootCounters(baselineUsage, baselineStream, agent, agent.LastPersistedSeq);
        }

        // Two root or user-driven sessions can share this worktree; register this turn so each request's dynamic tail can say
        // so. A model-spawned child never passes here (AgentHost runs it), which is right: its edits are its parent's turn.
        var worktreeKey = OccupancyKey.Compute(Session.WorktreePath, Session.WorkspacePath);
        WorktreeActivity.Enter(worktreeKey, SessionId, Session.Title);
        try
        {
            await Task.Run(
                    async () =>
                    {
                        await foreach (var value in agentHost.RunAsync(agent, message, ct).ConfigureAwait(false))
                        {
                            TrackSubAgent(value);
                            sink(value);
                        }
                    },
                    CancellationToken.None)
                .ConfigureAwait(false);
        }
        finally
        {
            WorktreeActivity.Leave(worktreeKey, SessionId);
            // The window belongs to the turn that is ending, whatever became of it: the next turn asks the store again.
            CloseNamingWindow(SessionId);
            // Interject and this hand-back share the lock, so a message is either delivered by the loop or handed back.
            lock (gate)
            {
                activeRoot = null;
                var left = agent.TakeInterjections();
                if (left.Count > 0)
                {
                    (undelivered ??= []).AddRange(left);
                }
            }
        }
    }

    /// <summary>The user message of a turn: the text block (when there is text), then the attachments in attaching order.</summary>
    internal static ChatMessage UserMessage(string text, IReadOnlyList<ContentBlock> attachments)
    {
        if (attachments.Count == 0)
        {
            return ChatMessage.User(text);
        }

        return new ChatMessage(MessageRole.User, UserContent(text, attachments));
    }

    private static List<ContentBlock> UserContent(string text, IReadOnlyList<ContentBlock> attachments)
    {
        var content = new List<ContentBlock>(attachments.Count + 1);
        if (!string.IsNullOrWhiteSpace(text))
        {
            content.Add(new TextBlock(text));
        }

        content.AddRange(attachments);
        return content;
    }

    /// <summary>
    /// Starts one review of a checklist step outside a turn (forge-core <see cref="ReviewStarter"/>): the Reviewer reads the
    /// step's change set in the background and its report reaches this session as a reply, exactly as the one a model's
    /// Reviewer spawn leaves behind - no turn is started, nothing is queued, and the caller gets the three
    /// answers <see cref="ReviewStartResult"/> has.
    /// <para>The session's host is resolved first, building it (and resuming the root) when no turn has needed it yet - the
    /// same entry the automations use. A runtime that is gone answers <see cref="ReviewStartResult.Refused(string)"/> rather
    /// than throwing into a button's click handler.</para>
    /// </summary>
    /// <summary>
    /// The host's own re-review of a step whose fix was just committed (<c>reviewAutoRereview</c>): the same runner a person's
    /// press starts, no turn, and the host decides whether a review is owed. False when this session cannot review at all or
    /// nothing needed one.
    /// </summary>
    public async Task<bool> StartAutoRereviewAsync(string stepId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(stepId) || string.IsNullOrWhiteSpace(Session.WorkspacePath))
        {
            return false;
        }

        Interlocked.Increment(ref outsideChildren);
        try
        {
            AgentHost host;
            try
            {
                host = await ResolveHostAsync(ct).ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
                return false;
            }

            return await host
                .StartAutoRereviewAsync(SessionId, Session.WorkspacePath, stepId, ct)
                .ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Decrement(ref outsideChildren);
        }
    }

    public async Task<ReviewStartResult> StartStepReviewAsync(string stepId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(stepId))
        {
            return ReviewStartResult.Refused("The review names no checklist step.");
        }

        if (Session.WorkspacePath is not { Length: > 0 } workingDirectory)
        {
            return ReviewStartResult.Refused("The session has no working directory, so there is nothing to review.");
        }

        // Counted before the host is resolved, exactly like SpawnChildAsync: the reviewer asks for approvals in the background,
        // so a prompt reload must not swap the host (and dispose its approval handlers) while it is being started. Once it is
        // running, the host's own live-sub-agent count keeps the reload off for as long as it reads.
        Interlocked.Increment(ref outsideChildren);

        try
        {
            AgentHost? live;
            try
            {
                live = await ResolveHostAsync(ct).ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
                live = null;
            }

            return live is null
                ? ReviewStartResult.Refused("This session's agent runtime is gone, so no reviewer can be started for it.")
                : await live.StartReviewAsync(SessionId, workingDirectory, stepId, ct).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Decrement(ref outsideChildren);
        }
    }

    /// <summary>
    /// Starts a <paramref name="kind"/> sub-agent under this session's root outside a turn (automations, e.g. the Scout
    /// that analyses a CI failure). Its events reach <paramref name="sink"/> on a worker thread, like a tool-spawned child.
    /// </summary>
    public async Task<ChildAgentResult> SpawnChildAsync(string kind, string task, Action<AgentEvent> sink, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(kind);
        ArgumentException.ThrowIfNullOrWhiteSpace(task);
        ArgumentNullException.ThrowIfNull(sink);

        // Counted before the host is resolved, so a reload can never swap the host (and dispose its approval handlers) in between.
        Interlocked.Increment(ref outsideChildren);

        try
        {
            var (agentHost, agent) = await Task.Run(() => ResolveAsync(), ct).ConfigureAwait(false);

            // A background child runs under this session's root, so its lines name the session the user is looking at.
            using var childScope = ForgeLog.Scope(SessionId);
            var forward = new ForwardingSink(value =>
            {
                TrackSubAgent(value);
                sink(value);
            });
            return await Task.Run(() => agentHost.SpawnChildAsync(agent, kind, task, forward, ct), CancellationToken.None)
                .ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Decrement(ref outsideChildren);
        }
    }

    private sealed class ForwardingSink(Action<AgentEvent> forward) : IAgentEventSink
    {
        public void Emit(AgentEvent value) => forward(value);
    }

    /// <summary>
    /// Starts a user-driven session under this host's root and runs its first turn (Core: <see cref="AgentHost.StartUserChildAsync"/>).
    /// The caller names the agent (<paramref name="definition"/>), so the tab's kind and model are the user's pick; the
    /// session row, the run slot, the approval path and the cancellation table are the same ones a model spawn uses. The
    /// host is built first: a user session can only start under a root the host already holds, and opening its tab must not
    /// take the focus from the session the user is in.
    /// </summary>
    internal async Task<SubAgentOutcome> StartUserChildAsync(
        AgentDefinition definition,
        string text,
        IReadOnlyList<ContentBlock> attachments,
        string? sessionTitle,
        Action<AgentEvent> sink,
        CancellationToken ct,
        string? turnNote = null)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(attachments);
        ArgumentNullException.ThrowIfNull(sink);
        // Counted before the host is resolved, exactly like SpawnChildAsync: a prompt reload must not swap the host (and
        // dispose its approval handlers) in between.
        Interlocked.Increment(ref outsideChildren);

        // The run carries its session: the row and the id only exist once the run announced itself, so the holder starts empty
        // and the sink fills it in before any tool of this run can ask for approval. It is set right before the run starts, so
        // the value belongs to the run's flow alone.
        try
        {
            var agentHost = await ResolveHostAsync(ct).ConfigureAwait(false);
            // After the host exists, so the snapshot is the one it was built from: the index line and the skill tool the prompt
            // points at must be the ones the actor running this session actually holds.
            if (Volatile.Read(ref skillSnapshot) is { } skills)
            {
                definition = skills.Decorate(definition);
            }

            var run = new UserChildRun();
            var forward = new ForwardingSink(value =>
            {
                TrackUserChildRun(value, run, sessionTitle, sink);
                sink(value);
            });
            var outer = currentUserChild.Value;
            currentUserChild.Value = run;
            try
            {
                var message = UserMessage(text, attachments);
                return await Task.Run(() => agentHost.StartUserChildAsync(definition, message, sessionTitle, forward, ct, turnNote), CancellationToken.None)
                    .ConfigureAwait(false);
            }
            finally
            {
                currentUserChild.Value = outer;
            }
        }
        finally
        {
            Interlocked.Decrement(ref outsideChildren);
        }
    }

    /// <summary>
    /// One more turn of a user session (Core: <see cref="AgentHost.RunUserChildTurnAsync"/>): one message is one run, so it
    /// queues for a tree slot exactly like the first one and ends with one <see cref="AgentSubAgentFinished"/> carrying that
    /// run's usage. The events reach <paramref name="sink"/> on a worker thread.
    /// </summary>
    internal async Task RunUserChildTurnAsync(
        AgentInstance child,
        string text,
        IReadOnlyList<ContentBlock> attachments,
        Action<AgentEvent> sink,
        CancellationToken ct,
        string? turnNote = null,
        bool receiptTurn = false)
    {
        ArgumentNullException.ThrowIfNull(child);
        ArgumentNullException.ThrowIfNull(sink);
        var agentHost = await ResolveHostAsync(ct).ConfigureAwait(false);

        // Opened after the first await (see ForgeLog.Scope), so the caller's flow keeps its own column: from here the run's
        // whole flow — Core loop, tools, failures — logs under the session it belongs to.
        using var turnScope = ForgeLog.Scope(child.SessionId);
        var message = UserMessage(text, attachments);
        child.TurnNote = turnNote;
        child.ReceiptTurn = receiptTurn;

        // A later turn of a session this runtime already holds: the id is known before the run starts, so the funnel is
        // registered with it up front.
        var run = new UserChildRun { SessionId = child.SessionId };
        SetSessionSink(child.SessionId, sink);
        var outer = currentUserChild.Value;
        currentUserChild.Value = run;
        try
        {
            await Task.Run(
                    async () =>
                    {
                        await foreach (var value in agentHost.RunUserChildTurnAsync(child, message, ct).ConfigureAwait(false))
                        {
                            TrackUserChildRun(value, run, title: null, sink);
                            sink(value);
                        }
                    },
                    CancellationToken.None)
                .ConfigureAwait(false);
        }
        finally
        {
            currentUserChild.Value = outer;
        }
    }

    /// <summary>
    /// Rebuilds a stored user session as an instance of this host (Core: <see cref="AgentHost.ResumeUserChildAsync"/>) after a
    /// restart or a released tab. Idempotent: an instance this host already holds for that session is returned as-is.
    /// </summary>
    internal async Task<AgentInstance> ResumeUserChildAsync(
        string sessionId,
        string workingDirectory,
        AgentDefinition definition,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        var agentHost = await ResolveHostAsync(ct).ConfigureAwait(false);
        // Rebuilt from the store, so this is a fresh instance: the same snapshot the host was built from has to decorate it,
        // exactly like StartUserChildAsync, or a resumed agent session would lose its kind's index (and its skill tool).
        if (Volatile.Read(ref skillSnapshot) is { } skills)
        {
            definition = skills.Decorate(definition);
        }

        var child = await agentHost.ResumeUserChildAsync(sessionId, workingDirectory, definition, ct).ConfigureAwait(false);
        RegisterUserChild(sessionId, await StoredTitleAsync(sessionId, definition, ct).ConfigureAwait(false));
        return child;
    }

    /// <summary>
    /// The instance this host holds for the user-driven session <paramref name="sessionId"/>, running or idle; null when it
    /// holds none (a session this host never resumed, or one whose instance was forgotten).
    /// </summary>
    internal AgentInstance? FindUserChild(string sessionId)
    {
        AgentHost? built;
        lock (gate)
        {
            built = host;
        }

        return built?.FindUserChild(sessionId);
    }

    /// <summary>
    /// Drops the instance this host holds for a user session so the next <see cref="ResumeUserChildAsync"/> really rebuilds it
    /// from the store with the definition handed there (Core: <see cref="AgentHost.ForgetUserChild"/>, which also states what
    /// stays untouched). Only the user's own change of an agent session's kind or model asks for it: the tab calls it right
    /// before that resume, so the change takes effect from the next turn and a turn still running keeps its instance.
    /// </summary>
    internal bool ForgetUserChild(string? agentId)
    {
        if (string.IsNullOrEmpty(agentId))
        {
            return false;
        }

        AgentHost? built;
        lock (gate)
        {
            built = host;
        }

        return built?.ForgetUserChild(agentId) ?? false;
    }

    /// <summary>
    /// The name a user-driven child's cards show: the store's title, which is what the tab and the tree row name the session.
    /// The kind's name stands in only when the store has no row to read (a resumed session that vanished).
    /// </summary>
    private async Task<string> StoredTitleAsync(string sessionId, AgentDefinition definition, CancellationToken ct)
    {
        try
        {
            var stored = await services.Store.GetSessionAsync(sessionId, ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(stored?.Title))
            {
                return stored.Title;
            }
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException or Microsoft.Data.Sqlite.SqliteException)
        {
            AppLogs.Approval.ZLogWarning($"the title of the agent session '{sessionId}' could not be read: {exception.Message}");
        }

        return definition.Name;
    }

    /// <summary>
    /// One event of a user-driven run. Its own start is emitted ahead of the loop, so that one names this session: the id is
    /// remembered (the card of a later approval or question belongs to it), the session is registered as owning itself, and its
    /// tab's funnel is keyed by the id it just learned. Everything after it is the session's own children, which are ordinary
    /// sub-agents. The session's own start is the one whose child session <b>is</b> this run's session - not merely the first
    /// start of a run that did not know its id yet: a resumed session knows it up front, and its own start must still claim the
    /// session for itself, or everything it spawns inherits the root.
    /// </summary>
    private void TrackUserChildRun(AgentEvent value, UserChildRun run, string? title, Action<AgentEvent> sink)
    {
        // Registered first: a user-driven child's own start must not open the window TrackSubAgent hands a model-spawned one -
        // this run's tab decides whether the row it created may be named.
        if (value is AgentSubAgentStarted { ChildSessionId.Length: > 0 } child
            && (run.SessionId is null || string.Equals(run.SessionId, child.ChildSessionId, StringComparison.Ordinal)))
        {
            run.SessionId = child.ChildSessionId;
            RegisterUserChild(child.ChildSessionId, title);
        }

        TrackSubAgent(value);
        if (value is AgentSubAgentStarted { ChildSessionId.Length: > 0 } started
            && (run.SessionId is null || string.Equals(run.SessionId, started.ChildSessionId, StringComparison.Ordinal)))
        {
            // The session is its own lowest common ancestor: its tab owns it, not the tab of the session that opened it.
            NoteAgentOwner(started.ChildId, started.ChildId, sessionId: started.ChildSessionId);
            // The tab's funnel is keyed by the session id, and this run announces it before any tool of the run can spawn a
            // child - so the child's events find the tab from the very first one.
            SetSessionSink(started.ChildSessionId, sink);
        }
    }

    /// <summary>
    /// Records which session's tab owns <paramref name="agentId"/>, inherited through the agent that spawned it (a
    /// user-driven session owns itself, see <paramref name="sessionId"/>). Called under no lock: it takes
    /// <see cref="gate"/> itself.
    /// </summary>
    private void NoteAgentOwner(string agentId, string parentAgentId, string? sessionId = null)
    {
        lock (gate)
        {
            if (disposed)
            {
                return;
            }

            agentOwners[agentId] = sessionId
                                   ?? (agentOwners.TryGetValue(parentAgentId, out var inherited) ? inherited : SessionId);
        }
    }

    /// <summary>
    /// The one funnel for an event of a run that outlives the turn that started it (every <c>spawn_agent</c>): it registers what
    /// the event says about the tree, then delivers it - once - to the tab of the session that owns that agent. Registration comes
    /// first: a plugin or workflow call of that agent resolves its scope through the same map, and the tab may act on the event
    /// immediately (its stop button is the first thing that needs the alias).
    /// <para>A tab that is not open owns nothing to deliver to: the event is dropped, and the record it was about is what the store
    /// replays when that tab is opened again. Nothing is buffered here - a background child's events must not cost memory for a view
    /// that may never exist.</para>
    /// </summary>
    private void OnSessionOwnedEvent(AgentEvent value)
    {
        TrackSubAgent(value);
        Action<AgentEvent>? sink;
        lock (gate)
        {
            sinks.TryGetValue(OwnerOf(value.AgentId), out sink);
        }

        sink?.Invoke(value);
    }

    /// <summary>
    /// The session whose tab owns events about <paramref name="agentId"/>: the root session for the root and everything it
    /// spawned, a user-driven session's own id for it and its children. An agent whose start this runtime never saw (a run that
    /// began in another process) is the root's, the one session every runtime has a tab for. Called under <see cref="gate"/>.
    /// </summary>
    private string OwnerOf(string agentId)
    {
        if (string.Equals(agentId, "root", StringComparison.Ordinal))
        {
            return SessionId;
        }

        return agentOwners.TryGetValue(agentId, out var owned) ? owned : SessionId;
    }

    /// <summary>Registers the event funnel of one session's tab; called from the tab's attach.</summary>
    internal void SetSessionSink(string sessionId, Action<AgentEvent> sink)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentNullException.ThrowIfNull(sink);
        lock (gate)
        {
            if (!disposed)
            {
                sinks[sessionId] = sink;
            }
        }
    }

    /// <summary>
    /// Withdraws it again: the tab closed, became read-only, or moved to another session id (an agent session whose row was
    /// created mid-turn). Events arriving afterwards are dropped, not delivered to a view that no longer exists.
    /// </summary>
    internal void ClearSessionSink(string sessionId)
    {
        lock (gate)
        {
            sinks.Remove(sessionId);
        }
    }

    /// <summary>
    /// A model-written name for a user-driven child session. The tab reads the store, but the approval and question cards read
    /// <see cref="IAgentSessionScope.ChildSessionTitle"/> - the name this runtime registered when the run started - so the
    /// registry follows, or the next card of that session still says "root › Worker 1". A session no child entry holds (the
    /// root, a model-spawned sub-agent) is left alone.
    /// </summary>
    private void RenameUserChild(string sessionId, string title)
    {
        lock (gate)
        {
            if (userChildren.ContainsKey(sessionId))
            {
                userChildren[sessionId] = title;
            }
        }
    }

    /// <summary>Remembers a user-driven child session of this root and the name its cards show.</summary>
    private void RegisterUserChild(string sessionId, string? title)
    {
        lock (gate)
        {
            if (disposed)
            {
                return;
            }

            if (!userChildren.ContainsKey(sessionId) || !string.IsNullOrWhiteSpace(title))
            {
                userChildren[sessionId] = string.IsNullOrWhiteSpace(title) ? sessionId : title;
            }
        }
    }

    /// <summary>
    /// Stops every run of a user session under this root, queued or running (Core: <see cref="AgentHost.StopUserChildren"/>),
    /// and returns how many were stopped. The root's own turn is not touched: the shell stops that one itself and calls this
    /// when the user presses stop on the root's tab.
    /// </summary>
    internal int StopUserChildren(string? reason = null)
    {
        AgentHost? built;
        lock (gate)
        {
            built = host;
        }

        return built?.StopUserChildren(reason) ?? 0;
    }

    /// <summary>
    /// Stops the background children spawned from <paramref name="parentSessionId"/> on this host - every one of them when it is
    /// null, which is what a root's stop means (the whole tree). A spawned child (<c>spawn_agent</c> never waits) is not
    /// linked to the turn that started it, so this is the path that ends it; the count is how many runs were asked to stop. Never
    /// throws - a host that was never built holds none.
    /// </summary>
    internal int StopBackgroundChildren(string? parentSessionId, string reason)
    {
        AgentHost? built;
        lock (gate)
        {
            built = host;
        }

        return built?.StopBackgroundChildren(parentSessionId, reason) ?? 0;
    }

    /// <summary>
    /// Stops every background child of this host and refuses new ones: the runtime is being torn down (a released session, a closed
    /// window), so a run whose stop button nobody can reach must not start or keep going on a released store and workspace.
    /// </summary>
    internal int CloseBackgroundChildren(string reason)
    {
        AgentHost? built;
        lock (gate)
        {
            built = host;
        }

        return built?.CloseBackgroundChildren(reason) ?? 0;
    }

    /// <summary>Stops one user session's current run by its agent id - the stop button of its own tab; false when it is not running.</summary>
    internal bool StopUserChild(string agentId, string reason)
    {
        if (string.IsNullOrEmpty(agentId) || SubAgentControl is not { } control)
        {
            return false;
        }

        return control.Stop(agentId, reason) == SubAgentControlResult.Accepted;
    }

    // ---------------------------------------------------------------- session messaging / reply receipts

    /// <summary>The host's mailboxes; null until the host is built, which is when the first turn needs it.</summary>
    internal SessionMessenger? SessionMessaging
    {
        get
        {
            lock (gate)
            {
                return host?.SessionMessaging;
            }
        }
    }

    /// <summary>
    /// Adds one message to a session's history without running a turn (a receipt that arrived while it was idle). The
    /// caller checked that no turn of that session is running.
    /// </summary>
    internal async Task AppendSessionMessageAsync(string sessionId, string text, CancellationToken ct)
    {
        AgentHost? built;
        lock (gate)
        {
            built = host;
        }

        if (built is null)
        {
            // Nothing is loaded: write the message into the store so the next resume reads it like any other user message.
            await services.Store.AppendAsync(sessionId, ChatMessage.User(text), null, ct).ConfigureAwait(false);
            return;
        }

        await built.AppendSessionMessageAsync(sessionId, text, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The host of this session, building it (and resuming the root) when it does not exist yet. Used before a user session
    /// starts, so the runtime is loaded without the root's tab being opened or brought to the front.
    /// </summary>
    /// <summary>
    /// A person's own approval of a step review: the same coverage a reviewer's approve leaves, recorded by the host without
    /// running anybody. Refused when the host or the worktree cannot answer.
    /// </summary>
    public async Task<StepReviewApproval> ApproveStepReviewAsync(string stepId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(stepId))
        {
            return new StepReviewApproval(false, "No step to approve.");
        }

        if (string.IsNullOrWhiteSpace(Session.WorkspacePath))
        {
            return new StepReviewApproval(false, "This session has no worktree, so there is nothing to approve.");
        }

        // Same guard as the review entry: a prompt reload may swap the host between resolving it and writing the ledger.
        Interlocked.Increment(ref outsideChildren);
        try
        {
            AgentHost host;
            try
            {
                host = await ResolveHostAsync(ct).ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
                return new StepReviewApproval(false, "This session was closed, so its step cannot be approved.");
            }

            return await host
                .ApproveStepReviewAsync(SessionId, Session.WorkspacePath, stepId, ct)
                .ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Decrement(ref outsideChildren);
        }
    }

    private async Task<AgentHost> ResolveHostAsync(CancellationToken ct) =>
        (await Task.Run(() => ResolveAsync(), ct).ConfigureAwait(false)).Host;

    /// <summary>
    /// The definition the root agent runs with from the next turn on: null is the default main agent with the configured
    /// model. A change rebuilds the root from the store before the next turn, so the conversation keeps its context; the
    /// turn already running keeps the definition it started with.
    /// </summary>
    public AgentDefinition? RootDefinition
    {
        get
        {
            lock (gate)
            {
                return rootDefinition;
            }
        }
    }

    /// <summary>Sets <see cref="RootDefinition"/>; returns false when it is unchanged (same kind and model settings).</summary>
    public bool SetRootDefinition(AgentDefinition? definition)
    {
        lock (gate)
        {
            if (SameDefinition(rootDefinition, definition))
            {
                return false;
            }

            rootDefinition = definition;
            rootStale = true;
            return true;
        }
    }

    private static bool SameDefinition(AgentDefinition? left, AgentDefinition? right) =>
        left is null || right is null
            ? left is null && right is null
            : string.Equals(left.Name, right.Name, StringComparison.Ordinal) && left.Model == right.Model &&
              string.Equals(left.Prompt, right.Prompt, StringComparison.Ordinal) &&
              ReferenceEquals(left.ToolNames, right.ToolNames);

    /// <summary>
    /// The root definition with the orchestration block appended to its role text. Only the root gets it: a sub-agent is
    /// handed one scoped task by its parent and must not route or interview. The decoration is applied on the way into
    /// the host, never stored in <see cref="rootDefinition"/>, so <see cref="SameDefinition"/> keeps comparing what the
    /// user chose and a decorated root does not look changed on every turn.
    /// <para>Nothing about what the chat can draw belongs here: that text is a constant of the host and rides
    /// <see cref="PromptLayers.System"/>, which every agent of the tree reads.</para>
    /// </summary>
    private AgentDefinition? WithOrchestration(AgentDefinition? definition)
    {
        // The orchestration block points at the skill tool, so it needs an agent that can call it.
        if (orchestration.Length == 0 || !OrchestrationPrompt.CanLoadSkills(definition))
        {
            return definition;
        }

        // The same agent AgentHost.CreateRoot would build by default, with the block as its role text.
        return definition is null
            ? new AgentDefinition("Root", "Main coding agent.", orchestration, rootModel)
            : definition with
            {
                Prompt = definition.Prompt.Length == 0 ? orchestration : definition.Prompt + "\n\n" + orchestration,
            };
    }

    /// <summary>
    /// The skills of this session's snapshot, in discovery order and after the gates. The composer's <c>/</c> picker reads
    /// it, so the rows it offers are the ones the index lists. Before the first host build there is no snapshot yet and this
    /// runs on the UI thread, so it only reads the preference switches - no root-type gate (that needs the project kind, a
    /// database read) and no per-kind set (a user session cannot exist before its root's host): the picker offers every
    /// enabled skill. The first build writes the snapshot and drops that fallback list, and only the snapshot is read from
    /// then on.
    /// </summary>
    internal IReadOnlyList<Services.SlashEntry> ComposerSkills(string? agentKind)
    {
        var current = Volatile.Read(ref skillSnapshot);
        if (current is not null)
        {
            return current.For(agentKind);
        }

        var beforeFirstHost = Volatile.Read(ref preHostSkills);
        if (beforeFirstHost is null)
        {
            var preferences = services.SkillSettings?.Invoke() ?? Skills.SkillPreferences.Default;
            var discovery = Services.SkillCatalog.Discover(Skills.SkillSources.Resolve(
                Session.WorkspacePath,
                AgentRuntimeServices.UserDirectory(),
                AgentRuntimeServices.ProductSkillsDirectory,
                preferences.Imports));
            var enabled = new List<Services.SlashEntry>(discovery.Skills.Count);
            foreach (var entry in discovery.Skills)
            {
                if (!preferences.Disabled.Contains(entry.Name, StringComparer.Ordinal))
                {
                    enabled.Add(entry);
                }
            }

            beforeFirstHost = enabled;
            Volatile.Write(ref preHostSkills, beforeFirstHost);
        }

        return beforeFirstHost;
    }

    /// <summary>
    /// Hands a user message to the running root turn; the loop delivers it at the next tool-batch boundary. Null when no
    /// turn is running, in which case the caller should queue the message instead.
    /// </summary>
    public Interjection? TryInterject(string text) => TryInterject(text, []);

    /// <summary>
    /// Hands a user message with attachments (images, files, inlined text files) to the running root turn, delivered with
    /// them at the next tool-batch boundary. The text may be empty only when an attachment is present. Null when no turn
    /// is running. The returned message can be taken back with <see cref="TryWithdraw"/> until the loop delivers it.
    /// </summary>
    public Interjection? TryInterject(string text, IReadOnlyList<ContentBlock> attachments)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(attachments);
        if (attachments.Count == 0)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(text);
        }

        var content = UserContent(text, attachments);
        lock (gate)
        {
            if (disposed || activeRoot is null)
            {
                return null;
            }

            return activeRoot.Interject(content);
        }
    }

    /// <summary>
    /// Hands one receipt to the running root turn: delivered like <see cref="TryInterject(string)"/> - the next tool-batch
    /// boundary, or the read the loop makes before the turn ends - and once the model reads it the turn refuses to deliver
    /// straight back to <paramref name="fromSessionId"/>. Null when the receipt is a spawned child's report
    /// (<paramref name="fromSessionId"/> is null): that one answers nobody, so nothing is refused. Null when no turn is
    /// running, in which case the caller queues the receipt as the next task.
    /// </summary>
    public Interjection? TryInterjectReply(string text, string? fromSessionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        lock (gate)
        {
            if (disposed || activeRoot is null)
            {
                return null;
            }

            return fromSessionId is { Length: > 0 } from ? activeRoot.InterjectReply(text, from) : activeRoot.Interject(text);
        }
    }

    /// <summary>
    /// Hands one receipt to the running turn of the user-driven session <paramref name="sessionId"/> - this host's own
    /// instance for that session, the root's inbox being another conversation's. Null when this host holds no instance for
    /// that session, in which case the caller queues the receipt as it does for the root.
    /// </summary>
    internal Interjection? TryInterjectReplyChild(string sessionId, string text, string? fromSessionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        if (string.IsNullOrEmpty(sessionId) || FindUserChild(sessionId) is not { } child)
        {
            return null;
        }

        return fromSessionId is { Length: > 0 } from ? child.InterjectReply(text, from) : child.Interject(text);
    }

    /// <summary>
    /// Takes back an interjection the loop has not delivered yet (the user withdrew it to edit it). False when it already
    /// reached the model, where the message is part of the history and nothing can undo it.
    /// </summary>
    public bool TryWithdraw(Interjection interjection)
    {
        ArgumentNullException.ThrowIfNull(interjection);
        lock (gate)
        {
            return activeRoot?.Withdraw(interjection) == true;
        }
    }

    /// <summary>
    /// Hands a user message with attachments to the running turn of the user-driven session <paramref name="sessionId"/> (an
    /// agent-session tab's own run), delivered with them at the next tool-batch boundary - the root's very inbox on the root's
    /// own turn, this session's instance here. The text may be empty only when an attachment is present. Null when this host
    /// holds no instance for that session, in which case the caller queues the message as it does for the root.
    /// </summary>
    internal Interjection? TryInterjectChild(string sessionId, string text, IReadOnlyList<ContentBlock> attachments)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(attachments);
        if (attachments.Count == 0)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(text);
        }

        if (string.IsNullOrEmpty(sessionId) || FindUserChild(sessionId) is not { } child)
        {
            return null;
        }

        return child.Interject(UserContent(text, attachments));
    }

    /// <summary>
    /// Takes back an interjection of a user-driven session's turn the loop has not delivered yet, the child's counterpart of
    /// <see cref="TryWithdraw"/>. False when it already reached the model or that session holds none.
    /// </summary>
    internal bool TryWithdrawChild(string sessionId, Interjection interjection)
    {
        ArgumentNullException.ThrowIfNull(interjection);
        return !string.IsNullOrEmpty(sessionId) && FindUserChild(sessionId)?.Withdraw(interjection) == true;
    }

    // --- compaction (feature B) ---
    /// <summary>
    /// Manual folding of the root context (<c>/compact</c>, the context gauge): ignores the threshold and the
    /// automatic-folding switch and keeps the newest few turns verbatim. Returns null when nothing could be folded.
    /// Throws <see cref="InvalidOperationException"/> while a turn runs (the caller offers it only when the session is
    /// idle).
    /// </summary>
    public async Task<CompactionResult?> CompactNowAsync(Action<AgentEvent> sink, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(sink);
        var (agentHost, agent) = await Task.Run(() => ResolveAsync(), ct).ConfigureAwait(false);
        lock (gate)
        {
            if (activeRoot is not null)
            {
                throw new InvalidOperationException("A turn is running.");
            }

            activeRoot = agent;
        }

        try
        {
            return await Task.Run(() => agentHost.CompactAsync(agent, new ForwardingSink(sink), ct), CancellationToken.None)
                .ConfigureAwait(false);
        }
        finally
        {
            lock (gate)
            {
                if (ReferenceEquals(activeRoot, agent))
                {
                    activeRoot = null;
                }
            }
        }
    }
    // --- end compaction ---

    /// <summary>Whether interjections wait to be taken (a busy reason of the handover check); does not take them.</summary>
    public bool HasUndeliveredInterjections
    {
        get
        {
            lock (gate)
            {
                return undelivered is { Count: > 0 };
            }
        }
    }

    /// <summary>Interjections the last turn ended without delivering, oldest first, with their attachments; each is returned once.</summary>
    public IReadOnlyList<Interjection> TakeUndeliveredInterjections()
    {
        lock (gate)
        {
            var taken = undelivered;
            undelivered = null;
            return taken is null ? [] : taken;
        }
    }

    /// <summary>
    /// A sub-agent's tool context carries its own child session id, but it shares this runtime's host, tool set and approval
    /// handler, so its plugin and workflow <c>host.tool_call</c> requests belong to this (root) session. The child id is
    /// aliased to this scope while the child runs: from <see cref="AgentSubAgentStarted"/> (any depth) to
    /// <see cref="AgentSubAgentFinished"/> or disposal. Cheap: one short lock and a dictionary write.
    /// </summary>
    internal void TrackSubAgent(AgentEvent value)
    {
        if (value is AgentSubAgentStarted { AgentId.Length: > 0, ChildId.Length: > 0 } spawned)
        {
            // Every start names the agent that issued it, which is how the whole tree gets an owner without asking the store.
            NoteAgentOwner(spawned.ChildId, spawned.AgentId);
        }

        // The router is optional (a composition without the script host has none) and only the tool aliasing needs it: the
        // child's session id and its naming window are this runtime's own bookkeeping and must work either way.
        var router = services.ToolRouter;
        switch (value)
        {
            case AgentSubAgentStarted started when !string.IsNullOrWhiteSpace(started.ChildSessionId):
                lock (gate)
                {
                    if (disposed)
                    {
                        return;
                    }

                    childSessions[started.ChildId] = started.ChildSessionId;
                    if (!string.IsNullOrWhiteSpace(started.Kind))
                    {
                        sessionKinds[started.ChildSessionId] = started.Kind;
                    }

                    router?.Register(started.ChildSessionId, this);
                    // A model-spawned child names itself by the same rule as the root: only a run that starts the child's
                    // first turn opens the window (Core read LastSeqAsync == 0 before this event), so a reused child's
                    // later run never gets a second naming chance. A user-driven session's tab decides for its own row.
                    if (started.FirstTurn && !userChildren.ContainsKey(started.ChildSessionId))
                    {
                        namingWindows.Add(started.ChildSessionId);
                        childNamingNudges.Remove(started.ChildSessionId);
                    }
                }

                break;
            case AgentSubAgentFinished finished:
                string? sessionId;
                lock (gate)
                {
                    if (!childSessions.Remove(finished.AgentId, out sessionId))
                    {
                        return;
                    }

                    router?.Unregister(sessionId, this);
                    sessionKinds.Remove(sessionId);
                    // The run that held the child's naming window ended: whatever became of it, the next run does not get one.
                    namingWindows.Remove(sessionId);
                    childNamingNudges.Remove(sessionId);
                }

                break;
        }
    }

    /// <summary>
    /// The counters and the position of the instance the last run resolved for its turn, sampled before that turn wrote
    /// anything: what the turn's metrics row is differenced against and the position it may name.
    /// </summary>
    internal RootCounters TurnBaseline
    {
        get
        {
            lock (gate)
            {
                return turnBaseline;
            }
        }
    }

    /// <summary>
    /// The current root instance's cumulative counters, read live (they only move on the agent's own thread, and a turn's end
    /// is read after its event stream finished) and as one value (<see cref="AgentInstance.ReadCounters"/>).
    /// <see cref="RootCounters.None"/> before the root exists.
    /// </summary>
    internal RootCounters ReadRootCounters()
    {
        AgentInstance? current;
        lock (gate)
        {
            current = root;
        }

        if (current is null)
        {
            return RootCounters.None;
        }

        var (usage, stream) = current.ReadCounters();
        return new RootCounters(
            usage,
            stream,
            current,
            current.LastPersistedSeq,
            current.LastReplyChars,
            current.LastTurnHasFolded,
            current.LastTurnElidedCount);
    }

    /// <summary>
    /// One instance this host holds - the root's, or a user-driven child's - with its cumulative counters, read live (they
    /// only move on that instance's own thread, so a reading before a run and one after it are a turn's share).
    /// <see cref="AgentInstance.ReadCounters"/> hands the pair over as one value: usage and streaming time can never come from
    /// two different requests. False when the host is not built or no longer holds that instance: a caller then keeps its last
    /// reading instead of a zero.
    /// </summary>
    internal bool TryReadAgentCounters(string? agentId, out RootCounters counters)
    {
        if (!string.IsNullOrEmpty(agentId))
        {
            AgentHost? live;
            lock (gate)
            {
                live = host;
            }

            if (live is not null && live.SubAgents.TryGetInstance(agentId, out var instance))
            {
                var (usage, stream) = instance.ReadCounters();
                counters = new RootCounters(usage, stream, instance, instance.LastPersistedSeq);
                return true;
            }
        }

        counters = RootCounters.None;
        return false;
    }

    private async Task<(AgentHost Host, AgentInstance Agent)> ResolveAsync()
    {
        // The host is already built and current: hand it out, but never before a recovery the first caller started is done.
        if (await ReuseBuiltAsync().ConfigureAwait(false) is { } reused)
        {
            return reused;
        }

        AgentHost built;
        AgentInstance agent;
        AgentDefinition? definition;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);

            // A changed root definition reuses the host (its tools, approval handler and router registration) and only
            // rebuilds the root agent from the store.
            built = host is not null && !reloadPending ? host : Build();
            reloadBuilt = reloadPending;
            definition = rootDefinition;
        }

        agent = await built.ResumeRootAsync(SessionId, Session.WorkspacePath, CancellationToken.None, WithOrchestration(definition)).ConfigureAwait(false);
        lock (gate)
        {
            host = built;
            reloadPending = false;
            reloadBuilt = false;
            root = agent;
            ApplyDisabledTools(host);
            ApplySubAgentLimits(host);
            ApplyStaleTools(host);
            RefreshWebTools(host);
            RefreshMcpTools(host);
            ApplyCompaction(host);
            rootStale = !SameDefinition(rootDefinition, definition);

            // Subscribed here rather than in Build: a registration that arrives before the host field is set would otherwise
            // be handed to nothing, and the loop built afterwards already reads the current surface.
            if (listenedClient is null && services.HostClient is { } client)
            {
                listenedClient = client;
                client.ToolsChanged += OnToolsChanged;
                client.StatusChanged += OnHostStatusChanged;
            }
        }

        // Once per runtime: the children a previous process left continuable come back as instances, so the first turn of a
        // restarted session can hand its task to the child that already did it (forge-core "子 Agent 复用").
        await RestoreSubAgentsOnceAsync(built).ConfigureAwait(false);

        return (built, agent);
    }

    /// <summary>
    /// The already-built host, when it is current: the tool and limit refreshes run under the gate and the caller gets the pair
    /// back only after the sub-agent recovery it published has finished - a caller that spawned past a half-restored pool would
    /// hand out an id a stored child still holds. Null means the host has to be (re)built.
    /// </summary>
    private async Task<(AgentHost Host, AgentInstance Agent)?> ReuseBuiltAsync()
    {
        Task? restoring;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (host is null || root is null || rootStale || reloadPending)
            {
                return null;
            }

            ApplyDisabledTools(host);
            ApplySubAgentLimits(host);
            ApplyStaleTools(host);
            RefreshWebTools(host);
            RefreshMcpTools(host);
            RefreshPlacement(host);
            ApplyCompaction(host);
            if (subAgentsRestore is null)
            {
                return (host, root);
            }

            restoring = subAgentsRestore;
        }

        await restoring.ConfigureAwait(false);
        lock (gate)
        {
            return (host, root);
        }
    }

    /// <summary>
    /// The scratch folder this session's <c>shell</c> children write their temporary files into
    /// (<see cref="WorkspaceLayout.SessionScratchPath"/>). Null when the context has no workspace to put it under, which is the
    /// one case where the tool would have nothing to point the child's <c>TMPDIR</c> at.
    /// </summary>
    internal string? ScratchDirectory => string.IsNullOrWhiteSpace(Session.WorkspacePath)
        ? null
        : WorkspaceLayout.SessionScratchPath(Session.WorkspacePath, SessionId);

    /// <summary>
    /// Runs the recovery for this runtime and awaits the same task afterwards. It is bound to the host it recovered into: a
    /// second host built before the first was published gets its own, which skips the ids the store already handed out.
    /// </summary>
    private Task RestoreSubAgentsOnceAsync(AgentHost built)
    {
        lock (gate)
        {
            if (restoredHost != built)
            {
                restoredHost = built;
                subAgentsRestore = built.RestoreSubAgentsAsync(SessionId, CancellationToken.None);
            }

            return subAgentsRestore!;
        }
    }

    /// <summary>
    /// True while something runs on <paramref name="target"/>: a root turn, a child started outside a turn, or a live sub-agent
    /// (a background child or a user-driven session). The external tool surface is bytes of the cached prompt prefix, so while
    /// this holds no surface is published - a change waits for the next turn start. Caller holds <see cref="gate"/>.
    /// </summary>
    private bool ToolSurfaceBusy(AgentHost target) =>
        activeRoot is not null || Volatile.Read(ref outsideChildren) > 0 || target.HasLiveSubAgents;

    /// <summary>
    /// Publishes the external tool surface a busy host deferred (<see cref="OnToolsChanged"/>), when something is pending and
    /// nothing runs on it right now. Caller holds <see cref="gate"/>.
    /// </summary>
    private void ApplyStaleTools(AgentHost target)
    {
        if (!toolsStale || ToolSurfaceBusy(target))
        {
            return;
        }

        toolsStale = false;
        try
        {
            target.ReplaceExternalTools(CollectExternalTools());
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            AppLogs.Session.ZLogWarning($"the external tool surface could not be replaced: {exception.Message}");
        }
    }

    /// <summary>
    /// Re-applies the user's tool switches. Whether the model may start a child is the allow-list's call (<c>spawn_agent</c>)
    /// and the depth limit's, nothing else; the review arguments follow their own entry. Publishes a new tool set only when a
    /// switch moved; a host with something running keeps its set until the next turn start, which calls this again.
    /// </summary>
    private void ApplyDisabledTools(AgentHost target)
    {
        if (ToolSurfaceBusy(target))
        {
            return;
        }

        target.SetDisabledTools(services.DisabledTools is { } disabled ? ToolCatalog.EffectiveDisabled(disabled()) : []);
    }

    /// <summary>
    /// Pushes the current sub-agent cap into the live host now, not at the next turn: a cap raised while children are queued
    /// must start them at once. A session that has not built its host yet has nothing to update (the build reads the cap).
    /// </summary>
    internal void RefreshSubAgentLimits()
    {
        lock (gate)
        {
            if (host is { } live)
            {
                ApplySubAgentLimits(live);
            }
        }
    }

    /// <summary>
    /// Hands the current sub-agent cap to the host when it differs from the one it last got, so an unchanged value never
    /// touches the host. Caller holds <see cref="gate"/>.
    /// </summary>
    private void ApplySubAgentLimits(AgentHost target)
    {
        var limits = CurrentSubAgentLimits();
        if (limits.MaxParallel == appliedMaxParallel)
        {
            return;
        }

        target.SetMaxParallelSubAgents(limits.MaxParallel);
        appliedMaxParallel = limits.MaxParallel;
    }

    /// <summary>The sub-agent dials in force: the settings store's values, or the built-in defaults without one.</summary>
    private SubAgentLimits CurrentSubAgentLimits() => services.SubAgents?.Invoke() ?? SubAgentLimits.Default;

    /// <summary>
    /// Re-applies the settings page's agent models and thinking steps to this runtime's live host, so the next spawn or review
    /// uses them without a host rebuild. A child already running keeps the definition it started with, and the tool surface - bytes
    /// of the cached prefix - is not touched; a runtime whose host was not built yet needs nothing, since its build reads the
    /// current values. The refresh keeps the list it last handed the host, so a value changed and changed back is applied both
    /// times, and a save that moved nothing allocates nothing.
    /// </summary>
    internal void RefreshAgentModels()
    {
        if (services.SubAgentDefaults is not { } resolve)
        {
            return;
        }

        // Under the gate: the baseline the refresh compares against and the host it is handed to must be the same pair, or a
        // rebuild racing this save could leave a new host with a stale snapshot. Both steps are cheap and user-driven.
        lock (gate)
        {
            if (disposed || builtHost is not { } live || builtAgentModelRefresh is not { } refresh || builtAgentModelRules is not { } rules)
            {
                return;
            }

            var refreshed = refresh.Apply(rules, resolve, out var changed);
            if (changed)
            {
                live.SetAgentDefinitions(refreshed);
            }
        }
    }

    /// <summary>
    /// Brings the web tools <paramref name="target"/> holds in line with the web settings: when the names the factory
    /// offers now differ from the held ones (<c>web_search</c> appearing because a backend became usable, or vanishing
    /// because it no longer is), the external set is collected afresh and published. Otherwise nothing is published, so
    /// the tool set version (and the prompt cache) survives an unrelated settings edit. Runs at the start of every turn
    /// with the gate held; a host with something running keeps its set until it ends, and <c>web_search</c>'s per-call
    /// backend read answers "not configured" if the backend went away meanwhile. A failure is traced and the next turn
    /// retries.
    /// </summary>
    private void RefreshWebTools(AgentHost target)
    {
        if (services.WebTools is not { } webTools || ToolSurfaceBusy(target))
        {
            return;
        }

        try
        {
            if (!SameWebTools(webTools(), target.AllTools.External))
            {
                target.ReplaceExternalTools(CollectExternalTools());
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            AppLogs.Session.ZLogWarning($"the web tools could not be refreshed: {exception.Message}");
        }
    }

    private static bool IsWebTool(string name) =>
        name is Forge.Core.Tools.Web.WebFetchTool.Name or Forge.Core.Tools.Web.WebSearchTool.Name;

    /// <summary>Whether <paramref name="held"/> carries exactly the web tool names of <paramref name="wanted"/>; no allocation.</summary>
    private static bool SameWebTools(IReadOnlyList<ITool> wanted, IReadOnlyList<ITool> held)
    {
        var heldWeb = 0;
        foreach (var tool in held)
        {
            if (IsWebTool(tool.Definition.Name))
            {
                heldWeb++;
            }
        }

        if (heldWeb != wanted.Count)
        {
            return false;
        }

        foreach (var tool in wanted)
        {
            var found = false;
            foreach (var candidate in held)
            {
                if (string.Equals(candidate.Definition.Name, tool.Definition.Name, StringComparison.Ordinal))
                {
                    found = true;
                    break;
                }
            }

            if (!found)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Brings the MCP tools <paramref name="target"/> offers in line with the request this turn is about, the way
    /// <see cref="RefreshWebTools"/> does for the web tools: when the selected names differ from the held ones the external set
    /// is published afresh, otherwise nothing is published and the prompt cache survives. Called at the start of every turn with
    /// the gate held; a host with something running keeps its set until it ends (a pin made by <c>mcp_tool_search</c> is
    /// therefore offered from the next turn on).
    /// </summary>
    private void RefreshMcpTools(AgentHost target)
    {
        if (services.Mcp is not { } mcp || ToolSurfaceBusy(target))
        {
            return;
        }

        try
        {
            var selected = mcpExposure.Select(
                mcp.Manager.Tools,
                McpLimit(mcp),
                Volatile.Read(ref mcpFocus),
                out var truncated);
            var (builtIns, external) = target.AllTools;
            if (!SameMcpTools(selected, truncated, builtIns, external))
            {
                target.ReplaceExternalTools(CollectExternalTools());
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            AppLogs.Session.ZLogWarning($"the MCP tools could not be refreshed: {exception.Message}");
        }
    }

    /// <summary>
    /// While scripts run and every MCP tool is reached only through them (<c>run_code</c> not switched off, no visible-tool
    /// list narrowing the script surface), none is capped and no search tool is needed; otherwise a tool may be offered
    /// directly, so the configured cap and its search tool apply as before.
    /// </summary>
    private int McpLimit(Composition.McpServices mcp) =>
        ScriptsReachable && CurrentCodeMode().VisibleTools.Count == 0 ? 0 : mcp.ToolSearchLimit;

    /// <summary>
    /// Appends the selected MCP tools and, while the limit hides some, the search tool that reaches them. A name already in
    /// <paramref name="into"/> (a plugin or web tool) wins over an MCP tool of the same name: the registry keys by name, so
    /// appending the second one would silently replace a tool the user installed with one a server happens to advertise.
    /// </summary>
    private void AppendMcpTools(List<ITool> into, Composition.McpServices mcp)
    {
        var selected = mcpExposure.Select(
            mcp.Manager.Tools,
            McpLimit(mcp),
            Volatile.Read(ref mcpFocus),
            out var truncated);
        if (selected.Count == 0 && !truncated)
        {
            return;
        }

        var taken = new HashSet<string>(into.Count + selected.Count + 1, StringComparer.Ordinal);
        foreach (var tool in into)
        {
            taken.Add(tool.Definition.Name);
        }

        foreach (var adapter in selected)
        {
            if (taken.Add(adapter.ExposedName))
            {
                into.Add(adapter);
            }
        }

        if (truncated && taken.Add(McpToolSearchTool.Name))
        {
            into.Add(LazyInitializer.EnsureInitialized(ref mcpSearchTool, () => new McpToolSearchTool(SearchMcpTools)));
        }
    }

    /// <summary>
    /// The search tool's callback: pin the matches so the next turn's surface (<see cref="RefreshMcpTools"/>) offers them. The
    /// tool surface itself is not touched here - it is bytes of the cached prefix and never moves under a running turn - so the
    /// answer says the matches are callable from the next turn on.
    /// </summary>
    private IReadOnlyList<McpToolAdapter> SearchMcpTools(string query, int limit)
    {
        if (services.Mcp is not { } mcp)
        {
            return [];
        }

        // Never pin more than one request may offer: the answer tells the model every match is callable from the next turn, and
        // a match past the limit would be pinned but cut from the very next surface.
        var cap = mcp.ToolSearchLimit;
        return mcpExposure.Search(mcp.Manager.Tools, query, cap > 0 ? Math.Min(limit, cap) : limit);
    }

    /// <summary>
    /// Whether <paramref name="held"/> already carries exactly the MCP tools the selection names; no allocation. A held adapter
    /// counts only when its definition and side effect are still the selected one's: a server whose <c>readOnlyTools</c> or
    /// schema changed republishes adapters under the same names, and keeping the old one would offer a stale schema or — worse —
    /// skip the approval a tool that stopped being read-only now needs. A selected name a built-in or a plugin/web tool already
    /// holds is shadowed (see <see cref="AppendMcpTools"/>) and is expected to be absent.
    /// </summary>
    internal static bool SameMcpTools(
        IReadOnlyList<McpToolAdapter> selected,
        bool truncated,
        IReadOnlyList<ITool> builtIns,
        IReadOnlyList<ITool> held)
    {
        var heldCount = 0;
        var heldSearch = false;
        foreach (var tool in held)
        {
            if (tool is McpToolAdapter)
            {
                heldCount++;
            }
            else if (string.Equals(tool.Definition.Name, McpToolSearchTool.Name, StringComparison.Ordinal))
            {
                heldSearch = true;
            }
        }

        if (heldSearch != truncated)
        {
            return false;
        }

        var expected = 0;
        foreach (var adapter in selected)
        {
            var match = Find(held, adapter.ExposedName);
            if (match is McpToolAdapter current)
            {
                if (!ReferenceEquals(current, adapter) &&
                    (current.SideEffect != adapter.SideEffect || !current.Definition.Equals(adapter.Definition)))
                {
                    return false;
                }

                expected++;
            }
            else if (match is null && Find(builtIns, adapter.ExposedName) is null)
            {
                return false;
            }
        }

        return heldCount == expected;
    }

    private static ITool? Find(IReadOnlyList<ITool> tools, string name)
    {
        foreach (var tool in tools)
        {
            if (string.Equals(tool.Definition.Name, name, StringComparison.Ordinal))
            {
                return tool;
            }
        }

        return null;
    }

    /// <summary>
    /// Hands the current <c>compaction</c> settings to the host when they differ from what it last got; the window and
    /// max-output resolvers stay the catalog's. Caller holds <see cref="gate"/>.
    /// </summary>
    private void ApplyCompaction(AgentHost target)
    {
        var settings = services.CurrentCompaction();
        if (settings == appliedCompaction)
        {
            return;
        }

        target.SetCompactionPolicy(settings.ToPolicy(services.ContextWindow, services.MaxOutputTokens, services.WireMaxOutputTokens));
        appliedCompaction = settings;
    }

    /// <summary>A settings save reaches a built host at once, so even a running turn uses it from its next request.</summary>
    private void OnCompactionChanged(object? sender, EventArgs e)
    {
        lock (gate)
        {
            if (!disposed && host is { } current)
            {
                ApplyCompaction(current);
            }
        }
    }

    /// <summary>Whether this session belongs to the General project. Decided once per host build; a lookup failure keeps the git tools.</summary>
    private bool IsGeneralSession()
    {
        if (Session.ProjectId is not { Length: > 0 } projectId || services.Projects is not { } registry)
        {
            return false;
        }

        try
        {
            var list = Task.Run(() => registry.ListAsync(CancellationToken.None)).GetAwaiter().GetResult();
            return list.Any(project => string.Equals(project.Id, projectId, StringComparison.Ordinal) && project.Kind == ProjectKind.General);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            AppLogs.Session.ZLogWarning($"the project kind could not be read: {exception.Message}");
            return false;
        }
    }

    /// <summary>True when the workspace has at least one spec file with an id.</summary>
    private static bool WorkspaceHasSpecs(string workspacePath)
    {
        if (string.IsNullOrWhiteSpace(workspacePath) || !Directory.Exists(workspacePath))
        {
            return false;
        }

        try
        {
            return Task.Run(async () => (await new SpecGraph(workspacePath).ListAsync().ConfigureAwait(false)).Count > 0)
                .GetAwaiter().GetResult();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return false;
        }
    }

    private AgentHost Build()
    {
        // Armed before the sources are read: an edit made while this build runs marks the snapshot stale instead of getting lost.
        StartPromptWatch();
        var handler = services.Approvals?.CreateHandler(Session, this, IsUnattendedTurn);

        // A retried build (the first resume failed) replaces the handler; the old one must not keep a dead wait alive.
        approvalHandler?.Dispose();
        approvalHandler = handler;
        questionHandler?.Dispose();
        questionHandler = services.Approvals?.CreateQuestionHandler(Session, this, IsUnattendedTurn);

        // One snapshot per build: the system slot, the agent kinds and the compaction prompt stay fixed for this host.
        var templates = services.PromptTemplates?.Resolve(Session.WorkspacePath)
            ?? PromptTemplateSet.BuiltIn(Prompts.AppPromptTexts.Registry);
        // No template text from the user means the built-in one; there is one built-in text now (it names Forge).
        var systemSlot = templates.Slot(PromptSlotIds.System);
        // A blank slot file is no override: the row must not link a file whose text is not the one in context.
        var systemFile = string.IsNullOrWhiteSpace(systemSlot) ? null : templates.SlotPath(PromptSlotIds.System);

        var mainModel = services.AgentDefaults?.Invoke(AgentIds.Main) ?? services.Model;
        var subAgents = CurrentSubAgentLimits();
        var userDirectory = AgentRuntimeServices.UserDirectory();
        // One read gives both the text and the file it came from, so a layer's row can never link another layer's path.
        // What the chat can draw (diagrams, images, file links) rides the system slot rather than a per-agent role: every agent
        // of every session kind reads the same bytes, so a sub-agent needs no plumbing of its own. Like every other layer it is a
        // snapshot per host, so a preference reaches the next build and never mutates a running turn's prefix.
        var resolved = LayerSources.ResolveWithFiles(systemSlot, userDirectory, Session.WorkspacePath);
        var rendering = ChatRenderingPrompt.Build();
        var layers = rendering.Length == 0
            ? resolved.Layers
            : resolved.Layers with
            {
                System = string.IsNullOrWhiteSpace(resolved.Layers.System) ? rendering : resolved.Layers.System + "\n\n" + rendering,
            };
        Volatile.Write(ref builtLayers, layers);
        Volatile.Write(ref promptFiles, new PromptSourceFiles(
            systemFile,
            resolved.GlobalAgentPath,
            resolved.ProjectAgentPath,
            Session.WorkspacePath,
            userDirectory is null ? null : Path.GetDirectoryName(userDirectory)));

        // One skills snapshot per host, like the templates above: the skill index is bytes of the root's cached prefix and the
        // <c>skill</c> tool has to answer from the same set, so discovery and the gates are computed here and nowhere else.
        // The products own skills are the lowest-priority source, so a workspace or user skill of the same name is the one the
        // index lists. A change to the preferences reaches the next host or a reload, never a running turn.
        rootModel = mainModel;
        var skillPreferences = services.SkillSettings?.Invoke() ?? Skills.SkillPreferences.Default;
        var skillDiscovery = Services.SkillCatalog.Discover(Skills.SkillSources.Resolve(
            Session.WorkspacePath,
            userDirectory,
            AgentRuntimeServices.ProductSkillsDirectory,
            skillPreferences.Imports));
        var skills = new Skills.SkillSnapshot(skillDiscovery, skillPreferences, mainRoot: !IsGeneralSession());
        Volatile.Write(ref skillSnapshot, skills);
        // The fallback the composer used before this host existed has no reader any more; dropping it keeps a later reload from
        // finding an older list behind the snapshot.
        Volatile.Write(ref preHostSkills, null);
        var breakdown = OrchestrationPrompt.Describe(skills.RootSkills);
        orchestration = breakdown.Text;
        Volatile.Write(ref orchestrationBreakdown, orchestration.Length > 0 ? breakdown : OrchestrationBreakdown.Empty);
        specToolsOn = WorkspaceHasSpecs(Session.WorkspacePath);
        gitToolsOn = !IsGeneralSession();
        var compaction = services.CurrentCompaction();
        var defaults = new AgentOptions();
        var artifactLimits = services.ArtifactLimits?.Invoke()
                             ?? (defaults.Budget.InlineChars, defaults.Budget.PreviewChars);
        var toolSegments = BuildTools();
        var agentDefinitions = DecorateAgents(ResolveAgentDefaults(templates), skills);
        var built = new AgentHost(
            new AgentHostOptions
            {
                Providers = ResolveProvider,
                Tools = toolSegments.All,
                ToolSegments = toolSegments,
                DisabledTools = services.DisabledTools is { } disabledTools ? ToolCatalog.EffectiveDisabled(disabledTools()) : null,
                Layers = layers,
                Policy = Policy,
                ApprovalHandler = handler,
                QuestionHandler = questionHandler,
                Store = services.Store,
                Todos = services.Todos,
                StepCommitter = services.StepCommitter,
                // A General session has no git tools and its repository is shared by every General session, so a review or a
                // step gate there would diff and probe other sessions' changes.
                Reviews = gitToolsOn ? services.Reviews : null,
                // Whether the agent gets the review arguments is a separate decision: with them off the panel can still review a
                // step and a person can still approve one, and the Reviewer kind still reviews the branch.
                AgentReview = gitToolsOn ? services.ReviewToolEnabled : null,
                StepChanges = gitToolsOn ? services.StepChanges : null,
                WorkingTree = services.WorkingTreeChanges,
                SessionWrites = services.SessionWrites,
                SubAgentCheckpoint = gitToolsOn ? services.SubAgentCheckpoint : null,
                StepGatesEnabled = services.StepReviewRequired,
                PlanApprovalRequired = services.PlanApprovalRequired,
                ReviewFix = services.ReviewFix,
                ReviewLimits = services.ReviewLimits,
                ReviewConclusions = services.ReviewConclusions,
                // Same rule as Reviews and StepChanges above: a General session shares its repository with every other
                // General session, so its findings and the gate that reads them do not exist there.
                ReviewFindings = gitToolsOn ? services.ReviewFindings : null,
                ReviewFindingWriter = gitToolsOn ? services.ReviewFindingWriter : null,
                ReviewGuideWriter = gitToolsOn ? services.ReviewGuideWriter : null,
                StepReviewStore = services.StepReviewStore,
                TurnLedger = services.TurnLedger,
                Artifacts = services.Artifacts,
                SessionMessages = services.SessionMessages,
                // A background child outlives the turn that started it, so its events go to the session's own funnel rather than to
                // this turn's channel (which is completed as soon as the turn ends). The funnel registers the tree and delivers each
                // event once to the tab that owns it.
                SessionEvents = OnSessionOwnedEvent,
                Agents = agentDefinitions,
                SpawnModels = services.SpawnModels,
                ModelFallback = services.ModelFallback,
                // The shell's per-request line: never part of the cached prefix or the history.
                DynamicContext = DynamicContext,
                // set_title: the tool exists in every host this runtime builds, so the tool segment stays byte-stable.
                RenameSession = NameSessionAsync,
                Options = new AgentOptions
                {
                    DefaultModel = mainModel,
                    MaxParallelSubAgents = subAgents.MaxParallel,
                    // The policy belongs to the provider this session is pointed at; "auto" is resolved per request afterwards.
                    CacheTtl = services.PromptCacheTtl?.Invoke(mainModel.ProviderId),
                    // compaction (feature B): thresholds relative to each model's effective window. Later saves reach
                    // this host through ApplyCompaction.
                    Compaction = compaction.ToPolicy(services.ContextWindow, services.MaxOutputTokens, services.WireMaxOutputTokens),
                    Budget = OutputBudget.Create(artifactLimits.Item1, artifactLimits.Item2),
                    SendToolImagesToModel = services.SendToolImages ?? (static () => true),
                    ModelInputs = services.ModelInputs,
                },
            });
        appliedCompaction = compaction;
        appliedMaxParallel = subAgents.MaxParallel;

        // A reload rebuilds the host for the same session: the kinds and the prompt layers are new, but the sub-agents that
        // are still alive belong to the conversation, not to the host that spawned them (forge-core "子 Agent 复用").
        // The host being replaced is released here, after the take-over: its approval gate and its stop gate stop outliving
        // the session's runtime instead of waiting for the GC. A receipt turn or a user-child turn may still be unwinding on
        // the old host - HotReloadPrompts refuses a running root turn, not those - which is why AgentHost.Dispose releases
        // only its two silently-closing gates and must not grow a resource that needs the old host to be idle.
        if (host is not null)
        {
            var replaced = host;
            built.SubAgents.TakeOverFrom(replaced.SubAgents);
            replaced.Dispose();
        }

        // From here on a plugin or workflow run of this session can call tools through this session's tool set and handler.
        builtHost = built;
        builtAgentModelRefresh = new AgentModelRefresh(agentDefinitions);
        builtAgentModelRules = AgentModelDefaults(templates);
        services.ToolRouter?.Register(SessionId, this);
        return built;
    }

    /// <summary>Raised (on any thread) when <see cref="PromptsStale"/> changes: a prompt source changed, or a reload was requested.</summary>
    public event Action? PromptsStaleChanged;

    /// <summary>
    /// Whether a template, agent, skill or <c>AGENTS.md</c> file changed after this session's agent host took its prompt
    /// snapshot. False before the first turn (nothing was snapshotted yet).
    /// </summary>
    public bool PromptsStale
    {
        get
        {
            lock (gate)
            {
                return promptsStale;
            }
        }
    }

    /// <summary>
    /// The text of one prompt slot for this session's workspace, or null when the host has no template service. Read when the
    /// session sends a message on the user's behalf (continuing a failed turn), so an edited slot is what goes out, exactly as
    /// the quota automation reads its own slot.
    /// </summary>
    public string? PromptText(string slotId) => services.PromptTemplates?.Resolve(Session.WorkspacePath).Slot(slotId);

    /// <summary>
    /// Re-reads every prompt source: from the next turn on the session runs on a fresh agent host (templates, system slot,
    /// layers, agent kinds, skill index) and the root agent is resumed from the store, so the conversation keeps its context.
    /// The prompt cache of the conversation is lost once (the prefix changed). A running turn is not touched; it ends on the
    /// snapshot it started with. Before the first turn there is nothing to reload (the first build reads the files).
    /// </summary>
    public bool HotReloadPrompts()
    {
        lock (gate)
        {
            // A running turn or child keeps its host (its approval and question handlers live there); the stale flag stays so the
            // reload can be applied once the turn has ended. A background child counts as running until it has reported, not until
            // its last request: it outlives the turn that spawned it, and disposing the host under it would deny it approvals and
            // leave the new host's step-review state without the verdict it is about to write.
            if (disposed || host is null || activeRoot is not null || Volatile.Read(ref outsideChildren) > 0 || host.HasLiveSubAgents)
            {
                return false;
            }

            reloadPending = true;
            reloadBuilt = false;
            promptsStale = false;
        }

        PromptsStaleChanged?.Invoke();
        return true;
    }

    /// <summary>True once the first turn built a host (before that there is nothing to reload).</summary>
    internal bool HasHost
    {
        get
        {
            lock (gate)
            {
                return !disposed && host is not null;
            }
        }
    }

    /// <summary>False while a turn or an outside-turn child holds the host, or a sub-agent of this tree has not reported yet; the same condition <see cref="HotReloadPrompts"/> refuses on.</summary>
    internal bool CanHotReload
    {
        get
        {
            lock (gate)
            {
                return !disposed && host is not null && activeRoot is null && Volatile.Read(ref outsideChildren) == 0 && !host.HasLiveSubAgents;
            }
        }
    }

    private void StartPromptWatch()
    {
        var previous = promptWatcher;
        // The added skill folders are resolved against this session's worktree, the same resolution discovery uses.
        var imports = services.SkillSettings?.Invoke() ?? Skills.SkillPreferences.Default;
        var folders = new List<string>(imports.Imports.Count);
        foreach (var import in Skills.SkillSources.Imports(imports.Imports, Session.WorkspacePath))
        {
            if (!import.IsUnavailable)
            {
                folders.Add(import.Path);
            }
        }

        var watcher = new PromptSourceWatcher(AgentRuntimeServices.UserDirectory(), Session.WorkspacePath, folders);
        watcher.Changed += () => OnPromptSourceChanged(watcher);
        promptWatcher = watcher;
        promptsStale = false;
        watcher.Arm();
        if (previous is not null)
        {
            // Disposed off the build path: a callback of the old watcher may be waiting for the gate this runs under.
            _ = Task.Run(previous.Dispose);
        }
    }

    private void OnPromptSourceChanged(PromptSourceWatcher source)
    {
        lock (gate)
        {
            // A replaced watcher is disposed off-thread, so for a moment it can still signal an edit the new snapshot has read.
            if (disposed || !ReferenceEquals(source, promptWatcher) || (reloadPending && !reloadBuilt) || promptsStale)
            {
                return;
            }

            promptsStale = true;
        }

        PromptsStaleChanged?.Invoke();
    }

    /// <summary>
    /// The kinds the host runs, each with its skill set applied (<see cref="Skills.SkillSnapshot.Decorate"/>): the built-ins
    /// first so a kind that only exists built-in gets its index too, then the resolved template kinds on top (a template of the
    /// same name replaces the built-in, exactly as <c>AgentCatalog</c> merges them). A kind with no skills is returned
    /// unchanged, so the definition of a Scout or a Reviewer is byte for byte what it was before skills existed.
    /// </summary>
    private static IReadOnlyList<AgentDefinition> DecorateAgents(IReadOnlyList<AgentDefinition> resolved, Skills.SkillSnapshot skills)
    {
        var merged = new List<AgentDefinition>(resolved.Count + BuiltInAgents.All.Count);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var definition in resolved)
        {
            if (names.Add(definition.Name))
            {
                merged.Add(skills.Decorate(definition));
            }
        }

        foreach (var definition in BuiltInAgents.All)
        {
            if (names.Add(definition.Name))
            {
                merged.Add(skills.Decorate(definition));
            }
        }

        return merged;
    }

    /// <summary>
    /// Every agent kind of the template snapshot (built-ins, possibly overridden, then user agents) with its
    /// <c>settings.json</c> defaults substituted for the placeholder <c>ModelSettings("default", ...)</c>. An agent whose file
    /// sets an explicit model keeps it. The substituted <see cref="ModelSettings"/> carries the entry's provider id, so an
    /// agent pinned to another provider is routed there by the host's provider factory. These are the sub-agent and review
    /// kinds, so the substitution is the sub-agent resolution (forge-app-settings R11: the unavailable-model fallback and the
    /// thinking floor); without the defaults store the snapshot's definitions are used as they are.
    /// </summary>
    private IReadOnlyList<AgentDefinition> ResolveAgentDefaults(PromptTemplateSet templates)
    {
        if (services.SubAgentDefaults is not { } resolve)
        {
            return templates.Agents;
        }

        var resolved = new List<AgentDefinition>(templates.Agents.Count);
        foreach (var (id, definition, explicitThinking) in templates.ResolvedAgents)
        {
            // The settings key is the template id (the file name), never derived from the name, so every agent has one.
            if (string.Equals(definition.Model.Model, "default", StringComparison.OrdinalIgnoreCase) &&
                resolve(id) is { } model)
            {
                // A file that sets thinking keeps it; the settings default then only picks the model and provider.
                resolved.Add(definition with { Model = explicitThinking ? model with { Thinking = definition.Model.Thinking } : model });
            }
            else
            {
                resolved.Add(definition);
            }
        }

        return resolved;
    }

    /// <summary>
    /// Which kinds take their model from the settings page: the templates that left <c>ModelSettings("default", …)</c> in place,
    /// keyed by the kind's name with the template id the defaults are stored under, plus whether the template pinned its thinking
    /// step (a pinned step survives a settings change, as it does at build time). A template with an explicit model is absent and
    /// is never touched by <see cref="RefreshAgentModels"/>.
    /// </summary>
    private static Dictionary<string, AgentModelDefault> AgentModelDefaults(PromptTemplateSet templates)
    {
        var rules = new Dictionary<string, AgentModelDefault>(templates.ResolvedAgents.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var (id, definition, explicitThinking) in templates.ResolvedAgents)
        {
            // The root agent's model is resolved when the host is built (a changed Main row reaches a new session / a hot
            // reload, not a running root); refreshing it here would make the catalog disagree with the running root.
            if (!string.Equals(id, AgentIds.Main, StringComparison.Ordinal)
                && string.Equals(definition.Model.Model, AgentCatalogue.ConfiguredModelPlaceholder, StringComparison.OrdinalIgnoreCase))
            {
                rules[definition.Name] = new AgentModelDefault(id, explicitThinking);
            }
        }

        return rules;
    }

    /// <summary>
    /// What one agent of this runtime would send: the tools its next request carries and what those, its MCP servers and its
    /// prompt sources cost in context, read from the host that was built (the same snapshot the model is sent); empty until the
    /// first turn built the host. The size is the definition text, not a call count.
    /// <para>The tool surface is <see cref="AgentHost.SelectTools"/> - the same selection the next request runs - so a tool the
    /// agent does not hold (another kind's, a switched-off one, an extension tool below the root) is never counted, and a tool it
    /// reaches only inside <c>run_code</c> is listed with a zero size. The prompt rows follow the same rule: the rendering block
    /// belongs to the root's role alone (<see cref="WithOrchestration"/>), and each agent gets the skill index its own role carries
    /// - the root's with its routing tail, a kind's bare index (<see cref="Skills.SkillSnapshot.Decorate"/>) - sized apart from the
    /// role text it was appended to.</para>
    /// <para>The catalog those tools are named by is <see cref="ToolCatalog.Describe"/> - the settings page's own list - so the
    /// window and the page can never disagree about what a tool is or where it belongs. Tools the catalog does not know are
    /// left unsized rather than guessed at.</para>
    /// </summary>
    internal ResourceUsage DescribeUsage(AgentUsageScope scope, IReadOnlyDictionary<string, int>? toolCalls = null)
    {
        AgentHost? current;
        lock (gate)
        {
            current = disposed ? null : builtHost;
        }

        if (current is null)
        {
            return ResourceUsage.Empty;
        }

        // A non-root agent runs the decorated definition (its kind's skill index and its `skill` tool), so the window has to
        // measure that one too; the root's role is decorated at resume time with the root index instead. The index row is the
        // split the decoration already built, and the role row is the agent's own text without it, so the two rows add up to
        // exactly the prompt that agent runs.
        var snapshot = Volatile.Read(ref skillSnapshot);
        var original = scope.Definition;
        OrchestrationBreakdown kindIndex = OrchestrationBreakdown.Empty;
        var definition = original is not null && scope.Depth > 0 && snapshot is not null
            ? snapshot.Decorate(original, out kindIndex)
            : scope.Definition;
        var selected = current.SelectTools(definition, scope.Depth, scope.IsUserSession);
        var (groups, servers) = ResourceUsageBuilder.Tools(ToolCatalog.Describe(services), selected.Tools, selected.Scripted, toolCalls);
        // The agent's own definition text is a prompt layer like any other; the root's is empty unless the user picked a kind.
        var own = kindIndex.Text.Length == 0 ? definition : original;
        var role = own is { Prompt.Length: > 0 } roleDefinition
            ? new PromptUsageRow(
                PromptUsageKind.Role,
                UsageSize.Of(roleDefinition.Prompt),
                Label: ResourceInspectorStrings.PromptRoleLabel(roleDefinition.Name))
            : null;
        var root = scope.Depth == 0;
        // The routing/skill block is skipped for a root whose kind cannot call the skill tool, exactly as WithOrchestration skips
        // it; the rendering block is the root's in either case. A kind's own index is the one its role was decorated with.
        var skillRows = root
            ? OrchestrationPrompt.CanLoadSkills(definition) ? Volatile.Read(ref orchestrationBreakdown) : null
            : kindIndex;
        return new ResourceUsage(groups, servers, ResourceUsageBuilder.Prompts(
            Volatile.Read(ref builtLayers),
            skillRows,
            Volatile.Read(ref promptFiles),
            role));
    }

    // ISessionToolScope: what the router reads. The tool set is the live one (built-ins plus the current external tools).
    IApprovalPolicy ISessionToolScope.Policy => Policy;

    IApprovalHandler? ISessionToolScope.ApprovalHandler
    {
        get
        {
            lock (gate)
            {
                return approvalHandler;
            }
        }
    }

    /// <summary>
    /// A plugin or workflow call of a child session reaches this scope through the child's alias; the requester names that
    /// session so its card can sit in its own tab, while the tools and the policy stay this root's.
    /// </summary>
    ValueTask<ApprovalDecision> ISessionToolScope.RequestApprovalAsync(string requesterSessionId, ApprovalRequest request, CancellationToken ct)
    {
        SessionApprovalHandler? handler;
        lock (gate)
        {
            handler = disposed ? null : approvalHandler;
        }

        return handler is null
            ? ValueTask.FromResult(ApprovalDecision.Deny)
            : handler.RequestAsync(request, requesterSessionId, ct);
    }

    // IAgentSessionScope: what this runtime's approval and question handlers read about its user-driven child sessions.
    string? IAgentSessionScope.CurrentChildSessionId => currentUserChild.Value?.SessionId is { Length: > 0 } id ? id : null;

    string? IAgentSessionScope.ChildSessionTitle(string sessionId)
    {
        lock (gate)
        {
            return userChildren.TryGetValue(sessionId, out var title) ? title : null;
        }
    }

    IReadOnlyList<string> IAgentSessionScope.ChildSessionIds
    {
        get
        {
            lock (gate)
            {
                return [.. userChildren.Keys];
            }
        }
    }

    ITool? ISessionToolScope.FindTool(string toolName)
    {
        AgentHost? current;
        lock (gate)
        {
            current = disposed ? null : builtHost;
        }

        return current is not null && current.Tools.TryGet(toolName, out var tool) ? tool : null;
    }

    /// <summary>
    /// The tools that come from outside Core: the extension host's plugin tools, the <c>run_code</c> proxy and, once the
    /// approval wiring exists, the three extension tools, then the git tools. Recomputed on every registration change so a hot reload reaches
    /// the loop before its next model request.
    /// <para>
    /// The <c>run_code</c> proxy gets its own registry, collected in the same pass (wave W14): the extension host's plugin
    /// tools (whole, write and execute ones included, minus names the session already owns) plus the file and shell tools (the
    /// writable ones included), the web tools, the read-only git tools (except <c>git_diff</c>) and the MCP adapters (see
    /// <see cref="CodeModeTools"/>). The git write tools and the extension authoring tools stay out
    /// of that registry entirely, so the script cannot even name them; an inner call still goes through the session's
    /// approval path.
    /// (<c>readOnlyTools</c>) restricted to the adapters this turn offers; the MCP search tool is not an adapter and is left
    /// out (a script has no prompt budget to save). The registry also honours the user's tool switches live.
    /// </para>
    /// </summary>
    private ExternalTools CollectExternalTools()
    {
        // Three segments, in this order in the tool array: the always-present tools, the conditional built-ins, then what comes
        // from outside the product. A change in a later segment (an MCP server connecting, a plugin installed) leaves every
        // earlier definition where it was, so the prompt cache only breaks from that position on.
        var fixedTools = new List<ITool>();
        var conditional = new List<ITool>();
        var plugins = services.HostClient?.Tools ?? [];
        IReadOnlyList<ITool> web = [];
        fixedTools.AddRange(services.FileTools);
        if (services.RepoMap is { } repoMap)
        {
            fixedTools.Add(repoMap);
        }

        fixedTools.Add(skillTool ??= new SkillTool(() => Volatile.Read(ref skillSnapshot)));
        if (services.Providers is { } providerCatalog)
        {
            fixedTools.Add(new ModelsTool(providerCatalog, services.IsModelHidden));
        }
        if (services.HostClient is not null && services.Approvals?.Extensions is { } extensions)
        {
            conditional.AddRange(ExtensionTools.Create(extensions));
        }

        if (services.Git is { } git)
        {
            if (gitToolsOn)
            {
                conditional.AddRange(git.All);
            }
        }

        IReadOnlyList<ITool> specTools = [];
        if (specToolsOn)
        {
            specTools = services.SpecTools.All;
            conditional.AddRange(specTools);
        }

        // The code-intelligence tools, for a workspace whose language has a server: five definitions that ask the editor's
        // pool a question a lexical search cannot. Empty rather than failing when nothing can answer.
        IReadOnlyList<ITool> codeToolsList = [];
        if (services.CodeTools is { } codeTools)
        {
            codeToolsList = codeTools(Session.WorkspacePath);
            conditional.AddRange(codeToolsList);
        }

        if (gitToolsOn)
        {
            conditional.AddRange(services.ReviewTools);
        }

        if (services.WebTools is { } webTools)
        {
            web = webTools();
            conditional.AddRange(web);
        }

        if (services.Antigravity is { } antigravity)
        {
            // One channel per session: created on the first host that offers the tool, kept across host rebuilds, and
            // released with the session. Its process starts on the first delegation, not here.
            if (antigravityChannel is not { } channel)
            {
                channel = antigravity.CreateChannel(Session.WorkspacePath);
                channel.QuotaChanged += OnAntigravityQuotaChanged;
                antigravityChannel = channel;
            }

            conditional.Add(new AntigravityTool(channel, Policy, approvalHandler, antigravity.Defaults));
        }

        // A plugin tool never shadows a tool the product owns: the names above win, as they did when plugins came first in
        // one list and the later duplicate replaced the earlier.
        var tools = new List<ITool>(fixedTools.Count + conditional.Count + plugins.Count + 8);
        tools.AddRange(fixedTools);
        tools.AddRange(conditional);
        var owned = new HashSet<string>(tools.Count, StringComparer.Ordinal);
        foreach (var tool in tools)
        {
            owned.Add(tool.Definition.Name);
        }

        var outside = new List<ITool>();
        if (services.HostClient is not null)
        {
            foreach (var plugin in plugins)
            {
                if (!owned.Contains(plugin.Definition.Name))
                {
                    outside.Add(plugin);
                }
            }
        }

        tools.AddRange(outside);

        // Last, so every tool above keeps its name when an MCP server advertises the same one (AppendMcpTools drops the MCP
        // copy), and because the selection is the only part of this list that changes on its own.
        var mcpTools = new List<ITool>();
        if (services.Mcp is { } mcp)
        {
            var mcpStart = tools.Count;
            AppendMcpTools(tools, mcp);
            for (var index = mcpStart; index < tools.Count; index++)
            {
                outside.Add(tools[index]);
            }

            foreach (var tool in tools)
            {
                if (tool is McpToolAdapter)
                {
                    mcpTools.Add(tool);
                }
            }
        }

        // The script surface is decided in one place, from the same sources this list is built from (see CodeModeTools).
        IReadOnlyList<ITool> gitTools = services.Git is { } gitForScripts && gitToolsOn ? gitForScripts.All : [];
        var scriptTools = CodeModeTools.Collect(
            plugins,
            services.FileTools,
            web,
            gitTools,
            mcpTools,
            ReservedScriptNames(web),
            services.RepoMap,
            codeToolsList,
            specTools);

        // A script needs something to call: with nothing to fan out over, run_code would be a prompt line that can only
        // compute. Its own surface is not part of the loop's tools, only the proxy holds it.
        CodeModeToolRegistry? surface = null;
        if (services.HostClient is { } hostClient && scriptTools.Count > 0)
        {
            surface = new CodeModeToolRegistry(scriptTools, CurrentCodeMode, services.DisabledTools);
            conditional.Add(hostClient.CreateRunCodeTool(surface, RunCodeOptions()));
        }

        LogCodeModeSurface(scriptTools, surface);
        IReadOnlyList<ITool> candidates = surface is null ? [] : scriptTools;
        var scriptOnly = ScriptOnlyNames(candidates);
        Volatile.Write(ref scriptCandidates, candidates);
        Volatile.Write(ref publishedScriptOnly, scriptOnly);
        return new ExternalTools(fixedTools, conditional, outside) { ScriptOnly = scriptOnly };
    }

    /// <summary>The script candidates of the last collection (empty without <c>run_code</c>) and the script-only names it
    /// published, so a turn can tell whether the visible-tool list or the host's state moved the placement since.</summary>
    private IReadOnlyList<ITool> scriptCandidates = [];

    private IReadOnlySet<string> publishedScriptOnly = new HashSet<string>(StringComparer.Ordinal);

    /// <summary>
    /// The tools an agent holding <c>run_code</c> reaches only through scripts: every script candidate the visible-tool list
    /// admits, except the direct surface (<see cref="CodeModeTools.IsAlwaysDirect"/>: the file and shell tools, the reads
    /// that end the step in one call, <c>repo_map</c>, the code-intelligence tools and this session's spec tools) - a step of
    /// its own is a direct call. Empty while scripts cannot run - the host starting, failed or absent, or run_code switched off - so the surface is
    /// then exactly the direct one.
    /// </summary>
    private IReadOnlySet<string> ScriptOnlyNames(IReadOnlyList<ITool> candidates)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        if (!ScriptsReachable || candidates.Count == 0)
        {
            return names;
        }

        var settings = CurrentCodeMode();
        foreach (var tool in candidates)
        {
            var name = tool.Definition.Name;
            if (!CodeModeTools.IsAlwaysDirect(name, services.SpecTools.All) && settings.Allows(name))
            {
                names.Add(name);
            }
        }

        return names;
    }

    /// <summary>
    /// Scripts can run (the extension host is connected) and the user has not switched <c>run_code</c> off: only then is a
    /// tool offered in scripts alone. Every other state publishes the direct surface.
    /// </summary>
    private bool ScriptsReachable =>
        services.HostClient is { Status: HostStatus.Running }
        && !(services.DisabledTools is { } disabled && ToolCatalog.EffectiveDisabled(disabled()).Contains(ToolCatalog.RunCode));

    /// <summary>
    /// Republishes when the placement the current settings and host state call for differs from the published one (the
    /// visible-tool list is read live, so a narrowed list moves a tool back to the direct surface on the next turn). A host
    /// with something running keeps its surface until the next turn start, which calls this again.
    /// </summary>
    private void RefreshPlacement(AgentHost target)
    {
        if (ToolSurfaceBusy(target))
        {
            return;
        }

        if (!ScriptOnlyNames(Volatile.Read(ref scriptCandidates)).SetEquals(Volatile.Read(ref publishedScriptOnly)))
        {
            target.ReplaceExternalTools(CollectExternalTools());
        }
    }

    /// <summary>The last surface diagnostic written, so a republish that changes nothing stays silent.</summary>
    private string? codeModeDiagnostic;

    /// <summary>
    /// Why <c>run_code</c> is, or is not, in this session's tool set — on one line, once per change of the answer. The three
    /// layers that can remove it fail quietly: a JIT layout that cannot be located leaves <see cref="services.HostClient"/>
    /// null, an empty candidate set drops the proxy, and a stored tool switch removes individual callables. Without this line
    /// all three read as "the model never chose it", which is the one conclusion that must not be reached by accident.
    /// </summary>
    private void LogCodeModeSurface(IReadOnlyList<ITool> candidates, CodeModeToolRegistry? surface)
    {
        var hidden = new List<string>();
        if (surface is not null)
        {
            foreach (var candidate in candidates)
            {
                if (!surface.TryGet(candidate.Definition.Name, out _))
                {
                    hidden.Add(candidate.Definition.Name);
                }
            }
        }

        var text = "codemode host=" + (services.HostClient is null ? "absent" : "ready")
            + " run_code=" + (surface is null ? "absent" : "registered")
            + " candidates=" + candidates.Count.ToString(CultureInfo.InvariantCulture)
            + " callable=" + (surface?.Tools.Count ?? 0).ToString(CultureInfo.InvariantCulture)
            + " hidden=" + (hidden.Count == 0 ? "none" : string.Join('/', hidden));
        if (string.Equals(text, codeModeDiagnostic, StringComparison.Ordinal))
        {
            return;
        }

        codeModeDiagnostic = text;
        AppLogs.Session.ZLogInformation($"{text}");
    }

    /// <summary>
    /// The names a plugin tool may not take on the script surface: every name the session resolves to something other than
    /// a plugin tool (Core built-ins, the approval policy's rules, the file, git, PR, web and extension authoring tools).
    /// In the session's registry such a name belongs to the built-in; on the script surface the plugin's tool would be
    /// executed under the built-in's approval rule, so the plugin copy is left out there.
    /// </summary>
    private HashSet<string> ReservedScriptNames(IReadOnlyList<ITool> web)
    {
        var reserved = new HashSet<string>(SessionRules.Keys, StringComparer.Ordinal);
        reserved.UnionWith(ToolCatalog.CoreNames);
        reserved.UnionWith([ExtensionToolNames.List, ExtensionToolNames.Stage, ExtensionToolNames.Manage]);
        AddNames(reserved, services.FileTools);
        reserved.Add(SkillTool.Name);
        reserved.Add(ModelsTool.Name);
        if (services.RepoMap is { } repoMap)
        {
            reserved.Add(repoMap.Definition.Name);
        }

        // A plugin tool named `find_references` would run under the built-in's approval rule on the script surface while the
        // session resolves the built-in one, which is the mismatch this whole method exists to prevent.
        reserved.UnionWith(CodeIntelligenceTools.Names);
        AddNames(reserved, services.SpecTools.All);
        AddNames(reserved, services.ReviewTools);
        AddNames(reserved, web);
        if (services.Git is { } git)
        {
            AddNames(reserved, git.All);
        }

        return reserved;

        static void AddNames(HashSet<string> into, IReadOnlyList<ITool> tools)
        {
            foreach (var tool in tools)
            {
                into.Add(tool.Definition.Name);
            }
        }
    }

    /// <summary>The three script dials of the <c>tools</c> section right now; the defaults when the runtime has no store.</summary>
    private CodeModeSettings CurrentCodeMode() => services.CodeMode?.Invoke() ?? CodeModeSettings.Default;

    /// <summary>
    /// The <c>run_code</c> options: the script budgets read live from the <c>tools</c> section, so a settings change reaches
    /// the next turn's description (it states the numbers) and every later script without a new session host. The two
    /// timeouts keep the proxy's own defaults; they are not user-facing dials.
    /// </summary>
    private RunCodeProxyOptions RunCodeOptions()
    {
        if (services.CodeMode is null)
        {
            return new RunCodeProxyOptions();
        }

        return new RunCodeProxyOptions { ExecutionProvider = () => CurrentCodeMode().ToExecution() };
    }

    /// <summary>How long a turn waits for an extension host that is still starting (it is usually up in one to two seconds).</summary>
    internal static readonly TimeSpan ScriptHostWait = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Returns once the extension host is not starting any more - running, failed or stopped - or after
    /// <see cref="ScriptHostWait"/>; at once when there is no host or it is not starting. The turn goes on either way: a
    /// host that is late leaves this turn on the direct surface, the way a missing one does.
    /// </summary>
    internal async Task WaitForScriptHostAsync(CancellationToken ct)
    {
        if (services.HostClient is not { } client || client.Status != HostStatus.Starting)
        {
            return;
        }

        var settled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnStatus(HostStatus status, string? detail)
        {
            if (status != HostStatus.Starting)
            {
                settled.TrySetResult();
            }
        }

        client.StatusChanged += OnStatus;
        try
        {
            if (client.Status != HostStatus.Starting)
            {
                return;
            }

            await settled.Task.WaitAsync(ScriptHostWait, ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
        }
        finally
        {
            client.StatusChanged -= OnStatus;
        }
    }

    /// <summary>Connecting or losing the extension host moves the work tools between scripts and the direct surface.</summary>
    private void OnHostStatusChanged(HostStatus status, string? detail) => OnToolsChanged();

    /// <summary>
    /// A plugin was registered or unregistered (or an approved extension went live, or the extension host came or went): hand
    /// the new external tool surface to the host when nothing runs on it. While a turn, a child or a sub-agent runs, the
    /// surface stays as it is - it is bytes of the cached prefix - and the change is applied at the next turn start (see
    /// <see cref="ApplyStaleTools"/>). A host event must never take the app down, so a failure is traced and the next change
    /// retries.
    /// </summary>
    private void OnToolsChanged()
    {
        lock (gate)
        {
            if (disposed || host is not { } target)
            {
                return;
            }

            if (ToolSurfaceBusy(target))
            {
                toolsStale = true;
                return;
            }

            toolsStale = false;
            try
            {
                target.ReplaceExternalTools(CollectExternalTools());
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                AppLogs.Session.ZLogWarning($"the external tool surface could not be replaced: {exception.Message}");
            }
        }
    }

    /// <summary>The tool surface one session runs with (see <see cref="CollectExternalTools"/>).</summary>
    internal ExternalTools BuildTools() => CollectExternalTools();

    /// <summary>
    /// This session's Antigravity conversation, or null before a host offered the tool. The resource window reads its last
    /// quota reading; the conversation itself is used only by the tool.
    /// </summary>
    internal AntigravityChannel? AntigravityChannel => antigravityChannel;

    /// <summary>
    /// This session's ACP conversation, built on the first model request that names an ACP provider and released with the
    /// session (forge-acp R2). It lives on the runtime rather than in the host, so a rebuilt host (prompt reload) keeps the
    /// agent session; the model list probe reads its last config options.
    /// </summary>
    internal AcpChannel? AcpChannel => acpChannel;

    /// <summary>
    /// The provider for one model request. An ACP provider is the session's channel wrapped in <see cref="AcpProvider"/>
    /// (forge-acp); every HTTP provider still comes from the composition root's factory.
    /// </summary>
    private IChatProvider ResolveProvider(ModelSettings model)
    {
        var catalog = services.Providers?.Invoke();
        var connected = catalog?.Find(model.ProviderId) ?? catalog?.Default;
        if (connected is { Protocol: ProviderProtocol.Acp } && connected.Definition.Acp is { } acp)
        {
            return AcpProviderFor(connected, acp);
        }

        return services.ProviderFactory(model);
    }

    /// <summary>
    /// The ACP provider of this session: one channel (one child process and one ACP session) per provider, created lazily on
    /// the first turn that names it. Switching to another ACP provider replaces the channel; the runtime releases it, so its
    /// occupancy claim and its child go with it.
    /// </summary>
    private AcpProvider AcpProviderFor(ConnectedProvider provider, AcpProviderConfig acp)
    {
        if (acpChannel is null || !string.Equals(acpProviderId, provider.Id, StringComparison.Ordinal))
        {
            acpChannel?.Shutdown();
            acpChannel = new AcpChannel(
                new AcpSessionOptions
                {
                    Command = acp.Command,
                    Arguments = acp.Arguments,
                    Environment = acp.Environment,
                    DataDirectory = acp.DataDirectory,
                    AgentId = acp.AgentId,
                    AgentVersion = acp.AgentVersion,
                    ClientVersion = services.ClientVersion,
                    SessionId = SessionId,
                    ProviderId = provider.Id,
                    WorkingDirectory = Session.WorkspacePath,
                    Branch = Session.Branch,
                },
                services.ProviderSessions ?? services.Store as IProviderSessionStore,
                AcpTranscriptSummaryAsync);
            acpProviderId = provider.Id;
        }

        return new AcpProvider(provider.Id, acpChannel);
    }

    /// <summary>
    /// Forge's bounded transcript summary, prefixed to the first prompt of an agent session that was started fresh where a
    /// continuation could not be used (forge-acp R7): the agent's own context copy is gone and Forge's messages are the only
    /// record of what came before. It summarizes only completed text (assistant replies and tool results), newest last, and
    /// stops at <see cref="AcpSummaryChars"/> characters; null when there is nothing to summarize.
    /// </summary>
    private async Task<string?> AcpTranscriptSummaryAsync(CancellationToken ct)
    {
        const int maxMessages = 24;
        const int maxChars = 4000;
        var recent = new Queue<string>(maxMessages);
        try
        {
            await foreach (var stored in services.Store.ReadAsync(SessionId, 1, null, ct).ConfigureAwait(false))
            {
                var text = new System.Text.StringBuilder();
                foreach (var block in stored.Message.Content)
                {
                    switch (block)
                    {
                        case TextBlock value when value.Text.Trim().Length > 0:
                            text.Append(value.Text.Trim());
                            break;
                        case ToolResultBlock result when result.Text.Trim().Length > 0:
                            text.Append("[tool] ").Append(result.Text.Trim());
                            break;
                    }
                }

                if (text.Length == 0)
                {
                    continue;
                }

                var role = stored.Message.Role switch
                {
                    MessageRole.User => "user",
                    MessageRole.Assistant => "assistant",
                    MessageRole.Tool => "tool",
                    _ => "note",
                };
                if (recent.Count == maxMessages)
                {
                    recent.Dequeue();
                }

                recent.Enqueue($"{role}: {text}");
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException and not OperationCanceledException)
        {
            return null;
        }

        if (recent.Count == 0)
        {
            return null;
        }

        // The last entry is the user message this turn is about to send; drop it so the summary is what came before.
        var entries = recent.ToArray();
        var count = entries.Length > 1 ? entries.Length - 1 : 0;
        var builder = new System.Text.StringBuilder();
        builder.Append("Earlier in this Forge session (bounded summary of the transcript before this message; the rest is in Forge's own transcript):");
        for (var index = count - 1; index >= 0; index--)
        {
            var candidate = entries[index];
            if (candidate.Length > maxChars / 2)
            {
                candidate = candidate[..(maxChars / 2)] + "…";
            }

            if (builder.Length + candidate.Length + 1 > maxChars)
            {
                break;
            }

            builder.Append('\n').Append(candidate);
        }

        return builder.Length > 0 && count > 0 ? builder.ToString() : null;
    }

    /// <summary>Raised on a background thread when a new Antigravity quota reading lands.</summary>
    public event Action? AntigravityQuotaChanged;

    private void OnAntigravityQuotaChanged() => AntigravityQuotaChanged?.Invoke();

    /// <summary>
    /// The host's currently published tool registry: a new instance exactly when a new tool set was published, so its identity
    /// can be compared across turns to prove that the prompt cache was (or was not) invalidated. Null before the first turn.
    /// </summary>
    internal ToolRegistry? PublishedTools
    {
        get
        {
            lock (gate)
            {
                return disposed ? null : builtHost?.Tools;
            }
        }
    }

    public void Dispose()
    {
        SessionApprovalHandler? handler;
        ExtensionHostClient? client;
        SessionQuestionHandler? questionDisposable;
        string[] aliases;
        AgentHost? hostToRelease;
        AgentHost? builtToRelease;
        AntigravityChannel? antigravityToRelease;
        AcpChannel? acpToRelease;
        // A spawned child outlives the turn that started it, so dropping the host is not enough to end it: it is asked to
        // stop here, before the store and the tool router this runtime shares are released under it.
        if (CloseBackgroundChildren("the session is closing") > 0)
        {
            AppLogs.Session.ZLogInformation($"{SessionId}: background sub-agents stopped with the runtime");
        }

        lock (gate)
        {
            disposed = true;
            aliases = [.. childSessions.Values];
            childSessions.Clear();
            builtToRelease = builtHost;
            builtHost = null;
            hostToRelease = host;
            host = null;
            root = null;
            promptWatcher?.Dispose();
            promptWatcher = null;
            handler = approvalHandler;
            approvalHandler = null;
            questionDisposable = questionHandler;
            questionHandler = null;
            client = listenedClient;
            listenedClient = null;
            antigravityToRelease = antigravityChannel;
            antigravityChannel = null;
            acpToRelease = acpChannel;
            acpChannel = null;
            acpProviderId = null;
        }

        if (services.CompactionChanges is { } changes)
        {
            changes.Changed -= OnCompactionChanged;
        }

        services.ToolRouter?.Unregister(SessionId, this);
        foreach (var alias in aliases)
        {
            services.ToolRouter?.Unregister(alias, this);
        }

        if (client is not null)
        {
            client.ToolsChanged -= OnToolsChanged;
            client.StatusChanged -= OnHostStatusChanged;
        }

        // Releasing the runtime withdraws this session's approval cards; every waiting loop then sees a denial.
        handler?.Dispose();
        questionDisposable?.Dispose();

        // The hosts this runtime built are dropped with it: their approval gate and their stop gate are released here,
        // after the handler withdrew its cards, so an approval still unwinding ends in the same denial it already sees
        // and only then hands its gate over. Both fields usually name the same host; disposing it twice is a no-op.
        hostToRelease?.Dispose();
        builtToRelease?.Dispose();

        // The Antigravity conversation goes with the session. It is released asynchronously: stopping the child may take a
        // moment, and this disposal runs on the UI thread.
        if (antigravityToRelease is not null)
        {
            antigravityToRelease.QuotaChanged -= OnAntigravityQuotaChanged;
            antigravityToRelease.Shutdown();
        }

        // The ACP conversation goes with the session too: its child process tree is killed and the provider's occupancy claim
        // is dropped (forge-acp R2). Asynchronous for the same reason the Antigravity channel is.
        acpToRelease?.Shutdown();

        // The session's own temporary folder goes with it: what a compiler or a package manager left there is exactly what
        // nobody will read again. Best effort - a child that still holds a file keeps the folder alive, and the housekeeping
        // automation collects it once nothing uses it.
        if (!SessionScratch.Remove(ScratchDirectory))
        {
            AppLogs.Session.ZLogWarning($"{SessionId}: the session scratch folder could not be removed and is left for housekeeping");
        }
    }

    /// <summary>
    /// Tool rules that need no approval card: the session checklist (the app's own state, not a workspace file) and the
    /// extension tools that only stage a draft or switch a plugin off - their real gate is the plugin approval card the
    /// authoring service puts in front of the user. <c>extension_manage</c>'s delete operation keeps asking, through the tool's
    /// own IToolCallConfirmation: that card is the deletion
    /// confirmation. Every other call goes through <see cref="DefaultApprovalPolicy"/>, which allows a read-only call and any
    /// write or execution that stays inside the workspace.
    /// <para>The git, PR and web tools are deliberately absent: they name no path, so they are inside the workspace by the
    /// policy's reading and need no card.</para>
    /// </summary>
    private static readonly Dictionary<string, ApprovalMode> SessionRules = CreateRules();

    /// <summary>
    /// The policy this session's agent loop and its plugin/workflow calls evaluate: the rules above, then the workspace
    /// boundary and the user's global mode. Built once per runtime; the mode is read from the services on every evaluation, so
    /// the settings page reaches a running session without a restart.
    /// </summary>
    private IApprovalPolicy? policy;

    /// <summary>
    /// The sessions whose turn right now was started by an automation. Keyed by session, not by runtime: one runtime is
    /// shared by the root's tab and every agent tab of it, and a user typing in one of those tabs while an automation runs
    /// in another must still be asked. A card belongs to the session that asked (see <c>AgentSessionCardOwner</c>), so the
    /// handlers look this up by that id - a sub-agent's call maps to its root, and is refused along with it.
    /// </summary>
    private readonly HashSet<string> unattendedSessions = new(StringComparer.Ordinal);

    private readonly Lock unattendedGate = new();

    /// <summary>Whether the turn of <paramref name="sessionId"/> was started by an automation (see <see cref="unattendedSessions"/>).</summary>
    internal bool IsUnattendedTurn(string sessionId)
    {
        lock (unattendedGate)
        {
            return unattendedSessions.Contains(sessionId);
        }
    }

    /// <summary>
    /// Marks <paramref name="sessionId"/>'s current turn as an automation's, or clears it again. The automation turn itself
    /// sets and clears it around its own run, so a turn that outlives its tab stays marked.
    /// </summary>
    internal void MarkUnattendedTurn(string sessionId, bool unattended)
    {
        lock (unattendedGate)
        {
            if (unattended)
            {
                unattendedSessions.Add(sessionId);
            }
            else
            {
                unattendedSessions.Remove(sessionId);
            }
        }
    }


    private IApprovalPolicy Policy => policy ??= CreatePolicy(services.ToolPermissionMode);

    /// <summary>
    /// The session policy for a given mode source (null means the workspace mode). Built in one place so the rules the app
    /// really runs are the rules a test can pin - a hand-written rule table in a test would pass while the session's own table
    /// lost a confirmation.
    /// </summary>
    internal static IApprovalPolicy CreatePolicy(Func<ToolPermissionMode>? mode) =>
        new DefaultApprovalPolicy { ToolRules = SessionRules, Mode = mode };

    private static Dictionary<string, ApprovalMode> CreateRules()
    {
        var rules = new Dictionary<string, ApprovalMode>(StringComparer.Ordinal)
        {
            [TodoTool.Name] = ApprovalMode.Allow,
            [AskUserTool.Name] = ApprovalMode.Allow,

            // Naming the session is the app's own tab label, not workspace state: it writes no file, moves no branch, and
            // the model is asked to do it once, so a card here would be an interruption with nothing to decide.
            [SetTitleTool.Name] = ApprovalMode.Allow,

            // Delivering a session message is what the user's own @ mention authorized: the approval card belongs to the
            // target's tools, which go through this session's policy like every other call of that turn (forge-core
            // "session messaging": the delivery itself raises no approval card).
            [SessionReplies.ToolName] = ApprovalMode.Allow,

            // No rule for extension_manage: the app allows it, and the tool raises the confirmation for its own delete operation
            // through IToolCallConfirmation. A name-keyed Ask here would also put a card in front of `disable`.

        };
        foreach (var name in ExtensionToolNames.AllowedWithoutAsking)
        {
            rules[name] = ApprovalMode.Allow;
        }

        return rules;
    }

}

/// <summary>Stands in for a provider when none is configured, so a turn fails with one clear sentence instead of a null.</summary>
/// <summary>The root agent instance's cumulative usage and model-streaming time, with the instance they belong to (a rebuilt root is a different one, counting from zero) and the seq of the last message that instance persisted — the turn's exact stream position, 0 when nothing did.</summary>
internal readonly record struct RootCounters(
    TokenUsage Usage,
    TimeSpan Stream,
    object? Instance,
    long LastSeq = 0,
    int ReplyChars = 0,
    bool HasFolded = false,
    int ElidedCount = 0)
{
    public static RootCounters None { get; } = new(TokenUsage.Empty, TimeSpan.Zero, null);
}

/// <summary>
/// How one kind takes its model from the settings page: the template id its <c>agents</c> entry is keyed by, and whether the
/// template pinned its thinking step (a pinned step survives a settings change, as it does at build time).
/// </summary>
internal readonly record struct AgentModelDefault(string TemplateId, bool ExplicitThinking);
