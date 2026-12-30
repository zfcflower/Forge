using System.Globalization;
using System.Text;
using CushtyUI;
using CushtyUI.Platform;
using CushtyUI.Text;
using Forge.Abstractions;
using Forge.App.Cushty.Backend;
using Forge.App.Cushty.Models;
using Forge.Core.Prompts.Templates;
using Forge.IO;
using Forge.IO.Tools;
using Forge.Logging;
using Forge.Workspace;
using Forge.UI.Cushty;

using Forge.App.Localization;

namespace Forge.App.Cushty.UI.Prototype;

public sealed partial class ForgeWorkbenchPrototypeApp
{
    private void ResetComposerInputTracking()
    {
        _lastComposerText = _composerEditor.Value;
        _lastComposerCaret = _composerEditor.Caret;
        _suggestionToken = ForgeComposerToken.None;
        _suggestionDismissed = ForgeComposerToken.None;
        CloseComposerSuggestionPopup(clearEntries: true);
    }

    private void ComposerInputChanged()
    {
        TrackComposerTextChange(_composerEditor.Value, _composerEditor.Caret);
        UpdateComposerSuggestionsCore();
    }

    private void TrackComposerTextChange(string incoming, int caret)
    {
        if (string.Equals(_lastComposerText, incoming, StringComparison.Ordinal))
        {
            _lastComposerCaret = caret;
            return;
        }

        if (_composerSlotSession is not null)
        {
            _composerSlotSession = TemplateSlots.ApplyEdit(_lastComposerText, incoming, caret, _composerSlotSession);
        }

        if (_composerPickedMentions.Count > 0)
        {
            ForgeComposerMentionsAndTokens.Reconcile(_composerPickedMentions, _lastComposerText, incoming);
        }

        ReconcileComposerPickedAgentToken(_lastComposerText, incoming);
        _lastComposerText = incoming;
        _lastComposerCaret = caret;
        _lastNotifiedComposerTextVersion = _composerEditor.TextVersion;
        RefreshComposerSlotSegments();
    }

    private void ReconcileComposerPickedAgentToken(string oldText, string newText)
    {
        if (_composerPickedAgentToken is not { } token || string.Equals(oldText, newText, StringComparison.Ordinal))
        {
            return;
        }

        var prefix = 0;
        var limit = Math.Min(oldText.Length, newText.Length);
        while (prefix < limit && oldText[prefix] == newText[prefix])
        {
            prefix++;
        }

        var suffix = 0;
        while (suffix < limit - prefix && oldText[oldText.Length - 1 - suffix] == newText[newText.Length - 1 - suffix])
        {
            suffix++;
        }

        var oldEditEnd = oldText.Length - suffix;
        var delta = newText.Length - oldText.Length;
        if (oldEditEnd > token.Start && prefix < token.End)
        {
            _composerPickedAgentToken = null;
            return;
        }

        var start = oldEditEnd <= token.Start ? token.Start + delta : token.Start;
        var end = oldEditEnd <= token.Start ? token.End + delta : token.End;
        _composerPickedAgentToken = start >= 0 && end <= newText.Length &&
                                    string.Equals(newText[start..end], token.Text, StringComparison.Ordinal)
            ? (start, end, token.Text)
            : null;
    }

    private void SetComposerEditorText(string text, int selectionStart, int selectionEnd)
    {
        ReplaceComposerEditorText(text, selectionStart, selectionEnd);
        TrackComposerTextChange(text, selectionEnd);
    }

    private void SetComposerEditorTextNoTrack(string text, int selectionStart, int selectionEnd)
    {
        ReplaceComposerEditorText(text, selectionStart, selectionEnd);
        _lastComposerText = text;
        _lastComposerCaret = selectionEnd;
        _lastNotifiedComposerTextVersion = _composerEditor.TextVersion;
    }

    private void ReplaceComposerEditorText(string text, int selectionStart, int selectionEnd)
    {
        var old = _composerEditor.Value;
        var prefix = 0;
        var limit = Math.Min(old.Length, text.Length);
        while (prefix < limit && old[prefix] == text[prefix])
        {
            prefix++;
        }

        var suffix = 0;
        while (suffix < limit - prefix &&
               old[old.Length - 1 - suffix] == text[text.Length - 1 - suffix])
        {
            suffix++;
        }

        var removed = old.Length - prefix - suffix;
        var inserted = text.AsSpan(prefix, text.Length - prefix - suffix);
        _composerEditor.Replace(prefix, removed, inserted, selectionStart, selectionEnd);
        _composerEditor.Select(selectionStart, selectionEnd);
    }

    private void CloseComposerSuggestionPopup(bool clearEntries)
    {
        if (_composerPopup is ForgeComposerPopupKind.AtMention or ForgeComposerPopupKind.SlashCommand)
        {
            _composerPopup = ForgeComposerPopupKind.None;
        }

        _selectedSuggestionIndex = -1;
        if (clearEntries)
        {
            _composerSuggestionEntries.Clear();
            _composerSuggestionModels.Clear();
            _suggestionToken = ForgeComposerToken.None;
        }
    }

    private void UpdateComposerSuggestionsCore()
    {
        var text = _lastComposerText;
        var caret = _lastComposerCaret;
        var previous = _suggestionToken;
        var token = ForgeComposerMentionsAndTokens.FindToken(text, caret);
        if (token.Kind == ForgeComposerTokenKind.Slash &&
            (previous.Kind != ForgeComposerTokenKind.Slash || previous.Start != token.Start))
        {
            _composerTemplates = null;
        }

        _suggestionToken = token;
        if (token.Kind == ForgeComposerTokenKind.None)
        {
            _suggestionDismissed = ForgeComposerToken.None;
            CloseComposerSuggestionPopup(clearEntries: true);
            return;
        }

        if (token.Start == _suggestionDismissed.Start && token.Kind == _suggestionDismissed.Kind)
        {
            CloseComposerSuggestionPopup(clearEntries: true);
            return;
        }

        _suggestionDismissed = ForgeComposerToken.None;
        _composerSuggestionEntries.Clear();
        if (token.Kind == ForgeComposerTokenKind.Slash)
        {
            PopulateComposerSlashSuggestions(token.Query);
        }
        else
        {
            PopulateComposerMentionSuggestions(token.Query);
        }

        _composerSuggestionModels.Clear();
        for (var i = 0; i < _composerSuggestionEntries.Count; i++)
        {
            var e = _composerSuggestionEntries[i];
            _composerSuggestionModels.Add(new ForgeComposerSuggestion(
                e.Value,
                e.Title,
                e.Detail,
                e.Badge,
                e.IsAvailable,
                e.UnavailableReason));
        }

        if (_composerSuggestionEntries.Count == 0)
        {
            _selectedSuggestionIndex = -1;
            CloseComposerSuggestionPopup(clearEntries: false);
            _composerSuggestionEntries.Clear();
            _composerSuggestionModels.Clear();
            return;
        }

        _selectedSuggestionIndex = FirstAvailableComposerSuggestion();
        _composerPopup = token.Kind == ForgeComposerTokenKind.Slash
            ? ForgeComposerPopupKind.SlashCommand
            : ForgeComposerPopupKind.AtMention;
    }

