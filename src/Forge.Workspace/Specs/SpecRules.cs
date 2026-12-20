using System.Globalization;
using System.Text.RegularExpressions;
using Forge.Abstractions;

namespace Forge.Workspace;

/// <summary>One rule line of a spec body: identifier, verification tag (when present) and the 1-based source line.</summary>
public sealed record SpecRule(int Line, string Id, SpecRuleTag? Tag, string? InvalidTag, string Text)
{
    public bool IsManual => Tag == SpecRuleTag.Manual;
}

/// <summary>
/// The rule lines of a spec body: a list item, outside fenced code blocks, whose first token is its backticked identifier
/// <c>&lt;spec-id&gt;-&lt;n&gt;</c>. A rule carries its verification tag as the bracketed token immediately after the
/// identifier: <c>- `billing-1` [formal:cscheck] ...</c>. The legacy <c>(manual)</c> line suffix is accepted as the
/// <see cref="SpecRuleTag.Manual"/> tag for documents written before bracketed tags.
/// </summary>
public static class SpecRules
{
    private static readonly Regex RuleLine = new(
        @"^\s*[-*+]\s+`(?<id>[A-Za-z0-9][A-Za-z0-9._-]*-[0-9]+)`\s*(?:\[(?<tag>[^\]\r\n]*)\])?",
        RegexOptions.CultureInvariant);

    public static IReadOnlyList<SpecRule> Scan(string body)
    {
        ArgumentNullException.ThrowIfNull(body);
        var rules = new List<SpecRule>();
        foreach (var (index, text) in SpecSections.ProseLines([.. TextLines.Split(body)]))
        {
            if (RuleLine.Match(text) is not { Success: true } match)
            {
                continue;
            }

            SpecRuleTag? tag = null;
            string? invalidTag = null;
            if (match.Groups["tag"].Success)
            {
                var raw = match.Groups["tag"].Value.Trim();
                if (SpecRuleTags.TryParse(raw, out var parsed))
                {
                    tag = parsed;
                }
                else
                {
                    invalidTag = raw;
                }
            }
            else if (text.TrimEnd().EndsWith("(manual)", StringComparison.OrdinalIgnoreCase))
            {
                tag = SpecRuleTag.Manual;
            }

            rules.Add(new SpecRule(index + 1, match.Groups["id"].Value, tag, invalidTag, text.Trim()));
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
