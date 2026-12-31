namespace Forge.App.Backend.Providers;

/// <summary>One command line and environment for a terminal sign-in method.</summary>
/// <param name="Program">The executable followed by its arguments.</param>
/// <param name="Environment">Environment variables to apply on top of the terminal's inherited environment.</param>
/// <param name="DisplayEnvironment">The non-secret isolation/method overrides safe to show when no terminal can be opened.</param>
internal sealed record AcpTerminalCommand(
    IReadOnlyList<string> Program,
    IReadOnlyDictionary<string, string> Environment,
    IReadOnlyDictionary<string, string> DisplayEnvironment);

/// <summary>
/// The environment references ACP providers use for <c>env_var</c> sign-in values. Settings hold only
/// <c>${secret:acp-env:&lt;providerId&gt;:&lt;VAR&gt;}</c>; the value itself lives in the encrypted
/// <see cref="ProviderSecretStore"/> under <c>acp-env:&lt;providerId&gt;:&lt;VAR&gt;</c> and is resolved to plaintext only
/// in memory when a child process is built. A missing or malformed reference resolves to null (remove the variable) and
/// never reaches a child as the literal placeholder.
/// </summary>
internal static class AcpEnvironment
{
    private const string SecretPrefix = "${secret:";

    /// <summary>The secret store reference for one provider environment variable.</summary>
    public static string Reference(string providerId, string variable) => $"acp-env:{providerId}:{variable}";

    /// <summary>The placeholder kept in <c>settings.json</c> in place of the secret value.</summary>
    public static string Placeholder(string providerId, string variable) =>
        SecretPrefix + Reference(providerId, variable) + "}";

    /// <summary>True when <paramref name="name"/> is a conventional environment variable name.</summary>
    public static bool IsValidVariableName(string? name)
    {
        if (string.IsNullOrEmpty(name) || !(char.IsAsciiLetter(name[0]) || name[0] == '_'))
        {
            return false;
        }

        for (var index = 1; index < name.Length; index++)
        {
            if (!(char.IsAsciiLetterOrDigit(name[index]) || name[index] == '_'))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>True when <paramref name="value"/> carries a Forge secret placeholder; registry metadata must never supply one.</summary>
    public static bool HasPlaceholder(string? value) =>
        value is not null && value.StartsWith(SecretPrefix, StringComparison.Ordinal);

    /// <summary>
    /// Resolves every secret placeholder in <paramref name="environment"/> that names an <c>acp-env:&lt;providerId&gt;:*</c>
    /// reference; foreign references, malformed placeholders and missing secrets become null (remove the variable).
    /// </summary>
    public static IReadOnlyDictionary<string, string?> Resolve(
        IReadOnlyDictionary<string, string?> environment,
        string providerId,
        Func<string, string?>? resolveSecret)
    {
        ArgumentNullException.ThrowIfNull(environment);
        ArgumentException.ThrowIfNullOrWhiteSpace(providerId);
        var prefix = Reference(providerId, string.Empty);
        var resolved = new Dictionary<string, string?>(environment.Count, StringComparer.Ordinal);
        foreach (var (name, value) in environment)
        {
            if (HasPlaceholder(value))
            {
                var reference = value!.EndsWith('}') && value.Length > SecretPrefix.Length + 1
                    ? value[SecretPrefix.Length..^1]
                    : null;
                resolved[name] = reference is not null && reference.StartsWith(prefix, StringComparison.Ordinal)
                    ? resolveSecret?.Invoke(reference)
                    : null;
            }
            else
            {
                resolved[name] = value;
            }
        }

        return resolved;
    }
}
