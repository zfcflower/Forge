using Forge.App.Localization;

namespace Forge.Bench;

/// <summary>
/// The <c>loc</c> command: what reading a user-visible string costs, in the four shapes the app reads them in.
/// <para><c>loc.lookup.key</c> resolves every key through the string indexer (the channel a key kept as data
/// takes); <c>loc.lookup.typed</c> reads every text by id (what a generated accessor does);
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

    /// <summary>The string indexer over every key: the path a key stored as data takes.</summary>
    private static BenchScenario LookupKey()
    {
        var keys = LocTable.Keys;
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

    /// <summary>
    /// Every text by id: what a compiled call site pays, since a parameterless generated accessor is exactly
    /// <c>Loc.Instance.Text(id)</c> — measured directly, without a delegate per accessor inflating the row.
    /// </summary>
    private static BenchScenario LookupTyped()
    {
        var count = LocTable.Keys.Length;
        return Scenario(
            "loc.lookup.typed",
            $"{count} texts by id",
            count,
            () =>
            {
                long length = 0;
                for (var id = 0; id < count; id++)
                {
                    length += Loc.Instance.Text(id).Length;
                }

                return length;
            });
    }

    /// <summary>Every text that carries a placeholder, formatted with five arguments (a shorter pattern ignores the rest).</summary>
    private static BenchScenario Format()
    {
        var keys = Array.FindAll(LocTable.Keys, key => Loc.Instance[key].Contains("{0}", StringComparison.Ordinal));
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
        var keys = LocTable.Keys;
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
}
