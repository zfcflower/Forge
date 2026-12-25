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

internal sealed partial class SessionRuntime
{
    /// <summary>
    /// Brings the web tools <paramref name="target"/> holds in line with the web settings: when the names the factory
    /// offers now differ from the held ones (<c>web_search</c> appearing because a backend became usable, or vanishing
    /// because it no longer is), the external set is collected afresh and published. Otherwise nothing is published, so
    /// the tool set version (and the prompt cache) survives an unrelated settings edit. Runs at the start of every turn
    /// with the gate held; a host with something running keeps its set until it ends, and <c>web_search</c>'s per-call
    /// backend read answers "not configured" if the backend went away meanwhile. A failure is traced and the next turn
    /// retries.
    /// </summary>
    /// <summary>
    /// Refreshes <see cref="specToolsOn"/> and <see cref="verifySpecsOn"/> when an idle host starts a new turn, so a
    /// workspace that gained its first spec or <c>.forge/verification.json</c> outside this session picks up the full
    /// spec and verification tool surface without rebuilding the host. Caller holds <see cref="gate"/>.
    /// </summary>
    private void RefreshWorkspaceTools(AgentHost target)
    {
        if (ToolSurfaceBusy(target) || (specToolsOn && verifySpecsOn))
        {
            return;
        }

        var nextSpecs = specToolsOn || WorkspaceHasSpecs(WorkingDirectory);
        var nextVerify = verifySpecsOn || WorkspaceHasVerification(WorkingDirectory, nextSpecs);
        if (nextSpecs == specToolsOn && nextVerify == verifySpecsOn)
        {
            return;
        }

        specToolsOn = nextSpecs;
        verifySpecsOn = nextVerify;
        PublishExternalTools(target);
    }

