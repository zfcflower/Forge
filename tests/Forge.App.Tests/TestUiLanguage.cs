using System.Runtime.CompilerServices;
using Forge.App.Localization;

namespace Forge.App.Tests;

/// <summary>
/// The UI language every case reads and asserts in.<para>
/// <c>Loc</c> starts on the neutral language and is then pinned, because the suite's assertions quote user-visible text. A suite whose assertions quote
/// user-visible text then passes on a Chinese Windows and fails on an English runner (and its "must not say X" assertions
/// pass there on nothing), so the language is pinned once, for the whole test process, before the first case runs. Cases
/// assert the resolved text through the same string tables, so the pin is what makes them deterministic rather than
/// language-free.</para>
/// </summary>
internal static class TestUiLanguage
{
    [ModuleInitializer]
    internal static void Pin() => Loc.Instance.Apply("zh-Hans");
}