    private int FirstAvailableComposerSuggestion()
    {
        for (var i = 0; i < _composerSuggestionEntries.Count; i++)
        {
            if (_composerSuggestionEntries[i].IsAvailable)
            {
                return i;
            }
        }

        return -1;
    }

    private void ComposerSuggestionMove(int delta)
    {
        if (_composerSuggestionEntries.Count == 0)
        {
            return;
        }

        var count = _composerSuggestionEntries.Count;
        var index = _selectedSuggestionIndex < 0 ? (delta < 0 ? 0 : -1) : _selectedSuggestionIndex;
        for (var step = 0; step < count; step++)
        {
            index = ((index + delta) % count + count) % count;
            if (_composerSuggestionEntries[index].IsAvailable)
            {
                _selectedSuggestionIndex = index;
                var id = _composerSuggestionModels[index].Id;
                if (!string.IsNullOrEmpty(id))
                {
                    ScrollIntoView(id);
                }

                return;
            }
        }
    }

    [Command]
    private void ComposerSuggestionAccept()
    {
        AcceptComposerSuggestion(_selectedSuggestionIndex);
        ScheduleComposerDraftSave();
    }

    [Command]
    private void ComposerSuggestionDown() => ComposerSuggestionMove(1);

    [Command]
    private void ComposerSuggestionUp() => ComposerSuggestionMove(-1);

    private void AcceptComposerSuggestion(int index)
    {
        if (index < 0 || index >= _composerSuggestionEntries.Count)
        {
            index = _selectedSuggestionIndex;
        }

        if (index < 0 || index >= _composerSuggestionEntries.Count || _suggestionToken.Kind == ForgeComposerTokenKind.None)
        {
            return;
        }

        var entry = _composerSuggestionEntries[index];
        if (!entry.IsAvailable)
        {
            return;
        }

        var token = _suggestionToken;
        if (token.Kind == ForgeComposerTokenKind.Slash && entry.IsTemplateCommand && entry.TemplateBody is { } templateBody)
        {
            var parsed = TemplateSlots.Parse(templateBody, entry.ArgumentHint);
            var transition = TemplateSlots.Begin(parsed);
            var oldText = _lastComposerText;
            _composerSlotSession = transition.Session;
            _composerPickedAgentToken = null;
            SetComposerEditorTextNoTrack(transition.Value, transition.SelectionStart, transition.SelectionEnd);
            RefreshComposerSlotSegments();
            if (_composerPickedMentions.Count > 0)
            {
                ForgeComposerMentionsAndTokens.Reconcile(_composerPickedMentions, oldText, transition.Value);
            }

            CloseComposerSuggestionPopup(clearEntries: true);
            _suggestionDismissed = ForgeComposerToken.None;
            Focus(ComposerEditorId);
            return;
        }

        ClearComposerSlotSession();
        var old = _lastComposerText;
        var result = ForgeComposerMentionsAndTokens.ApplyToken(old, token, entry.Value);
        ReconcileComposerPickedAgentToken(old, result.Text);
        SetComposerEditorText(result.Text, result.Caret, result.Caret);
        if (entry.IsAgent)
        {
            _composerPickedAgentToken = (token.Start, result.Caret, result.Text[token.Start..result.Caret]);
            SwitchComposerAgent(entry.AgentName);
        }

        if (entry.MentionKind is { } kind)
        {
            var tokenText = "@" + entry.Value;
            var start = token.Start;
            var end = start + tokenText.Length;
            for (var i = _composerPickedMentions.Count - 1; i >= 0; i--)
            {
                var m = _composerPickedMentions[i];
                if (m.Start < end && m.End > start)
                {
                    _composerPickedMentions.RemoveAt(i);
                }
            }

            var mentionName = entry.Kind switch
            {
                ComposerSuggestionKind.File => entry.FilePath ?? entry.Value,
                ComposerSuggestionKind.Skill => entry.SkillName ?? entry.Title,
                ComposerSuggestionKind.Agent => entry.AgentName ?? entry.Value,
                _ => entry.Title,
            };
            _composerPickedMentions.Add(new ForgePickedMention(
                kind,
                start,
                end,
                tokenText,
                entry.Kind switch
                {
                    ComposerSuggestionKind.Session => entry.SessionId ?? entry.Value,
                    ComposerSuggestionKind.Skill => entry.SkillId ?? entry.Value,
                    ComposerSuggestionKind.Agent => entry.AgentName ?? entry.Value,
                    _ => entry.FilePath ?? entry.Value,
                },
                mentionName,
                entry.Kind == ComposerSuggestionKind.File ? entry.LineStart : 0,
                entry.Kind == ComposerSuggestionKind.File ? entry.LineEnd : 0,
                entry.Kind switch
                {
                    ComposerSuggestionKind.Skill => entry.SkillPath,
                    ComposerSuggestionKind.File => entry.FilePath,
                    _ => null,
                }));
            _composerPickedMentions.Sort(static (left, right) => left.Start.CompareTo(right.Start));
        }

        CloseComposerSuggestionPopup(clearEntries: true);
        _suggestionDismissed = ForgeComposerToken.None;
        Focus(ComposerEditorId);
    }

