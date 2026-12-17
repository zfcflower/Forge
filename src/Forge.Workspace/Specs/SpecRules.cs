using System.Globalization;
using System.Text.RegularExpressions;

namespace Forge.Workspace;

/// <summary>One rule line of a spec body: the identifier it cites and the 1-based line it sits on.</summary>
internal sealed record SpecRule(int Line, string Id);

/// <summary>
/// The rule lines of a spec body: a list item, outside fenced code blocks, whose first token is its backticked identifier
/// <c>&lt;spec-id&gt;-&lt;n&gt;</c>. The rules live in the body — there is no dedicated section — and only their identifier
/// shape and uniqueness are checked.
/// </summary>
internal static class SpecRules
{
    private static readonly Regex RuleLine = new(
        @"^\s*[-*+]\s+`(?<id>[A-Za-z0-9][A-Za-z0-9._-]*-[0-9]+)`",
        RegexOptions.CultureInvariant);

    public static IReadOnlyList<SpecRule> Scan(string body)
    {
        ArgumentNullException.ThrowIfNull(body);
        var rules = new List<SpecRule>();
        foreach (var (index, text) in SpecSections.ProseLines([.. TextLines.Split(body)]))
        {
            if (RuleLine.Match(text) is { Success: true } match)
            {
                rules.Add(new SpecRule(index + 1, match.Groups["id"].Value));
            }
        }

        return rules;
    }

    /// <summary>
    /// The number of a rule identifier that names <paramref name="specId"/>, or false when it names another spec or its
    /// number is not canonical (empty, leading zero, non-digit, overflow) — <c>foo-bar-1</c> and <c>foo-01</c> are both
    /// malformed in spec <c>foo</c>.
    /// </summary>
    public static bool TryNumber(string specId, string ruleId, out int number)
    {
        number = 0;
        var prefix = specId + "-";
        if (!ruleId.StartsWith(prefix, StringComparison.Ordinal))
        {
            return false;
        }

        var digits = ruleId[prefix.Length..];
        return digits.Length > 0
            && digits[0] != '0'
            && int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out number);
    }
}
