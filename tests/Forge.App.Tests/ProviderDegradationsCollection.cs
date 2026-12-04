using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The tests that learn or clear <c>ProviderDegradations</c> — process-wide state every provider instance shares, because a
/// field the service refuses once is expected to stay refused for the next instance.
/// <para>
/// Two kinds of test touch it: the ones below add an entry and clear the whole table in <c>Dispose</c>, and any test that
/// builds a <c>ProviderServices</c> and calls <c>Reload</c>/<c>ReloadAsync</c> clears it as well (that is what a reload means
/// for an account that may have been fixed). A class in this collection asserts that an entry learned by one instance is
/// still there for the next one, so it must not overlap with either kind — and "not overlap" cannot be arranged from the
/// other side, since those classes are ordinary tests in other collections. <see cref="CollectionDefinitionAttribute"/>
/// with parallelization disabled is what buys that: this collection runs on its own.
/// </para>
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
[System.Diagnostics.CodeAnalysis.SuppressMessage("Naming", "CA1711:Identifiers should not have incorrect suffix",
    Justification = "The xunit collection-definition convention names these classes after the collection they define; the suffix is the framework's vocabulary, not a type hierarchy.")]
public sealed class ProviderDegradationsCollection
{
    public const string Name = "provider-degradations";
}
