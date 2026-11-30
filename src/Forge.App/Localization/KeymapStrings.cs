#nullable enable
using System.Runtime.CompilerServices;

namespace Forge.App.Localization;

internal static partial class KeymapStrings
{
    /// <summary>The action's localized display name, resolved at call time so a language switch re-reads it.</summary>
    public static string ActionName(string displayNameKey) => Loc.Instance[displayNameKey];

}