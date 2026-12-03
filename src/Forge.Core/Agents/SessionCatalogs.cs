using Forge.Abstractions;

namespace Forge.Core.Agents;

internal static class SessionCatalogs
{
    /// <summary>The catalog surface of <paramref name="store"/>, or null when it has none (a bare <see cref="ISessionStore"/>).</summary>
    internal static ISessionCatalog? From(ISessionStore? store) => store as ISessionCatalog;
}
