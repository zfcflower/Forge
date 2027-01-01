using System.Text;

namespace Forge.App.Backend;

/// <summary>
/// The identity a newly connected ACP provider is given: its display name ends in <c>-ACP</c> and its id in <c>-acp</c>, so
/// two ACP providers are told apart by name instead of only by a number (their accounts live under <c>acp/accounts/&lt;id&gt;</c>).
/// Only a new connection gets it; a provider already in settings keeps the name and id it has.
/// </summary>
internal static class AcpProviderIdentity
{
    internal const string NameSuffix = "-ACP";

    internal const string IdSuffix = "-acp";

    /// <summary>
    /// The display name: the provider's name plus <c>-ACP</c>. A name already ending in the suffix keeps it once, and an empty
    /// name becomes the suffix's word alone.
    /// </summary>
    public static string Name(string baseName)
    {
        var name = baseName.Trim();
        if (name.Length == 0)
        {
            return "ACP";
        }

        return name.EndsWith(NameSuffix, StringComparison.OrdinalIgnoreCase) ? name : name + NameSuffix;
    }

    /// <summary>
    /// The base id: the name reduced to lower-case ASCII letters and digits joined by single dashes, plus <c>-acp</c> (a slug
    /// already ending in it keeps it once). A name with nothing to slug (a Chinese name, punctuation only) falls back to
    /// <c>acp</c>; the caller makes the id unique.
    /// </summary>
    public static string Id(string baseName)
    {
        var slug = new StringBuilder(baseName.Length + IdSuffix.Length);
        var dashPending = false;
        foreach (var ch in baseName)
        {
            if (!char.IsAsciiLetterOrDigit(ch))
            {
                dashPending = slug.Length > 0;
                continue;
            }

            if (dashPending)
            {
                slug.Append('-');
                dashPending = false;
            }

            slug.Append(char.ToLowerInvariant(ch));
        }

        if (slug.Length == 0)
        {
            return "acp";
        }

        return slug.ToString().EndsWith(IdSuffix, StringComparison.Ordinal) ? slug.ToString() : slug.Append(IdSuffix).ToString();
    }
}
