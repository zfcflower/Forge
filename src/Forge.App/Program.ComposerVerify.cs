using System.Text;
using CushtyUI;
using CushtyUI.Hosting;
using CushtyUI.Platform;
using CushtyUI.Text.FreeType;
using Forge.App.Backend;
using Forge.App.Localization;
using Forge.App.UI.Prototype;

namespace Forge.App;

internal static partial class Program
{
    private static readonly string[] ComposerVerifySessionTitles = ["Alpha", "Gamma", "Zeta"];
    private static readonly string[] ComposerVerifyFileTitles = ["alpha.txt", "beta.txt", "sub", "zeta.txt"];

    private static async Task<int> RunHeadlessComposerSuggestionsVerification(string? reportPath)
    {
        var sb = new StringBuilder();
        var exitCode = 0;
        var tempRoot = Path.Combine(Path.GetTempPath(), "forge_composer_verify_" + Guid.NewGuid().ToString("N")[..8]);
        var dataDir = Path.Combine(tempRoot, "data");
        var workspaceDir = Path.Combine(tempRoot, "workspace");
        var generalDir = Path.Combine(tempRoot, "general");
        Directory.CreateDirectory(dataDir);
        Directory.CreateDirectory(workspaceDir);
        Directory.CreateDirectory(generalDir);
        var previousGeneralWorkspace = Environment.GetEnvironmentVariable("FORGE_GENERAL_WORKSPACE");
        Environment.SetEnvironmentVariable("FORGE_GENERAL_WORKSPACE", generalDir);

        void Expect(bool condition, string failure)
        {
            if (!condition)
            {
                sb.AppendLine("  - " + failure);
                exitCode = 1;
            }
        }

        static bool GroupsInOrder(
            IReadOnlyList<(string Group, string Title)> entries,
            IReadOnlyList<string> expectedGroups,
            out List<string> actualGroups)
        {
            actualGroups = [];
            for (var i = 0; i < entries.Count; i++)
            {
                var group = entries[i].Group;
                if (actualGroups.Count == 0 || !string.Equals(actualGroups[^1], group, StringComparison.Ordinal))
                {
                    actualGroups.Add(group);
                }
            }

            if (actualGroups.Count != expectedGroups.Count)
            {
                return false;
            }

            for (var i = 0; i < expectedGroups.Count; i++)
            {
                if (!string.Equals(actualGroups[i], expectedGroups[i], StringComparison.Ordinal))
                {
                    return false;
                }
            }

            return true;
        }

        static bool GroupSorted(IReadOnlyList<(string Group, string Title)> entries, string group)
        {
            string? previous = null;
            for (var i = 0; i < entries.Count; i++)
            {
                var entry = entries[i];
                if (!string.Equals(entry.Group, group, StringComparison.Ordinal))
                {
                    continue;
                }

                if (previous is not null &&
                    string.Compare(previous, entry.Title, StringComparison.OrdinalIgnoreCase) > 0)
                {
                    return false;
                }

                previous = entry.Title;
            }

            return true;
        }

        static string JoinEntries(IReadOnlyList<(string Group, string Title)> entries)
        {
            var builder = new StringBuilder();
            for (var i = 0; i < entries.Count; i++)
            {
                if (i > 0)
                {
                    builder.Append('|');
                }

                builder.Append(entries[i].Group).Append(':').Append(entries[i].Title);
            }

            return builder.ToString();
        }

        try
        {
            var fixturePaths = ForgeAppPaths.Create(dataDir, workspaceDir);
            await using (var fixtureBackend = new ForgeBackendService(fixturePaths))
            {
                var added = await fixtureBackend.AddProjectAsync(workspaceDir, "Composer Verify").ConfigureAwait(false);
                Expect(added.Ok && added.Project is not null, "Expected the fixture project to be added");
                if (added.Project is { } project)
                {
                    await fixtureBackend.CreateSessionAsync(project, "Zeta").ConfigureAwait(false);
                    await fixtureBackend.CreateSessionAsync(project, "Gamma").ConfigureAwait(false);
                    await fixtureBackend.CreateSessionAsync(project, "Alpha").ConfigureAwait(false);
                }
            }

            Directory.CreateDirectory(Path.Combine(workspaceDir, "sub"));
            File.WriteAllText(Path.Combine(workspaceDir, "zeta.txt"), "zeta");
            File.WriteAllText(Path.Combine(workspaceDir, "alpha.txt"), "alpha");
            File.WriteAllText(Path.Combine(workspaceDir, "sub", "beta.txt"), "beta");

            using var app = new ForgeWorkbenchPrototypeApp(dataDir, workspaceDir);
            using var fonts = FontLibrary.CreateDefault();
            using var host = new HeadlessHost(app, new HeadlessOptions
            {
                Title = "Forge Composer Suggestions Verify",
                Width = 1200,
                Height = 800,
                MinWidth = 900,
                MinHeight = 560,
                Frame = WindowFrame.Custom,
                Language = "zh-CN",
                Fonts = fonts,
                Render = false,
            });

            var backendDeadline = DateTime.UtcNow.AddSeconds(10);
            while ((!app.IsBackendLoadedForTest || app.HasPendingBackgroundLoadsForTest) && DateTime.UtcNow < backendDeadline)
            {
                host.Advance(0.016);
                host.Pump();
                await Task.Delay(10).ConfigureAwait(false);
            }

            host.Settle();
            app.ApplyLanguageForTest("zh-Hans");
            host.Settle();
            Expect(app.IsBackendLoadedForTest, "Expected the workbench backend to load");

            var commandGroup = Loc.Instance["prompts.group.commands"];
            var agentGroup = Loc.Instance["prompts.group.agents"];
            var skillGroup = Loc.Instance["settings.skills.title"];
            var sessionGroup = Loc.Instance["palette.source.sessions"];
            var fileGroup = Loc.Instance["palette.source.files"];

            // Slash picker: commands, agents and skills in that order, name-sorted within each group, with visible headers.
            host.Focus(Loc.Instance["session.messageName"], Role.TextField);
            host.Type("/");
            host.Settle();
            var slashEntries = app.ComposerSuggestionEntriesForTest;
            var slashGroupsOk = GroupsInOrder(slashEntries, [commandGroup, agentGroup, skillGroup], out var slashGroups);
            var slashSorted = GroupSorted(slashEntries, commandGroup) &&
                              GroupSorted(slashEntries, agentGroup) &&
                              GroupSorted(slashEntries, skillGroup);
            var slashHasWiringTargets = false;
            for (var i = 0; i < slashEntries.Count; i++)
            {
                if ((slashEntries[i].Group == commandGroup && slashEntries[i].Title == "/compact") ||
                    (slashEntries[i].Group == agentGroup && slashEntries[i].Title == "/Worker") ||
                    (slashEntries[i].Group == skillGroup && slashEntries[i].Title == "/todos"))
                {
                    slashHasWiringTargets = true;
                    break;
                }
            }

            var commandHeader = host.Find(commandGroup, Role.Text).Bounds;
            var agentHeader = host.Find(agentGroup, Role.Text).Bounds;
            var skillHeader = host.Find(skillGroup, Role.Text).Bounds;
            var slashProblems = host.Check();
            sb.AppendLine(
                $"[ComposerSlashPicker] Entries={slashEntries.Count}, Groups={string.Join(",", slashGroups)}, Sorted={slashSorted}, " +
                $"Headers={commandHeader.Height:F1}/{agentHeader.Height:F1}/{skillHeader.Height:F1}, Problems={slashProblems.Count}");
            sb.AppendLine("  entries=" + JoinEntries(slashEntries));
            Expect(slashGroupsOk, $"Expected slash groups in order {commandGroup},{agentGroup},{skillGroup}, got {string.Join(",", slashGroups)}");
            Expect(slashSorted, "Expected slash entries name-sorted ascending inside every group");
            Expect(slashHasWiringTargets, "Expected slash picker to include /compact, /Worker and /todos");
            Expect(commandHeader.Height > 0f && agentHeader.Height > 0f && skillHeader.Height > 0f,
                "Expected every slash group header to be visible with a non-zero height");
            Expect(slashProblems.Count == 0, "Expected no layout/semantics problems with the slash picker open");
            foreach (var problem in slashProblems)
            {
                sb.AppendLine("    * " + problem);
            }

            host.Click("/explain", Role.MenuItem);
            host.Settle();
            Expect(app.ComposerTextForTest.Contains("Explain directly", StringComparison.Ordinal) &&
                   !app.IsComposerSuggestionPopupOpenForTest,
                "Expected picking /explain to insert its template body and close the picker");

            app.SetComposerDraftForTest(string.Empty);
            host.Settle();
            host.Focus(Loc.Instance["session.messageName"], Role.TextField);
            host.Type("/Worker");
            host.Settle();
            host.Click("/Worker", Role.MenuItem);
            host.Settle();
            Expect(string.Equals(app.ComposerTextForTest, "/Worker ", StringComparison.Ordinal) &&
                   string.Equals(app.ComposerAgentKindForTest, "Worker", StringComparison.Ordinal),
                "Expected picking /Worker to switch the root agent and keep the picked token");

            app.SetComposerDraftForTest(string.Empty);
            host.Settle();
            host.Focus(Loc.Instance["session.messageName"], Role.TextField);
            host.Type("/todos");
            host.Settle();
            host.Click("/todos", Role.MenuItem);
            host.Settle();
            var skillText = app.ComposerTextForTest;
            Expect(string.Equals(skillText, "/todos ", StringComparison.Ordinal) &&
                   string.Equals(app.ComposerSkillInvocationNameForTest(skillText.Trim()), "todos", StringComparison.Ordinal),
                "Expected picking /todos to insert its token and resolve the skill invocation");

            // Mention picker: sessions then files only, name-sorted within each group, with visible headers.
            app.SetComposerDraftForTest(string.Empty);
            host.Settle();
            host.Focus(Loc.Instance["session.messageName"], Role.TextField);
            host.Type("@");
            host.Settle();
            var mentionDeadline = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < mentionDeadline && !HasSuggestionGroup(app, fileGroup))
            {
                host.Advance(0.016);
                host.Pump();
                await Task.Delay(10).ConfigureAwait(false);
            }

            host.Settle();
            var mentionEntries = app.ComposerSuggestionEntriesForTest;
            var mentionGroupsOk = GroupsInOrder(mentionEntries, [sessionGroup, fileGroup], out var mentionGroups);
            var mentionOnlySessionsAndFiles = true;
            for (var i = 0; i < mentionEntries.Count; i++)
            {
                if (mentionEntries[i].Group != sessionGroup && mentionEntries[i].Group != fileGroup)
                {
                    mentionOnlySessionsAndFiles = false;
                    break;
                }
            }

            var mentionSorted = GroupSorted(mentionEntries, sessionGroup) && GroupSorted(mentionEntries, fileGroup);
            var sessionHeader = host.Find(sessionGroup, Role.Text).Bounds;
            var fileHeader = host.Find(fileGroup, Role.Text).Bounds;
            var mentionProblems = host.Check();
            sb.AppendLine(
                $"[ComposerMentionPicker] Entries={mentionEntries.Count}, Groups={string.Join(",", mentionGroups)}, " +
                $"OnlySessionsAndFiles={mentionOnlySessionsAndFiles}, Sorted={mentionSorted}, " +
                $"Headers={sessionHeader.Height:F1}/{fileHeader.Height:F1}, Problems={mentionProblems.Count}");
            sb.AppendLine("  entries=" + JoinEntries(mentionEntries));
            Expect(mentionGroupsOk, $"Expected mention groups in order {sessionGroup},{fileGroup}, got {string.Join(",", mentionGroups)}");
            Expect(mentionOnlySessionsAndFiles, "Expected the @ picker to show only sessions and files");
            Expect(mentionSorted, "Expected mention entries name-sorted ascending inside every group");
            Expect(sessionHeader.Height > 0f && fileHeader.Height > 0f,
                "Expected every mention group header to be visible with a non-zero height");
            Expect(mentionProblems.Count == 0, "Expected no layout/semantics problems with the mention picker open");
            foreach (var problem in mentionProblems)
            {
                sb.AppendLine("    * " + problem);
            }

            var activeTitle = app.ActiveLiveSessionTitleForTest;
            var expectedSessions = ComposerVerifySessionTitles
                .Where(title => !string.Equals(title, activeTitle, StringComparison.Ordinal))
                .OrderBy(static title => title, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            var actualSessions = mentionEntries
                .Where(entry => entry.Group == sessionGroup)
                .Select(static entry => entry.Title)
                .ToArray();
            var actualFiles = mentionEntries
                .Where(entry => entry.Group == fileGroup)
                .Select(static entry => entry.Title)
                .ToArray();
            Expect(actualSessions.SequenceEqual(expectedSessions, StringComparer.Ordinal),
                $"Expected mention sessions {string.Join(",", expectedSessions)}, got {string.Join(",", actualSessions)}");
            Expect(actualFiles.SequenceEqual(ComposerVerifyFileTitles, StringComparer.Ordinal),
                $"Expected mention files {string.Join(",", ComposerVerifyFileTitles)}, got {string.Join(",", actualFiles)}");

            if (actualSessions.Length > 0)
            {
                var sessionTitle = actualSessions[0];
                host.Click(sessionTitle, Role.MenuItem);
                host.Settle();
                Expect(string.Equals(app.ComposerTextForTest, "@" + sessionTitle + " ", StringComparison.Ordinal) &&
                       app.HasComposerMentionForTest("@" + sessionTitle),
                    $"Expected picking session {sessionTitle} to insert its @ token and record the session mention");
            }

            app.SetComposerDraftForTest(string.Empty);
            host.Settle();
            host.Focus(Loc.Instance["session.messageName"], Role.TextField);
            host.Type("@");
            host.Settle();
            var fileClickDeadline = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < fileClickDeadline && !HasSuggestionGroup(app, fileGroup))
            {
                host.Advance(0.016);
                host.Pump();
                await Task.Delay(10).ConfigureAwait(false);
            }

            host.Settle();
            host.Click("beta.txt", Role.MenuItem);
            host.Settle();
            Expect(string.Equals(app.ComposerTextForTest, "@sub/beta.txt ", StringComparison.Ordinal) &&
                   app.HasComposerMentionForTest("@sub/beta.txt"),
                "Expected picking a file mention to insert its @ path token and record the file mention");

            sb.AppendLine($"[Result] ExitCode={exitCode}");
        }
        catch (Exception ex)
        {
            exitCode = 2;
            sb.AppendLine($"[Exception] {ex}");
        }
        finally
        {
            Environment.SetEnvironmentVariable("FORGE_GENERAL_WORKSPACE", previousGeneralWorkspace);
            try
            {
                if (Directory.Exists(tempRoot))
                {
                    Directory.Delete(tempRoot, recursive: true);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                sb.AppendLine("[Cleanup] " + ex.Message);
                exitCode = 2;
            }
        }

        var output = sb.ToString();
        if (!string.IsNullOrWhiteSpace(reportPath))
        {
            File.WriteAllText(reportPath, output, Encoding.UTF8);
        }
        else
        {
            Console.WriteLine(output);
        }

        return exitCode;
    }

    private static bool HasSuggestionGroup(ForgeWorkbenchPrototypeApp app, string group)
    {
        var entries = app.ComposerSuggestionEntriesForTest;
        for (var i = 0; i < entries.Count; i++)
        {
            if (string.Equals(entries[i].Group, group, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }
}
