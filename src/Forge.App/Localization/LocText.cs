namespace Forge.App.Localization;

/// <summary>
/// A text resolved in the current UI language when it is shown, not when it is created: a text id and its format
/// arguments, or a plural group and a count. Anything stored now and displayed later (startup diagnostics, provider
/// status, session notices, turn footnotes) is a <see cref="LocText"/>, so a language switch re-renders it.
/// <para>A text is built by a generated accessor (<c>SomeStrings.TheirThingText(args)</c>), by a key constant for the data
/// channel (<c>SomeStrings.Keys.TheirThing</c>), or by <see cref="Literal"/> for text that must not be translated (an
/// exception message from the OS, a path). An argument that is itself a <see cref="LocText"/> is resolved at the same
/// time, through <see cref="ToString"/>.</para>
/// </summary>
internal readonly struct LocText : IEquatable<LocText>
{
    private readonly Shape shape;
    private readonly int id;
    private readonly long count;
    private readonly string? text;
    private readonly object?[]? args;

    /// <summary>A text by id, with the arguments its placeholders expect.</summary>
    internal LocText(int id, object?[]? args)
    {
        shape = Shape.Text;
        this.id = id;
        count = 0;
        text = null;
        this.args = args is { Length: > 0 } ? args : null;
    }

    /// <summary>A count-dependent text by plural group; the form is chosen when it is resolved.</summary>
    internal LocText(int pluralGroup, long count, object?[]? args)
    {
        shape = Shape.Plural;
        id = pluralGroup;
        this.count = count;
        text = null;
        this.args = args is { Length: > 0 } ? args : null;
    }

    /// <summary>A text whose key arrived as data; the id is looked up once, here, not on every resolve.</summary>
    public LocText(string key)
        : this(key, null)
    {
    }

    /// <summary>A text whose key arrived as data, with its arguments.</summary>
    public LocText(string key, object?[]? args)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        // A key that arrived as data is resolved once, here: every later resolve is the same array index.
        if (Loc.TryGetId(key, out var textId))
        {
            shape = Shape.Text;
            id = textId;
        }
        else
        {
            shape = Shape.Keyed;
            id = -1;
        }

        count = 0;
        text = key;
        this.args = args is { Length: > 0 } ? args : null;
    }

    private LocText(string literal, Shape literalShape)
    {
        shape = literalShape;
        id = 0;
        count = 0;
        text = literal;
        args = null;
    }

    private enum Shape : byte
    {
        /// <summary><c>default(LocText)</c>: no id, no literal.</summary>
        Empty,

        /// <summary>Untranslated text, shown as is.</summary>
        Literal,

        /// <summary>A text id.</summary>
        Text,

        /// <summary>A plural group id and a count.</summary>
        Plural,

        /// <summary>A key that did not resolve to an id when it was created.</summary>
        Keyed,
    }

    /// <summary>True for <c>default(LocText)</c>: no id and no literal.</summary>
    public bool IsEmpty => shape == Shape.Empty;

    /// <summary>Untranslated text shown as is.</summary>
    public static LocText Literal(string text) => new(text ?? string.Empty, Shape.Literal);

    /// <summary>A count-dependent text whose base key arrived as data; see <see cref="Loc.Plural(string, long, ReadOnlySpan{object?})"/>.</summary>
    public static LocText Plural(string baseKey, long count, params object?[]? args)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(baseKey);
        return new LocText(baseKey, count, args);
    }

    private LocText(string baseKey, long count, object?[]? inner)
    {
        shape = Shape.Plural;
        id = -1;
        this.count = count;
        text = baseKey;
        args = inner is { Length: > 0 } ? inner : null;
    }

    /// <summary>The text in the current language; empty for <see cref="IsEmpty"/>.</summary>
    public string Resolve() => shape switch
    {
        Shape.Empty => string.Empty,
        Shape.Literal => text ?? string.Empty,
        Shape.Keyed => args is null ? Loc.Instance[text!] : Loc.Instance.Format(text!, args),
        Shape.Plural => id >= 0
            ? Loc.Instance.Plural(id, count, args ?? [])
            : Loc.Instance.Plural(text!, count, args ?? []),
        _ => args is null ? Loc.Instance.Text(id) : Loc.Instance.Format(id, args),
    };

    public override string ToString() => Resolve();

    public bool Equals(LocText other)
    {
        if (shape != other.shape || id != other.id || count != other.count
            || !string.Equals(text, other.text, StringComparison.Ordinal))
        {
            return false;
        }

        var left = args.AsSpan();
        var right = other.args.AsSpan();
        if (left.Length != right.Length)
        {
            return false;
        }

        for (var index = 0; index < left.Length; index++)
        {
            if (!Equals(left[index], right[index]))
            {
                return false;
            }
        }

        return true;
    }

    public override bool Equals(object? obj) => obj is LocText other && Equals(other);

    public override int GetHashCode() => HashCode.Combine((byte)shape, id, count, text, args?.Length ?? 0);

    public static bool operator ==(LocText left, LocText right) => left.Equals(right);

    public static bool operator !=(LocText left, LocText right) => !left.Equals(right);
}