    private void SwitchComposerAgent(string? agentName) => SetComposerAgent(agentName, followMainModelWhenCleared: true, persist: true);

    private void FollowComposerAgentModel(ModelSettings configured, bool persist)
    {
        if (!string.IsNullOrWhiteSpace(configured.Model) &&
            !string.Equals(configured.Model, "default", StringComparison.OrdinalIgnoreCase) &&
            RestoreComposerModelSelection(configured.Model, configured.ProviderId, null))
        {
        }

        var clamped = ForgeUsageFormatter.ClampThinkingEffort(configured.Thinking, _activeThinkingEfforts);
        _selectedThinkingEffort = clamped;
        _selectedEffortIndex = 0;
        for (var i = 0; i < _activeThinkingEfforts.Length; i++)
        {
            if (_activeThinkingEfforts[i] == clamped)
            {
                _selectedEffortIndex = i;
                break;
            }
        }

        if (persist)
        {
            PersistentComposerModelSelection();
        }
    }

    private ModelSettings? ResolveComposerAgentDefault(string agentId)
    {
        var settingsPath = _backend?.Paths.SettingsPath;
        if (string.IsNullOrWhiteSpace(settingsPath))
        {
            return null;
        }

        var defaults = ForgeSettingsStore.LoadAgentDefaults(settingsPath);
        ForgeAgentDefaultEntry? entry = null;
        if (!string.Equals(agentId, "worker", StringComparison.OrdinalIgnoreCase))
        {
            defaults.TryGetValue(agentId, out entry);
        }

        if (entry is null)
        {
            defaults.TryGetValue("worker", out entry);
        }

        if (entry is not null)
        {
            var thinking = Enum.TryParse<ThinkingEffort>(entry.Thinking, ignoreCase: true, out var parsed)
                ? parsed
                : ThinkingEffort.Off;
            return new ModelSettings(entry.Model, thinking, null, entry.ProviderId);
        }

        for (var i = 0; i < _composerModelInfos.Count; i++)
        {
            var info = _composerModelInfos[i];
            if (info.IsConfigured)
            {
                return new ModelSettings(
                    info.ModelId,
                    ThinkingEffort.Off,
                    null,
                    info.ProviderId.Length == 0 ? null : info.ProviderId);
            }
        }

        return null;
    }

    private void DismissComposerSuggestion(bool dismissed)
    {
        if (dismissed && _suggestionToken.Kind != ForgeComposerTokenKind.None)
        {
            _suggestionDismissed = _suggestionToken;
        }

        CloseComposerSuggestionPopup(clearEntries: true);
    }

    private PromptTemplateSet ResolveComposerTemplates()
    {
        var workspace = GetComposerActiveWorkspaceDirectory();
        if (_composerTemplates is not null && string.Equals(_composerTemplatesWorkspace, workspace, StringComparison.OrdinalIgnoreCase))
        {
            return _composerTemplates;
        }

        _composerTemplates = ForgeComposerTemplates.Resolve(GetComposerUserDataDirectory(), workspace);
        _composerTemplatesWorkspace = workspace;
        return _composerTemplates;
    }

    private void PopulateComposerSlashSuggestions(string query)
    {
        var entries = new List<ComposerSuggestionEntry>();
        var names = new HashSet<string>(StringComparer.Ordinal) { "compact", "cd", "shell" };
        entries.Add(new ComposerSuggestionEntry
        {
            Kind = ComposerSuggestionKind.SlashCommand,
            Value = "compact",
            Title = "/compact",
            Detail = Loc.Instance["compaction.command.description"],
            Badge = Loc.Instance["extensions.tool.mcpCommand"],
        });
        entries.Add(new ComposerSuggestionEntry
        {
            Kind = ComposerSuggestionKind.SlashCommand,
            Value = "cd",
            Title = "/cd",
            Detail = Loc.Instance["session.composer.command.cd"],
            Badge = Loc.Instance["extensions.tool.mcpCommand"],
        });
        entries.Add(new ComposerSuggestionEntry
        {
            Kind = ComposerSuggestionKind.SlashCommand,
            Value = "shell",
            Title = "/shell",
            Detail = Loc.Instance["session.composer.command.shell"],
            Badge = Loc.Instance["extensions.tool.mcpCommand"],
        });

        var templates = ResolveComposerTemplates();
        for (var i = 0; i < templates.Commands.Count; i++)
        {
            var command = templates.Commands[i];
            if (!names.Add(command.Name))
            {
                continue;
            }

            var detail = string.IsNullOrWhiteSpace(command.ArgumentHint)
                ? command.Description
                : command.ArgumentHint + "  " + command.Description;
            entries.Add(new ComposerSuggestionEntry
            {
                Kind = ComposerSuggestionKind.SlashCommand,
                Value = command.Name,
                Title = "/" + command.Name,
                Detail = detail,
                Badge = Loc.Instance["extensions.tool.mcpCommand"],
                IsTemplateCommand = true,
                TemplateBody = command.Body,
                ArgumentHint = command.ArgumentHint,
            });
        }

        if (names.Add("main"))
        {
            entries.Add(new ComposerSuggestionEntry
            {
                Kind = ComposerSuggestionKind.SlashAgent,
                Value = "main",
                Title = "/main",
                Detail = Loc.Instance["session.composer.agentMainDescription"],
                Badge = Loc.Instance["prompts.group.agents"],
                IsAgent = true,
                AgentName = null,
            });
        }

        for (var i = 0; i < templates.Agents.Count; i++)
        {
            var agent = templates.Agents[i];
            if (!names.Add(agent.Name))
            {
                continue;
            }

            entries.Add(new ComposerSuggestionEntry
            {
                Kind = ComposerSuggestionKind.SlashAgent,
                Value = agent.Name,
                Title = "/" + agent.Name,
                Detail = agent.Description,
                Badge = Loc.Instance["prompts.group.agents"],
                IsAgent = true,
                AgentName = agent.Name,
            });
        }

        for (var i = 0; i < _discoveredSkills.Count; i++)
        {
            var skill = _discoveredSkills[i];
            if (!names.Add(skill.Name))
            {
                continue;
            }

            entries.Add(new ComposerSuggestionEntry
            {
                Kind = ComposerSuggestionKind.SlashSkill,
                Value = skill.Name,
                Title = "/" + skill.Name,
                Detail = skill.Description,
                Badge = Loc.Instance["settings.skills.title"],
                SkillId = skill.Id,
                SkillName = skill.Name,
                SkillPath = skill.FilePath,
            });
        }

        var ranked = new List<(ComposerSuggestionEntry Entry, int Rank)>(entries.Count);
        for (var i = 0; i < entries.Count; i++)
        {
            var rank = SlashRank(entries[i].Value, query);
            if (rank >= 0)
            {
                ranked.Add((entries[i], rank));
            }
        }

        ranked.Sort(static (a, b) =>
        {
            var cmp = a.Rank.CompareTo(b.Rank);
            if (cmp != 0)
            {
                return cmp;
            }

            var aSkill = a.Entry.Kind == ComposerSuggestionKind.SlashSkill;
            var bSkill = b.Entry.Kind == ComposerSuggestionKind.SlashSkill;
            cmp = aSkill.CompareTo(bSkill);
            return cmp != 0 ? cmp : string.Compare(a.Entry.Value, b.Entry.Value, StringComparison.OrdinalIgnoreCase);
        });

        for (var i = 0; i < ranked.Count; i++)
        {
            _composerSuggestionEntries.Add(ranked[i].Entry);
        }
    }

