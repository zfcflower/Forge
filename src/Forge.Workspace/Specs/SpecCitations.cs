using System.Text;
using System.Text.RegularExpressions;

namespace Forge.Workspace;

/// <summary>One rule id cited in a file other than the spec that declares it.</summary>
internal sealed record SpecCitation(string RuleId, string Path);

/// <summary>
/// Rule ids cited outside their spec — a test comment or source line naming <c>&lt;spec-id&gt;-&lt;n&gt;</c>. Renaming a
/// spec's id rewrites them; deleting a spec reports the ones left behind. The walk takes the same filter as the index, so
/// an ignored directory is neither rewritten nor reported.
/// </summary>
internal static class SpecCitations
{
    private static readonly RegexOptions Options = RegexOptions.CultureInvariant;

    /// <summary>Rewrites every <c>oldId-n</c> citation in the workspace's text files, reporting each file changed.</summary>
    public static async Task<IReadOnlyList<(string Path, int Count)>> RewriteAsync(
        SpecGraph graph,
        string oldId,
        string newId,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentException.ThrowIfNullOrWhiteSpace(oldId);
        ArgumentException.ThrowIfNullOrWhiteSpace(newId);
        var pattern = RulePattern(oldId);
        var changed = new List<(string Path, int Count)>();
        foreach (var file in graph.EnumerateFiles(ct))
        {
            ct.ThrowIfCancellationRequested();
            if (await SpecTextFile.ReadAsync(file.FullName, ct).ConfigureAwait(false) is not { } text || !pattern.IsMatch(text.Content))
            {
                continue;
            }

            var count = 0;
            var replaced = pattern.Replace(text.Content, match =>
            {
                count++;
                return $"{newId}-{match.Groups["n"].Value}";
            });
            await SpecTextFile.WriteAsync(file.FullName, replaced, text.HasBom, ct).ConfigureAwait(false);
            changed.Add((graph.RelativePathOf(file.FullName), count));
        }

        return changed;
    }

    /// <summary>The rule ids of one spec that the workspace still cites in files other than the spec itself.</summary>
    public static async Task<IReadOnlyList<SpecCitation>> FindAsync(
        SpecGraph graph,
        string specId,
        IReadOnlyList<string> ruleIds,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentException.ThrowIfNullOrWhiteSpace(specId);
        ArgumentNullException.ThrowIfNull(ruleIds);
        if (ruleIds.Count == 0)
        {
            return [];
        }

        var pattern = RulePattern(specId);
        var cited = new HashSet<string>(ruleIds, StringComparer.Ordinal);
        var found = new List<SpecCitation>();
        foreach (var file in graph.EnumerateFiles(ct))
        {
            ct.ThrowIfCancellationRequested();
            if (await SpecTextFile.ReadAsync(file.FullName, ct).ConfigureAwait(false) is not { } text || !pattern.IsMatch(text.Content))
            {
                continue;
            }

            var path = graph.RelativePathOf(file.FullName);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (Match match in pattern.Matches(text.Content))
            {
                var ruleId = $"{specId}-{match.Groups["n"].Value}";
                if (cited.Contains(ruleId) && seen.Add(ruleId))
                {
                    found.Add(new SpecCitation(ruleId, path));
                }
            }
        }

        return found;
    }

    /// <summary>
    /// Matches <c>&lt;specId&gt;-&lt;n&gt;</c> as a whole identifier: what stands before the id must not be another
    /// identifier character, so <c>my-foo-3</c> is not a citation of spec <c>foo</c>'s rule 3, and the number runs to the
    /// end of its digits, so <c>foo-30</c> is not <c>foo-3</c>.
    /// </summary>
    private static Regex RulePattern(string specId) =>
        new($@"(?<![A-Za-z0-9._-]){Regex.Escape(specId)}-(?<n>[0-9]+)(?![0-9])", Options);
}

/// <summary>A workspace text file as the citation walk reads and writes it: strict UTF-8, BOM kept as it was.</summary>
internal readonly record struct SpecTextFile(string Content, bool HasBom)
{
    private static readonly UTF8Encoding Strict = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>The file's text, or null when it is unreadable, not UTF-8, or binary (a NUL byte).</summary>
    public static async Task<SpecTextFile?> ReadAsync(string path, CancellationToken ct)
    {
        byte[] bytes;
        try
        {
            bytes = await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }

        var hasBom = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;
        var offset = hasBom ? 3 : 0;
        try
        {
            var content = Strict.GetString(bytes, offset, bytes.Length - offset);
            return content.Contains('\0', StringComparison.Ordinal) ? null : new SpecTextFile(content, hasBom);
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
    }

    public static Task WriteAsync(string path, string content, bool hasBom, CancellationToken ct) =>
        File.WriteAllTextAsync(path, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: hasBom), ct);
}