    /// <summary>
    /// Immediately exposes the spec and verification tools on the live host after a tool call that could have created
    /// the workspace's first spec or <c>.forge/verification.json</c>, matching <see cref="SearchMcpTools"/>'s same-turn
    /// publication pattern (filesystem probes run outside <see cref="gate"/>).
    /// </summary>
    private void RefreshWorkspaceToolsAfterTool(AgentHost target, AgentEvent value)
    {
        if (value is not AgentToolFinished { Result.IsError: false } finished)
        {
            return;
        }

        if (finished.Call.Name is not ("spec_edit" or "write" or "edit" or "patch" or "run_code" or "shell"))
        {
            return;
        }

        bool currentSpecs;
        bool currentVerify;
        lock (gate)
        {
            if (disposed || (specToolsOn && verifySpecsOn))
            {
                return;
            }

            currentSpecs = specToolsOn;
            currentVerify = verifySpecsOn;
        }

        var nextSpecs = currentSpecs || WorkspaceHasSpecs(WorkingDirectory);
        var nextVerify = currentVerify || WorkspaceHasVerification(WorkingDirectory, nextSpecs);
        if (nextSpecs == currentSpecs && nextVerify == currentVerify)
        {
            return;
        }

        lock (gate)
        {
            if (disposed || (nextSpecs == specToolsOn && nextVerify == verifySpecsOn))
            {
                return;
            }

            specToolsOn |= nextSpecs;
            verifySpecsOn |= nextVerify;
            try
            {
                target.ReplaceExternalTools(CollectExternalTools(target.AllTools.BuiltIns));
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                AppLogs.Session.ZLogWarning($"the workspace spec/verification tools could not be refreshed: {exception.Message}");
            }
        }
    }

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
                PublishExternalTools(target);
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
    /// the gate held; background changes wait while a host is busy, whereas explicit <c>mcp_tool_search</c> pins publish
    /// immediately in <see cref="SearchMcpTools"/> so the model can call them on its next step.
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
            var hasResources = mcp.Manager.HasResourceServers;
            var (builtIns, external) = target.AllTools;
            if (SameMcpTools(selected, truncated, hasResources, builtIns, external))
            {
                ApplyMcpInstructions(target, mcp);
            }
            else
            {
                PublishExternalTools(target);
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            AppLogs.Session.ZLogWarning($"the MCP tools could not be refreshed: {exception.Message}");
        }
    }

    /// <summary>
    /// Publishes the external tool surface from the current sources to an idle host, and with it the MCP
    /// server-instructions block: tools and block are two halves of one advertised surface, so a publish carrying a
    /// newly connected server's tools must not leave the block that describes that server behind. Caller holds
    /// <see cref="gate"/>; the busy cases are refused by callers before they get here (see <see cref="ToolSurfaceBusy"/>).
    /// </summary>
    private void PublishExternalTools(AgentHost target)
    {
        target.ReplaceExternalTools(CollectExternalTools(target.AllTools.BuiltIns));
        if (services.Mcp is { } mcp)
        {
            ApplyMcpInstructions(target, mcp);
        }
    }

    /// <summary>
    /// Applies the MCP server-instructions block to the prompt suffix on the turn-start boundary the MCP tools already
    /// follow: an unchanged block leaves the composed prefix (and the provider's cached bytes) alone, a changed one
    /// rewrites it once now — <see cref="AgentHost.RefreshStableContext"/> for the idle root, and every agent that runs
    /// later in the turn through its own run start. Caller holds <see cref="gate"/>.
    /// </summary>
    private void ApplyMcpInstructions(AgentHost target, Composition.McpServices mcp)
    {
        var next = BuildMcpInstructionsBlock(mcp.Manager.ServerInstructions);
        if (string.Equals(next, Volatile.Read(ref appliedMcpInstructions), StringComparison.Ordinal))
        {
            return;
        }

        Volatile.Write(ref appliedMcpInstructions, next);
        target.RefreshStableContext();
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
        var hasResources = mcp.Manager.HasResourceServers;
        if (selected.Count == 0 && !truncated && !hasResources)
        {
            return;
        }

        var taken = new HashSet<string>(into.Count + selected.Count + 2, StringComparer.Ordinal);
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

        if (hasResources && taken.Add(McpResourceTool.Name))
        {
            into.Add(LazyInitializer.EnsureInitialized(ref mcpResourceTool, () => new McpResourceTool(mcp.Manager)));
        }
    }

    /// <summary>
    /// The search tool's callback: pin the matches and immediately publish the updated MCP segment to the live host so
    /// the model can call them on its very next step inside the same turn. <see cref="ToolSurface"/> keeps built-ins and
    /// earlier segments byte-identical, so only the trailing MCP segment moves when pins change.
    /// </summary>
    private IReadOnlyList<McpToolAdapter> SearchMcpTools(string query, int limit)
    {
        if (services.Mcp is not { } mcp)
        {
            return [];
        }

        // Never pin more than one request may offer: the answer tells the model every match is callable right away, and
        // a match past the limit would be pinned but cut from the very next surface.
        var cap = mcp.ToolSearchLimit;
        var matches = mcpExposure.Search(mcp.Manager.Tools, query, cap > 0 ? Math.Min(limit, cap) : limit);
        if (matches.Count > 0)
        {
            lock (gate)
            {
                if (!disposed && builtHost is { } live)
                {
                    try
                    {
                        // Tools only, deliberately not PublishExternalTools: a match pinned here was just named to the
                        // model and must be callable on its very next step, while its instructions block stays frozen
                        // with the rest of the cached prefix until the next turn start (see ApplyMcpInstructions). This
                        // is the one place the two halves of the advertised surface are allowed to differ.
                        live.ReplaceExternalTools(CollectExternalTools(live.AllTools.BuiltIns));
                    }
                    catch (Exception exception) when (exception is not OutOfMemoryException)
                    {
                        AppLogs.Session.ZLogWarning($"the MCP tools could not be published after search: {exception.Message}");
                    }
                }
            }
        }

        return matches;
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
        bool hasResources,
        IReadOnlyList<ITool> builtIns,
        IReadOnlyList<ITool> held)
    {
        var heldCount = 0;
        var heldSearch = false;
        var heldResource = false;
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
            else if (string.Equals(tool.Definition.Name, McpResourceTool.Name, StringComparison.Ordinal))
            {
                heldResource = true;
            }
        }

        if (heldSearch != truncated || heldResource != hasResources)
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
}