    private static int SlashRank(string name, string query)
    {
        if (query.Length == 0)
        {
            return 0;
        }

        if (name.StartsWith(query, StringComparison.OrdinalIgnoreCase))
        {
            return 0;
        }

        return name.Contains(query, StringComparison.OrdinalIgnoreCase) ? 1 : -1;
    }

    private void PopulateComposerMentionSuggestions(string query)
    {
        // Sessions group first (old composer ordering): only other Active sessions of the same workspace.
        List<(string Id, string Name, int Rank)>? sessionTargets = null;
        var sessionIds = new HashSet<string>(StringComparer.Ordinal);
        var activeWorkspace = _activeLiveSession?.WorkspacePath ?? GetComposerActiveWorkspaceDirectory();
        for (var i = 0; i < _liveSessions.Count; i++)
        {
            var session = _liveSessions[i];
            if (session.Status != SessionStatus.Active ||
                !WorkspacePath.SamePath(session.WorkspacePath, activeWorkspace) ||
                (_activeLiveSession is not null && string.Equals(session.Id, _activeLiveSession.Id, StringComparison.Ordinal)) ||
                !sessionIds.Add(session.Id))
            {
                continue;
            }

            var name = session.Title;
            var rank = MentionNameRank(name, query);
            if (rank >= 0)
            {
                (sessionTargets ??= []).Add((session.Id, name, rank));
            }
        }

        for (var i = 0; i < _regularChats.Count; i++)
        {
            var session = _regularChats[i].LiveSession;
            if (session is null || session.Status != SessionStatus.Active ||
                !WorkspacePath.SamePath(session.WorkspacePath, activeWorkspace) ||
                (_activeLiveSession is not null && string.Equals(session.Id, _activeLiveSession.Id, StringComparison.Ordinal)) ||
                !sessionIds.Add(session.Id))
            {
                continue;
            }

            var name = session.Title;
            var rank = MentionNameRank(name, query);
            if (rank >= 0)
            {
                (sessionTargets ??= []).Add((session.Id, name, rank));
            }
        }

        if (sessionTargets is { Count: > 0 })
        {
            sessionTargets.Sort(static (a, b) =>
            {
                var cmp = a.Rank.CompareTo(b.Rank);
                return cmp != 0 ? cmp : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
            });
            for (var i = 0; i < sessionTargets.Count; i++)
            {
                var target = sessionTargets[i];
                _composerSuggestionEntries.Add(new ComposerSuggestionEntry
                {
                    Kind = ComposerSuggestionKind.Session,
                    Value = target.Name,
                    Title = target.Name,
                    Detail = string.Empty,
                    Badge = Loc.Instance["agentSession.mention.badge"],
                    MentionKind = ForgePickedMentionKind.Session,
                    SessionId = target.Id,
                });
            }
        }

        var (fileQuery, lineStart, lineEnd) = ForgeComposerMentionsAndTokens.ParseFileQuery(query);
        EnsureComposerFileIndexForQuery();
        if (_composerWorkspaceFiles.Length > 0 || _composerWorkspaceDirectories.Length > 0)
        {
            var matches = FilterComposerMentionPaths(fileQuery);
            for (var i = 0; i < matches.Count; i++)
            {
                var (path, isDirectory) = matches[i];
                var slash = path.LastIndexOf('/');
                var name = slash < 0 ? path : path[(slash + 1)..];
                var directory = slash < 0 ? string.Empty : path[..slash];
                _composerSuggestionEntries.Add(new ComposerSuggestionEntry
                {
                    Kind = ComposerSuggestionKind.File,
                    Value = isDirectory ? path : ForgeComposerMentionsAndTokens.FormatFileValue(path, lineStart, lineEnd),
                    Title = name,
                    Detail = directory,
                    Badge = string.Empty,
                    MentionKind = ForgePickedMentionKind.File,
                    FilePath = path,
                    LineStart = isDirectory ? 0 : lineStart,
                    LineEnd = isDirectory ? 0 : lineEnd,
                });
            }
        }

        List<(ForgeDiscoveredSkill Skill, int Rank)>? rankedSkills = null;
        for (var i = 0; i < _discoveredSkills.Count; i++)
        {
            var skill = _discoveredSkills[i];
            var skillRank = SkillRank(skill.Id, skill.Name, query);
            if (skillRank >= 0)
            {
                (rankedSkills ??= []).Add((skill, skillRank));
            }
        }

        if (rankedSkills is { Count: > 0 })
        {
            rankedSkills.Sort(static (a, b) =>
            {
                var cmp = a.Rank.CompareTo(b.Rank);
                return cmp != 0 ? cmp : string.Compare(a.Skill.Name, b.Skill.Name, StringComparison.OrdinalIgnoreCase);
            });
            for (var i = 0; i < rankedSkills.Count; i++)
            {
                var skill = rankedSkills[i].Skill;
                _composerSuggestionEntries.Add(new ComposerSuggestionEntry
                {
                    Kind = ComposerSuggestionKind.Skill,
                    Value = skill.Id,
                    Title = skill.Name,
                    Detail = skill.Description,
                    Badge = Loc.Instance["settings.skills.title"],
                    MentionKind = ForgePickedMentionKind.Skill,
                    SkillId = skill.Id,
                    SkillName = skill.Name,
                    SkillPath = skill.FilePath,
                });
            }
        }

        var templates = ResolveComposerTemplates();
        List<(AgentDefinition Agent, int Rank)>? rankedAgents = null;
        for (var i = 0; i < templates.Agents.Count; i++)
        {
            var agent = templates.Agents[i];
            if (string.Equals(agent.Name, "main", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var agentRank = MentionNameRank(agent.Name, query);
            if (agentRank >= 0)
            {
                (rankedAgents ??= []).Add((agent, agentRank));
            }
        }

        if (rankedAgents is { Count: > 0 })
        {
            rankedAgents.Sort(static (a, b) =>
            {
                var cmp = a.Rank.CompareTo(b.Rank);
                return cmp != 0 ? cmp : string.Compare(a.Agent.Name, b.Agent.Name, StringComparison.OrdinalIgnoreCase);
            });
            for (var i = 0; i < rankedAgents.Count; i++)
            {
                var agent = rankedAgents[i].Agent;
                _composerSuggestionEntries.Add(new ComposerSuggestionEntry
                {
                    Kind = ComposerSuggestionKind.Agent,
                    Value = agent.Name,
                    Title = agent.Name,
                    Detail = agent.Description,
                    Badge = Loc.Instance["prompts.group.agents"],
                    MentionKind = ForgePickedMentionKind.Agent,
                    AgentName = agent.Name,
                });
            }
        }
    }

    private static int MentionNameRank(string name, string query)
    {
        if (query.Length == 0)
        {
            return 0;
        }

        if (name.StartsWith(query, StringComparison.OrdinalIgnoreCase))
        {
            return 0;
        }

        return name.Contains(query, StringComparison.OrdinalIgnoreCase) ? 1 : -1;
    }

    private static int SkillRank(string id, string name, string query)
    {
        if (query.Length == 0)
        {
            return 0;
        }

        if (id.StartsWith(query, StringComparison.OrdinalIgnoreCase))
        {
            return 0;
        }

        if (id.Contains(query, StringComparison.OrdinalIgnoreCase))
        {
            return 1;
        }

        if (name.StartsWith(query, StringComparison.OrdinalIgnoreCase))
        {
            return 2;
        }

        return name.Contains(query, StringComparison.OrdinalIgnoreCase) ? 3 : -1;
    }

    private void EnsureComposerFileIndexForQuery()
    {
        var workspace = GetComposerActiveWorkspaceDirectory();
        if (_composerFilesLoaded &&
            string.Equals(_composerFilesWorkspace, workspace, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(workspace))
        {
            return;
        }

        if (_composerFilesLoading && string.Equals(_composerFilesWorkspace, workspace, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _composerFilesLoading = true;
        _composerFilesLoaded = false;
        _composerFilesWorkspace = workspace;
        var generation = ++_composerFilesGeneration;
        _ = Task.Run(async () =>
        {
            List<string> files;
            try
            {
                files = await BuildComposerWorkspaceFileIndexAsync(workspace, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or GitException)
            {
                ForgeLog.Warn("composer", "workspace file index could not be completed: " + ex.Message, ex);
                files = [];
            }

            var directories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < files.Count; i++)
            {
                var slash = files[i].IndexOf('/');
                while (slash > 0)
                {
                    directories.Add(files[i][..slash]);
                    slash = files[i].IndexOf('/', slash + 1);
                }
            }

            files.Sort(StringComparer.OrdinalIgnoreCase);
            var sortedDirs = directories.ToArray();
            Array.Sort(sortedDirs, StringComparer.OrdinalIgnoreCase);
            EnqueueUiUpdate(() =>
            {
                if (generation != _composerFilesGeneration ||
                    !string.Equals(_composerFilesWorkspace, workspace, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                _composerWorkspaceFiles = [.. files];
                _composerWorkspaceDirectories = sortedDirs;
                _composerFilesLoading = false;
                _composerFilesLoaded = true;
                if (_suggestionToken.Kind == ForgeComposerTokenKind.Mention)
                {
                    UpdateComposerSuggestionsCore();
                }
            });
        });
    }

    private static async Task<List<string>> BuildComposerWorkspaceFileIndexAsync(string root, CancellationToken ct)
    {
        var paths = new List<string>();
        var listed = false;
        try
        {
            var git = new GitCli();
            if (await git.IsRepositoryAsync(root, ct).ConfigureAwait(false))
            {
                var result = await git.RunAsync(
                    root,
                    ["ls-files", "-z", "--cached", "--others", "--exclude-standard"],
                    ct).ConfigureAwait(false);
                if (result.Success)
                {
                    foreach (var record in result.StandardOutput.Split('\0', StringSplitOptions.RemoveEmptyEntries))
                    {
                        paths.Add(record.Replace('\\', '/'));
                    }

                    listed = true;
                }
            }
        }
        catch (Exception ex) when (ex is GitException or IOException or InvalidOperationException)
        {
            listed = false;
        }

        if (!listed)
        {
            const int MaxWalkedFiles = 20000;
            var filter = new SearchFilter(root, ToolOptions.DefaultIgnoredDirectories);
            var pending = new Stack<string>();
            pending.Push(root);
            var count = 0;
            while (pending.Count > 0 && count < MaxWalkedFiles)
            {
                ct.ThrowIfCancellationRequested();
                var directory = pending.Pop();
                try
                {
                    foreach (var subdirectory in Directory.EnumerateDirectories(directory))
                    {
                        var relative = Path.GetRelativePath(root, subdirectory).Replace(Path.DirectorySeparatorChar, '/');
                        if (filter.IsIgnored(relative, isDirectory: true))
                        {
                            continue;
                        }

                        pending.Push(subdirectory);
                    }

                    foreach (var file in Directory.EnumerateFiles(directory))
                    {
                        var relative = Path.GetRelativePath(root, file).Replace('\\', '/');
                        paths.Add(relative);
                        count++;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    ForgeLog.Warn("composer", "workspace directory could not be listed: " + ex.Message, ex);
                }
            }
        }

        return paths;
    }

    private List<(string Path, bool IsDirectory)> FilterComposerMentionPaths(string query)
    {
        var normalized = query.Contains('\\') ? query.Replace('\\', '/') : query;
        var heap = new ForgeTopK<(string Path, bool IsDirectory, int Rank)>(ForgeComposerMentionsAndTokens.MaxFileResults, static (a, b) =>
        {
            var cmp = a.Rank.CompareTo(b.Rank);
            if (cmp != 0)
            {
                return cmp;
            }

            cmp = a.Path.Length.CompareTo(b.Path.Length);
            if (cmp != 0)
            {
                return cmp;
            }

            cmp = a.IsDirectory.CompareTo(b.IsDirectory);
            return cmp != 0 ? cmp : string.Compare(a.Path, b.Path, StringComparison.OrdinalIgnoreCase);
        });

        for (var i = 0; i < _composerWorkspaceFiles.Length; i++)
        {
            var path = _composerWorkspaceFiles[i];
            var rank = FileRank(path, normalized);
            if (rank >= 0)
            {
                heap.Offer((path, false, rank));
            }
        }

        for (var i = 0; i < _composerWorkspaceDirectories.Length; i++)
        {
            var path = _composerWorkspaceDirectories[i];
            var rank = FileRank(path, normalized);
            if (rank >= 0)
            {
                heap.Offer((path, true, rank));
            }
        }

        var sorted = heap.ToSortedArray();
        var result = new List<(string Path, bool IsDirectory)>(sorted.Length);
        for (var i = 0; i < sorted.Length; i++)
        {
            result.Add((sorted[i].Path, sorted[i].IsDirectory));
        }

        return result;
    }

    private static int FileRank(string path, string query)
    {
        if (query.Length == 0)
        {
            return 0;
        }

        var scopeSlash = query.LastIndexOf('/');
        return scopeSlash < 0
            ? RankFrom(path.AsSpan(), query)
            : RankScoped(path, query[..scopeSlash], query[(scopeSlash + 1)..]);
    }

    private static int RankScoped(string path, string scope, string query)
    {
        while (scope.Length > 0 && scope[0] == '/')
        {
            scope = scope[1..];
        }

        if (scope.Length == 0)
        {
            return RankFrom(path.AsSpan(), query);
        }

        var start = 0;
        while (start < path.Length)
        {
            var matched = MatchDirectoryScope(path.AsSpan(start), scope);
            if (matched > 0)
            {
                return RankFrom(path.AsSpan(start + matched), query);
            }

            var slash = path.IndexOf('/', start);
            if (slash < 0)
            {
                return -1;
            }

            start = slash + 1;
        }

        return -1;

        static int MatchDirectoryScope(ReadOnlySpan<char> remaining, string scope)
        {
            var read = 0;
            var queryScope = scope.AsSpan();
            while (TryReadSegment(ref queryScope, out var expected))
            {
                var slash = remaining[read..].IndexOf('/');
                if (slash < 0 || !remaining.Slice(read, slash).Equals(expected, StringComparison.OrdinalIgnoreCase))
                {
                    return 0;
                }

                read += slash + 1;
            }

            return read;
        }

        static bool TryReadSegment(ref ReadOnlySpan<char> text, out ReadOnlySpan<char> segment)
        {
            while (!text.IsEmpty && text[0] == '/')
            {
                text = text[1..];
            }

            if (text.IsEmpty)
            {
                segment = default;
                return false;
            }

            var slash = text.IndexOf('/');
            segment = slash < 0 ? text : text[..slash];
            text = slash < 0 ? default : text[(slash + 1)..];
            return true;
        }
    }

    private static int RankFrom(ReadOnlySpan<char> remaining, ReadOnlySpan<char> query)
    {
        if (query.IsEmpty)
        {
            return 0;
        }

        var slash = remaining.LastIndexOf('/');
        var name = remaining[(slash + 1)..];
        if (name.StartsWith(query, StringComparison.OrdinalIgnoreCase))
        {
            return 0;
        }

        if (name.Contains(query, StringComparison.OrdinalIgnoreCase))
        {
            return 1;
        }

        if (remaining.Contains(query, StringComparison.OrdinalIgnoreCase))
        {
            return 2;
        }

        return IsSubsequence(remaining, query) ? 3 : -1;
    }

    private static bool IsSubsequence(ReadOnlySpan<char> path, ReadOnlySpan<char> query)
    {
        var at = 0;
        foreach (var ch in path)
        {
            if (at < query.Length && char.ToLowerInvariant(ch) == char.ToLowerInvariant(query[at]))
            {
                at++;
            }
        }

        return at == query.Length;
    }

    // ─── Template slots ────────────────────────────────────────────────────

    private bool HasComposerSlotSession => _composerSlotSession is not null;

    private string ComposerSlotHintText
    {
        get
        {
            var session = _composerSlotSession;
            if (session is null)
            {
                return string.Empty;
            }

            if (session.ActiveIndex != _composerSlotHintIndex || session.Slots.Count != _composerSlotHintCount)
            {
                _composerSlotHintIndex = session.ActiveIndex;
                _composerSlotHintCount = session.Slots.Count;
                _composerSlotHintText = $"槽位 {session.ActiveIndex + 1}/{session.Slots.Count} · Tab 下一个 · Esc 完成";
            }

            return _composerSlotHintText;
        }
    }

    private void ClearComposerSlotSession()
    {
        _composerSlotSession = null;
        RefreshComposerSlotSegments();
    }

    private void StepComposerSlot(int direction)
    {
        if (_composerSlotSession is null)
        {
            return;
        }

        var incoming = _composerEditor.Value;
        TrackComposerTextChange(incoming, _composerEditor.Caret);
        if (_composerSlotSession is null)
        {
            return;
        }

        var previous = _lastComposerText;
        var transition = TemplateSlots.Step(incoming, _composerSlotSession, direction);
        _composerSlotSession = transition.Session;
        ReconcileComposerPickedAgentToken(previous, transition.Value);
        if (_composerPickedMentions.Count > 0)
        {
            ForgeComposerMentionsAndTokens.Reconcile(_composerPickedMentions, incoming, transition.Value);
        }

        SetComposerEditorTextNoTrack(transition.Value, transition.SelectionStart, transition.SelectionEnd);
        RefreshComposerSlotSegments();
        ScheduleComposerDraftSave();
        Focus(ComposerEditorId);
    }

    [Command]
    private void ComposerStepSlotHint() => StepComposerSlot(1);

    [Command]
    private void ComposerSlotNext() => StepComposerSlot(1);

    [Command]
    private void ComposerSlotPrev() => StepComposerSlot(-1);

    private string FinalizeComposerSlotText(string raw) =>
        _composerSlotSession is null ? raw : TemplateSlots.Finalize(raw, _composerSlotSession);

    private void EndComposerSlotSession(string finalized)
    {
        if (_composerSlotSession is null)
        {
            return;
        }

        _composerSlotSession = null;
        ReconcileComposerPickedAgentToken(_lastComposerText, finalized);
        _lastComposerText = finalized;
        _lastComposerCaret = finalized.Length;
        RefreshComposerSlotSegments();
    }

    [Command]
    private void ComposerEditorEscape()
    {
        if (_composerPopup is ForgeComposerPopupKind.AtMention or ForgeComposerPopupKind.SlashCommand)
        {
            DismissComposerSuggestion(dismissed: true);
            return;
        }

        if (_composerSlotSession is not null)
        {
            ClearComposerSlotSession();
            return;
        }

        _composerPopup = ForgeComposerPopupKind.None;
    }

    [Command]
    private void ComposerListContinue()
    {
        var text = _composerEditor.Value;
        var start = Math.Min(_composerEditor.SelectionStart, _composerEditor.SelectionEnd);
        var end = Math.Max(_composerEditor.SelectionStart, _composerEditor.SelectionEnd);
        var edit = ForgeComposerMarkdown.ContinueList(text, start, end);
        if (edit is not null)
        {
            var newText = string.Concat(text.AsSpan(0, edit.Value.Start), edit.Value.Replacement, text.AsSpan(edit.Value.Start + edit.Value.Length));
            var caret = edit.Value.Start + edit.Value.Replacement.Length;
            SetComposerEditorText(newText, caret, caret);
            UpdateComposerSuggestionsCore();
            ScheduleComposerDraftSave();
            Focus(ComposerEditorId);
            return;
        }

        const string Inserted = "\n";
        var updated = string.Concat(text.AsSpan(0, start), Inserted, text.AsSpan(end));
        var newCaret = start + Inserted.Length;
        SetComposerEditorText(updated, newCaret, newCaret);
        UpdateComposerSuggestionsCore();
        ScheduleComposerDraftSave();
        Focus(ComposerEditorId);
    }

    // ─── Mention materialization ───────────────────────────────────────────

    private string ComposerPickedMentionHint
    {
        get
        {
            var count = _composerPickedMentions.Count;
            if (count != _composerPickedMentionsHintCount)
            {
                _composerPickedMentionsHintCount = count;
                _composerPickedMentionsHint = count == 0 ? string.Empty : $"已选 {count} 个 @ 提及";
            }

            return _composerPickedMentionsHint;
        }
    }

    private IReadOnlyList<ContentBlock>? TryTakeComposerMentionBlocks(string rawText, string finalText)
    {
        if (string.Equals(_lastComposerText, rawText, StringComparison.Ordinal) == false)
        {
            TrackComposerTextChange(rawText, _composerEditor.Caret);
        }

        if (_composerPickedMentions.Count == 0)
        {
            _lastComposerText = finalText;
            return [];
        }

        var mentions = string.Equals(finalText, rawText, StringComparison.Ordinal)
            ? _composerPickedMentions
            : ForgeComposerMentionsAndTokens.RemapToText(_composerPickedMentions, rawText, finalText);
        var blocks = new List<ContentBlock>(mentions.Count + 1);
        List<SessionMentionRef>? sessionRefs = null;
        HashSet<string>? preparedSkills = null;
        var workspace = GetComposerActiveWorkspaceDirectory();
        for (var i = 0; i < mentions.Count; i++)
        {
            var mention = mentions[i];
            switch (mention.Kind)
            {
                case ForgePickedMentionKind.Session:
                    (sessionRefs ??= []).Add(new SessionMentionRef(
                        mention.Id,
                        mention.Name,
                        mention.Token,
                        mention.ToPromptMention()));
                    break;
                case ForgePickedMentionKind.Agent:
                    blocks.Add(new AgentMentionBlock(mention.Name) { Mention = mention.ToPromptMention() });
                    break;
                case ForgePickedMentionKind.Skill:
                    if (!TryBuildComposerSkillBlock(mention, preparedSkills ??= new(StringComparer.OrdinalIgnoreCase), out var skillBlock))
                    {
                        return null;
                    }

                    blocks.Add(skillBlock);
                    break;
                case ForgePickedMentionKind.File:
                    if (!TryBuildComposerFileBlock(mention, workspace, out var fileBlock))
                    {
                        return null;
                    }

                    blocks.Add(fileBlock);
                    break;
            }
        }

        if (sessionRefs is { Count: > 0 })
        {
            blocks.Add(new SessionMentionBlock(sessionRefs));
        }

        _composerPickedMentions.Clear();
        _lastComposerText = finalText;
        return blocks;
    }

    private bool TryBuildComposerSkillBlock(
        ForgePickedMention mention,
        HashSet<string> prepared,
        out SkillMentionBlock block)
    {
        block = null!;
        var promptMention = mention.ToPromptMention();
        string text;
        if (prepared.Add(mention.Id))
        {
            if (mention.Materialized is SkillMentionBlock existing && existing.Text.Length > 0)
            {
                text = existing.Text;
            }
            else
            {
                var path = mention.Path;
                if (string.IsNullOrWhiteSpace(path))
                {
                    for (var i = 0; i < _discoveredSkills.Count; i++)
                    {
                        if (string.Equals(_discoveredSkills[i].Id, mention.Id, StringComparison.OrdinalIgnoreCase))
                        {
                            path = _discoveredSkills[i].FilePath;
                            break;
                        }
                    }
                }

                if (string.IsNullOrWhiteSpace(path))
                {
                    _attachmentError = mention.Name + " 不是支持的附件（图片、PDF、音频、视频或文本文件）";
                    return false;
                }

                string body;
                try
                {
                    body = File.ReadAllText(path);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
                {
                    _attachmentError = $"无法读取 {mention.Name}：{ex.Message}";
                    return false;
                }

                text = ForgeComposerMentionsAndTokens.BuildSkillText(mention.Name, body, path);
            }
        }
        else
        {
            text = string.Empty;
        }

        block = new SkillMentionBlock(mention.Id, mention.Name, text) { Mention = promptMention };
        return true;
    }

    private bool TryBuildComposerFileBlock(ForgePickedMention mention, string workspace, out FileMentionBlock block)
    {
        block = null!;
        var promptMention = mention.ToPromptMention();
        if (mention.Materialized is FileMentionBlock cached)
        {
            block = cached with { Mention = promptMention };
            return true;
        }

        var relative = mention.Path ?? mention.Id;
        if (string.IsNullOrWhiteSpace(relative))
        {
            _attachmentError = mention.Name + " 不是支持的附件（图片、PDF、音频、视频或文本文件）";
            return false;
        }

        if (string.IsNullOrWhiteSpace(workspace))
        {
            _attachmentError = $"无法读取 {mention.Name}：未找到工作区目录";
            return false;
        }

        string full;
        try
        {
            full = WorkspacePath.Resolve(workspace, relative);
        }
        catch (WorkspacePathException ex)
        {
            _attachmentError = $"无法读取 {mention.Name}：{ex.Message}";
            return false;
        }

        try
        {
            if (Directory.Exists(full))
            {
                var directories = new List<string>();
                foreach (var directory in Directory.GetDirectories(full))
                {
                    directories.Add(Path.GetFileName(directory) + "/");
                }

                var files = new List<string>();
                foreach (var file in Directory.GetFiles(full))
                {
                    files.Add(Path.GetFileName(file));
                }

                directories.Sort(StringComparer.OrdinalIgnoreCase);
                files.Sort(StringComparer.OrdinalIgnoreCase);
                var entries = new List<string>(directories.Count + files.Count);
                entries.AddRange(directories);
                entries.AddRange(files);
                var directoryBytes = Encoding.UTF8.GetBytes(string.Join('\n', entries));
                block = new FileMentionBlock(
                    mention.Name,
                    ForgeComposerMentionsAndTokens.DirectoryMime,
                    Convert.ToBase64String(directoryBytes),
                    mention.Id)
                {
                    Mention = promptMention,
                };
                return true;
            }

            if (!File.Exists(full))
            {
                _attachmentError = mention.Name + " 不是支持的附件（图片、PDF、音频、视频或文本文件）";
                return false;
            }

            var info = new FileInfo(full);
            if (info.Length > ForgeComposerMentionsAndTokens.MaxMentionFileBytes)
            {
                _attachmentError = $"{mention.Name} 超过 {FormatComposerAttachmentSize(ForgeComposerMentionsAndTokens.MaxMentionFileBytes)} 的上限，未添加";
                return false;
            }

            var data = File.ReadAllBytes(full);
            var classified = ForgeAttachmentRules.Classify(data, full);
            if (classified is null)
            {
                _attachmentError = mention.Name + " 不是支持的附件（图片、PDF、音频、视频或文本文件）";
                return false;
            }

            var (kind, mediaType) = classified.Value;
            if (kind == ForgeAttachmentKind.Text)
            {
                if (!ForgeAttachmentRules.TryDecodeText(data, out var text))
                {
                    _attachmentError = mention.Name + " 不是 UTF-8 文本，未添加";
                    return false;
                }

                if (mention.LineStart > 0)
                {
                    text = ForgeComposerMentionsAndTokens.SliceLines(text, mention.LineStart, mention.LineEnd);
                }

                var bytes = Encoding.UTF8.GetBytes(text);
                block = new FileMentionBlock(
                    mention.Name,
                    "text/plain",
                    Convert.ToBase64String(bytes),
                    mention.Id)
                {
                    Mention = promptMention,
                };
                return true;
            }

            var inputs = GetComposerCurrentInputs();
            if (inputs is { } known && (known & ForgeAttachmentRules.Flag(kind)) == 0)
            {
                _attachmentError = $"{mention.Name}：当前模型不接受{AttachmentKindLabel(kind)}输入，未添加";
                return false;
            }

            if (!ComposerWireCarries(mediaType))
            {
                _attachmentError = $"{mention.Name}：当前提供商的接口无法发送这种{AttachmentKindLabel(kind)}（{mediaType}），未添加";
                return false;
            }

            var max = Math.Min(ForgeAttachmentRules.MaxBytes(kind), ForgeComposerMentionsAndTokens.MaxMentionFileBytes);
            if (data.LongLength > max)
            {
                _attachmentError = $"{mention.Name} 超过 {FormatComposerAttachmentSize(max)} 的上限，未添加";
                return false;
            }

            if (kind == ForgeAttachmentKind.Image)
            {
                var imageError = ForgeAttachmentRules.PrepareImage(data, mediaType, out var prepared);
                if (imageError == "tooLarge")
                {
                    _attachmentError = mention.Name + " 缩放后仍超过 5 MB，未添加";
                    return false;
                }

                if (imageError is not null || prepared is null)
                {
                    _attachmentError = mention.Name + " 不是可读取的 PNG、JPEG、GIF 或 WebP 图片";
                    return false;
                }

                block = new FileMentionBlock(
                    mention.Name,
                    prepared.MediaType,
                    Convert.ToBase64String(prepared.Bytes),
                    mention.Id)
                {
                    Mention = promptMention,
                };
                return true;
            }

            block = new FileMentionBlock(mention.Name, mediaType, Convert.ToBase64String(data), mention.Id)
            {
                Mention = promptMention,
            };
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            _attachmentError = $"无法读取 {mention.Name}：{ex.Message}";
            return false;
        }
    }
}
