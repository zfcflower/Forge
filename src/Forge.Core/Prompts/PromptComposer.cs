using System.Security.Cryptography;
using System.Text;
using Forge.Abstractions;

namespace Forge.Core.Prompts;

/// <summary>
/// Builds the three prompt layers plus the optional role text into one stable, cacheable prefix and
/// keeps all per-turn dynamic text after it.
/// </summary>
public sealed class PromptComposer : IPromptComposer
{
    public const string SystemHeading = "# System";

    /// <summary>The artifacts section: stable bytes, and not part of the <see cref="SystemHeading"/> layer so a replaced
    /// <c>system</c> slot keeps it.</summary>
    public const string ArtifactsHeading = "# Artifacts";
    public const string GlobalAgentHeading = "# Global Agent";
    public const string ProjectAgentHeading = "# Project Agent";
    public const string RoleHeading = "# Role";

    private const int PrefixKeyBytes = 16;
    private static readonly string DefaultSystem = TextNormalizer.Normalize(BuiltInPrompts.System);

    public ComposedPrompt Compose(PromptInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(input.Layers);
        var layers = input.Layers;

        var builder = new StringBuilder(2048);
        AppendSection(builder, SystemHeading, EffectiveSystem(layers.System, input.Profile));
        if (input.Profile == PromptProfile.Coding)
        {
            AppendSection(builder, ArtifactsHeading, BuiltInPrompts.Artifacts);
        }

        AppendLayer(builder, GlobalAgentHeading, layers.GlobalAgent);
        AppendLayer(builder, ProjectAgentHeading, layers.ProjectAgent);
        AppendLayer(builder, RoleHeading, input.AgentRole);
        return new ComposedPrompt(builder.ToString());
    }

    public ComposedPrompt Compose(PromptLayers layers, string? agentRole = null) =>
        Compose(new PromptInput(layers, agentRole, PromptProfile.Coding));

    /// <summary>Cache key for a composed prompt; depends only on <see cref="ComposedPrompt.StablePrefix"/>.</summary>
    public static string PrefixKey(ComposedPrompt prompt)
    {
        ArgumentNullException.ThrowIfNull(prompt);
        Span<byte> hash = stackalloc byte[32];
        var length = Encoding.UTF8.GetByteCount(prompt.StablePrefix);
        if (length <= 1024)
        {
            Span<byte> utf8 = stackalloc byte[length];
            Encoding.UTF8.GetBytes(prompt.StablePrefix, utf8);
            SHA256.HashData(utf8, hash);
        }
        else
        {
            SHA256.HashData(Encoding.UTF8.GetBytes(prompt.StablePrefix), hash);
        }

        return Convert.ToHexStringLower(hash[..PrefixKeyBytes]);
    }

    /// <summary>
    /// The <see cref="PromptLayers.System"/> text as this profile sends it: the effective <c>system</c> slot, which
    /// already is the built-in text, a replacement, or the built-in with appended text. Blank falls back to
    /// <see cref="BuiltInPrompts.System"/> for a coding agent or <see cref="BuiltInPrompts.ReadOnlySystem"/> for a
    /// read-only one. A customized system slot is kept verbatim for both profiles.
    /// </summary>
    public static string EffectiveSystem(string? systemText, PromptProfile profile)
    {
        var text = TextNormalizer.Normalize(systemText);
        if (text.Length == 0)
        {
            text = DefaultSystem;
        }

        return profile == PromptProfile.ReadOnly && string.Equals(text, DefaultSystem, StringComparison.Ordinal)
            ? TextNormalizer.Normalize(BuiltInPrompts.ReadOnlySystem)
            : text;
    }

    private static void AppendLayer(StringBuilder builder, string heading, string? text)
    {
        var body = TextNormalizer.Normalize(text);
        if (body.Length == 0)
        {
            return;
        }

        AppendSection(builder, heading, body);
    }

    private static void AppendSection(StringBuilder builder, string heading, string body) =>
        AppendSection(builder, heading, body, headingInsideBody: false);

    /// <summary>
    /// One section: a blank line before it (the prefix starts clean), then the heading and the body - or, when
    /// <paramref name="headingInsideBody"/> is set, the body alone, because it carries the heading as its first line.
    /// </summary>
    private static void AppendSection(StringBuilder builder, string heading, string body, bool headingInsideBody)
    {
        if (builder.Length > 0)
        {
            builder.Append("\n\n");
        }

        if (headingInsideBody)
        {
            builder.Append(body);
            return;
        }

        builder.Append(heading).Append("\n\n").Append(body);
    }
}
