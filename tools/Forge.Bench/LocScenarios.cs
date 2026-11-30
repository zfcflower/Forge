using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using Forge.App.Localization;
using Forge.App.Preferences;

namespace Forge.Bench;

/// <summary>
/// The <c>loc</c> command: what reading a user-visible string costs, in the four shapes the app reads them in.
/// <para><c>loc.lookup.key</c> resolves every registered key through the string indexer (the channel a key kept as data
/// takes); <c>loc.lookup.typed</c> calls every parameterless typed accessor (what a compiled call site does);
/// <c>loc.format</c> formats every text that has a placeholder; <c>loc.switch</c> switches the language and resolves the
/// whole table again, which is what a language change pays.</para>
/// <para>One measured call is one full pass over the table, so <c>items/s</c> in the report is the per-key rate. Each row
/// returns the same pre-built result, so the allocation column counts the table's own allocations and not the harness's.</para>
/// </summary>
internal static class LocScenarios
{
    public static IEnumerable<BenchScenario> Create()
    {
        yield return LookupKey();
        yield return LookupTyped();
        yield return Format();
        yield return Switch();
        yield return Plural();
    }

    /// <summary>
    /// Every plural group in the language on screen: <c>{0}</c> is the count, so this row formats and is not allocation
    /// free — the four rows above it must stay allocation free, this one says what a counted sentence costs.
    /// </summary>
    private static BenchScenario Plural()
    {
        var groups = LocTable.PluralGroupCount;
        return Scenario(
            "loc.plural",
            $"{groups} plural groups rendered",
            groups,
            () =>
            {
                long length = 0;
                for (var group = 0; group < groups; group++)
                {
                    length += new LocText(group, 1234, ["a", "b"]).Resolve().Length;
                }

                return length;
            });
    }

    /// <summary>The string indexer over every registered key: the path a key stored as data takes.</summary>
    private static BenchScenario LookupKey()
    {
        var keys = RegisteredKeys();
        return Scenario(
            "loc.lookup.key",
            $"{keys.Length} keys through the string indexer",
            keys.Length,
            () =>
            {
                long length = 0;
                foreach (var key in keys)
                {
                    length += Loc.Instance[key].Length;
                }

                return length;
            });
    }

    /// <summary>The parameterless typed accessors: what a compiled call site pays.</summary>
    private static BenchScenario LookupTyped()
    {
        var accessors = TypedAccessors();
        return Scenario(
            "loc.lookup.typed",
            $"{accessors.Length} typed accessors",
            accessors.Length,
            () =>
            {
                long length = 0;
                foreach (var accessor in accessors)
                {
                    length += accessor().Length;
                }

                return length;
            });
    }

    /// <summary>Every text that carries a placeholder, formatted with five arguments (a shorter pattern ignores the rest).</summary>
    private static BenchScenario Format()
    {
        var keys = Array.FindAll(RegisteredKeys(), key => Loc.Instance[key].Contains("{0}", StringComparison.Ordinal));
        object? first = "12";
        object? second = "34";
        object? third = "56";
        object? fourth = "78";
        object? fifth = "90";
        return Scenario(
            "loc.format",
            $"{keys.Length} parameterized texts, 5 arguments",
            keys.Length,
            () =>
            {
                long length = 0;
                foreach (var key in keys)
                {
                    length += Loc.Instance.Format(key, first, second, third, fourth, fifth).Length;
                }

                return length;
            });
    }

    /// <summary>One language switch in each direction, each followed by a full re-resolution of the table.</summary>
    private static BenchScenario Switch()
    {
        var keys = RegisteredKeys();
        return Scenario(
            "loc.switch",
            $"switch to Chinese and back, {keys.Length} keys each way",
            keys.Length,
            () => Resolve("zh-Hans") + Resolve("en"));

        long Resolve(string tag)
        {
            Loc.Instance.Apply(tag);
            long length = 0;
            foreach (var key in keys)
            {
                length += Loc.Instance[key].Length;
            }

            return length;
        }
    }

