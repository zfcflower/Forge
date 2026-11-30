#nullable enable
using Forge.App.ViewModels;
using System.Runtime.CompilerServices;

namespace Forge.App.Localization;

internal static partial class TimelineStrings
{
    /// <summary>The node's readable name in the current language, with its state when it is not idle.</summary>
    internal static string Describe(TimelineNodeKind kind, TimelineNodeState state)
    {
        var name = Loc.Instance[TimelineNodeMap.NameKey(kind)];
        var stateKey = TimelineNodeMap.StateKey(state);
        return stateKey.Length == 0 ? name : TimelineNode(name, Loc.Instance[stateKey]);
    }

}