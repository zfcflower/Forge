namespace Forge.App.Cushty.Backend;

/// <summary>
/// Parses and writes the comma separated font chain stored in <c>settings.json</c>: the primary family first, then up
/// to <see cref="MaxFallbacks"/> fallback families in priority order (<see cref="MaxFamilies"/> total).
/// </summary>
internal static class ForgeFontChain
{
    public const int MaxFallbacks = 3;

    public const int MaxFamilies = MaxFallbacks + 1;

    public static string[] Parse(string? chain)
    {
        if (string.IsNullOrWhiteSpace(chain))
        {
            return [];
        }

        var text = chain.AsSpan();
        var result = new List<string>(MaxFamilies);
        var pos = 0;
        while (pos <= text.Length)
        {
            var next = text[pos..].IndexOfAny(',', ';');
            var end = next >= 0 ? pos + next : text.Length;
            var part = text[pos..end].Trim();
            if (part.Length > 0)
            {
                var name = part.ToString();
                if (!Contains(result, name))
                {
                    result.Add(name);
                    if (result.Count == MaxFamilies)
                    {
                        break;
                    }
                }
            }

            if (next < 0)
            {
                break;
            }

            pos = end + 1;
        }

        return result.Count == 0 ? [] : [.. result];
    }

    public static string Primary(string? chain)
    {
        if (string.IsNullOrWhiteSpace(chain))
        {
            return string.Empty;
        }

        var text = chain.AsSpan().Trim();
        var cut = text.IndexOfAny(',', ';');
        if (cut >= 0)
        {
            text = text[..cut].Trim();
        }

        return text.ToString();
    }

    public static string[] Fallbacks(string? chain)
    {
        var parsed = Parse(chain);
        return parsed.Length <= 1 ? [] : parsed[1..];
    }

    public static string Normalize(string? chain, string defaultPrimary) =>
        Join(Primary(chain), Fallbacks(chain), defaultPrimary);

    public static string Join(IReadOnlyList<string>? families)
    {
        if (families is not { Count: > 0 })
        {
            return string.Empty;
        }

        var names = new List<string>(MaxFamilies);
        for (var i = 0; i < families.Count && names.Count < MaxFamilies; i++)
        {
            var name = families[i];
            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            name = name.Trim();
            if (!Contains(names, name))
            {
                names.Add(name);
            }
        }

        return names.Count == 0 ? string.Empty : string.Join(", ", names);
    }

    public static string Join(string? primary, IReadOnlyList<string>? fallbacks, string defaultPrimary)
    {
        var first = string.IsNullOrWhiteSpace(primary) ? string.Empty : primary.Trim();
        if (fallbacks is not { Count: > 0 })
        {
            return first;
        }

        if (first.Length == 0)
        {
            first = defaultPrimary.Trim();
        }

        var names = new List<string>(MaxFamilies) { first };
        for (var i = 0; i < fallbacks.Count && names.Count < MaxFamilies; i++)
        {
            var name = fallbacks[i];
            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            name = name.Trim();
            if (!Contains(names, name))
            {
                names.Add(name);
            }
        }

        return string.Join(", ", names);
    }

    private static bool Contains(List<string> names, string name)
    {
        for (var i = 0; i < names.Count; i++)
        {
            if (names[i].Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