    /// <summary>
    /// One synchronous row. The pass runs once while preparing, so the returned result can be the same instance every
    /// call: the allocation column then reports what the table allocates, not a task per call. The pass still runs inside
    /// the timed call and its total is checked against the prepared one, so nothing is optimised away.
    /// </summary>
    private static BenchScenario Scenario(string name, string note, long items, Func<long> pass)
    {
        return new BenchScenario(
            name,
            "loc",
            Heavy: false,
            PrepareAsync: _ =>
            {
                var signature = pass();
                var result = Task.FromResult(new OpResult(Items: items, Signature: signature, Observation: note));
                return Task.FromResult(new BenchCase
                {
                    Run = _ =>
                    {
                        if (pass() != signature)
                        {
                            throw new InvalidOperationException("the table changed between prepare and run");
                        }

                        return result;
                    },
                });
            });
    }

    /// <summary>Every key this build ships, in id order.</summary>
    private static string[] RegisteredKeys() => LocTable.Keys;


    /// <summary>Every parameterless <see cref="string"/> property of a table, bound once so the pass measures the getter.</summary>
    private static Func<string>[] TypedAccessors()
    {
        List<Func<string>> accessors = [];
        Bind(typeof(AgentSessionStrings));
        Bind(typeof(AgentSettingsStrings));
        Bind(typeof(AppearanceStrings));
        Bind(typeof(AttachmentStrings));
        Bind(typeof(AutomationSettingsStrings));
        Bind(typeof(AutomationStrings));
        Bind(typeof(ChangesPickerStrings));
        Bind(typeof(ChangesReviewStrings));
        Bind(typeof(ChatStrings));
        Bind(typeof(ChecksStrings));
        Bind(typeof(CodeModeStrings));
        Bind(typeof(CompactionStrings));
        Bind(typeof(ComposerHistoryStrings));
        Bind(typeof(CoreStrings));
        Bind(typeof(DiffStrings));
        Bind(typeof(EditorStrings));
        Bind(typeof(ExtensionsStrings));
        Bind(typeof(ForkStrings));
        Bind(typeof(FormatStrings));
        Bind(typeof(GitStrings));
        Bind(typeof(HandoverStrings));
        Bind(typeof(HomeStrings));
        Bind(typeof(ImageStrings));
        Bind(typeof(InputValidationStrings));
        Bind(typeof(InspectorStrings));
        Bind(typeof(InstrumentsStrings));
        Bind(typeof(KeymapStrings));
        Bind(typeof(LanguageStrings));
        Bind(typeof(LifecycleStrings));
        Bind(typeof(MarkdownStrings));
        Bind(typeof(McpSettingsStrings));
        Bind(typeof(MermaidStrings));
        Bind(typeof(ModelCatalogStrings));
        Bind(typeof(NetworkStrings));
        Bind(typeof(NotificationsStrings));
        Bind(typeof(OnboardingStrings));
        Bind(typeof(PairingStrings));
        Bind(typeof(PaletteStrings));
        Bind(typeof(PlanStrings));
        Bind(typeof(PrCommentsStrings));
        Bind(typeof(PreviewStrings));
        Bind(typeof(ProjectCreationStrings));
        Bind(typeof(ProjectFlowStrings));
        Bind(typeof(ProjectStrings));
        Bind(typeof(PromptsStrings));
        Bind(typeof(ProviderStrings));
        Bind(typeof(QuestionsStrings));
        Bind(typeof(RateLimitStrings));
        Bind(typeof(RemovalStrings));
        Bind(typeof(ResourceInspectorStrings));
        Bind(typeof(ReviewStrings));
        Bind(typeof(SessionStrings));
        Bind(typeof(ShellStrings));
        Bind(typeof(TerminalStrings));
        Bind(typeof(TimelineStrings));
        Bind(typeof(ToolsLimitsStrings));
        Bind(typeof(TranscriptScrollStrings));
        Bind(typeof(TreeMenuStrings));
        Bind(typeof(UpdatesStrings));
        Bind(typeof(UsageStrings));
        Bind(typeof(ViewerStrings));
        Bind(typeof(WebStrings));
        return [.. accessors];

        void Bind([DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)] Type table)
        {
            foreach (var property in table.GetProperties(BindingFlags.Public | BindingFlags.Static))
            {
                if (property.PropertyType == typeof(string) && property.GetIndexParameters().Length == 0)
                {
                    accessors.Add((Func<string>)Delegate.CreateDelegate(typeof(Func<string>), property.GetGetMethod()!));
                }
            }
        }
    }
}
