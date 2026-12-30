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
    private readonly object? slot0;
    private readonly object? slot1;

    /// <summary>A text by id, with the arguments its placeholders expect.</summary>
    internal LocText(int id, object?[]? args)
        : this(id, args.AsSpan())
    {
    }

    /// <summary>A text by id, storing up to two arguments inline without a heap array.</summary>
    internal LocText(int id, ReadOnlySpan<object?> args)
    {
        this.id = id;
        count = 0;
        switch (args.Length)
        {
            case 0:
                shape = Shape.Text0;
                slot0 = null;
                slot1 = null;
                break;
            case 1:
                shape = Shape.Text1;
                slot0 = args[0];
                slot1 = null;
                break;
            case 2:
                shape = Shape.Text2;
                slot0 = args[0];
                slot1 = args[1];
                break;
            default:
                shape = Shape.TextN;
                slot0 = args.ToArray();
                slot1 = null;
                break;
        }
    }

    /// <summary>A count-dependent text by plural group; the form is chosen when it is resolved.</summary>
    internal LocText(int pluralGroup, long count, object?[]? args)
        : this(pluralGroup, count, args.AsSpan())
    {
    }

    /// <summary>A count-dependent text by plural group, storing up to two extra arguments inline without a heap array.</summary>
    internal LocText(int pluralGroup, long count, ReadOnlySpan<object?> args)
    {
        id = pluralGroup;
        this.count = count;
        switch (args.Length)
        {
            case 0:
                shape = Shape.Plural0;
                slot0 = null;
                slot1 = null;
                break;
            case 1:
                shape = Shape.Plural1;
                slot0 = args[0];
                slot1 = null;
                break;
            case 2:
                shape = Shape.Plural2;
                slot0 = args[0];
                slot1 = args[1];
                break;
            default:
                shape = Shape.PluralN;
                slot0 = args.ToArray();
                slot1 = null;
                break;
        }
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
        // A key that arrived as data is resolved once, here: every later resolve is the same array index, and the text
        // equals the one a generated accessor builds for the same key.
        count = 0;
        if (Loc.TryGetId(key, out var textId))
        {
            id = textId;
            switch (args?.Length ?? 0)
            {
                case 0:
                    shape = Shape.Text0;
                    slot0 = null;
                    slot1 = null;
                    break;
                case 1:
                    shape = Shape.Text1;
                    slot0 = args![0];
                    slot1 = null;
                    break;
                case 2:
                    shape = Shape.Text2;
                    slot0 = args![0];
                    slot1 = args[1];
                    break;
                default:
                    shape = Shape.TextN;
                    slot0 = args;
                    slot1 = null;
                    break;
            }
        }
        else
        {
            shape = Shape.Keyed;
            id = -1;
            slot0 = key;
            slot1 = args is { Length: > 0 } ? args : null;
        }
    }

    private LocText(string literal, Shape literalShape)
    {
        shape = literalShape;
        id = 0;
        count = 0;
        slot0 = literal;
        slot1 = null;
    }

    private enum Shape : byte
    {
        /// <summary><c>default(LocText)</c>: no id, no literal.</summary>
        Empty,

        /// <summary>Untranslated text, shown as is.</summary>
        Literal,

        /// <summary>A text id with no arguments.</summary>
        Text0,

        /// <summary>A text id with one inline argument.</summary>
        Text1,

        /// <summary>A text id with two inline arguments.</summary>
        Text2,

        /// <summary>A text id with three or more arguments in an array.</summary>
        TextN,

        /// <summary>A plural group id and a count with no extra arguments.</summary>
        Plural0,

        /// <summary>A plural group id and a count with one inline extra argument.</summary>
        Plural1,

        /// <summary>A plural group id and a count with two inline extra arguments.</summary>
        Plural2,

        /// <summary>A plural group id and a count with three or more extra arguments in an array.</summary>
        PluralN,

        /// <summary>A key that did not resolve to an id when it was created.</summary>
        Keyed,
    }

    /// <summary>True for <c>default(LocText)</c>: no id and no literal.</summary>
    public bool IsEmpty => shape == Shape.Empty;

    /// <summary>Untranslated text shown as is.</summary>
    public static LocText Literal(string text) => new(text ?? string.Empty, Shape.Literal);

    /// <summary>The text in the current language; empty for <see cref="IsEmpty"/>.</summary>
    public string Resolve() => shape switch
    {
        Shape.Empty => string.Empty,
        Shape.Literal => (string?)slot0 ?? string.Empty,
        Shape.Keyed => slot1 is null ? Loc.Instance[(string)slot0!] : Loc.Instance.Format((string)slot0!, (object?[])slot1),
        Shape.Text0 => Loc.Instance.Text(id),
        Shape.Text1 => Loc.Instance.Format(id, slot0),
        Shape.Text2 => Loc.Instance.Format(id, slot0, slot1),
        Shape.TextN => Loc.Instance.Format(id, ((object?[])slot0!).AsSpan()),
        Shape.Plural0 => Loc.Instance.Plural(id, count),
        Shape.Plural1 => Loc.Instance.Plural(id, count, slot0),
        Shape.Plural2 => Loc.Instance.Plural(id, count, slot0, slot1),
        Shape.PluralN => Loc.Instance.Plural(id, count, ((object?[])slot0!).AsSpan()),
        _ => string.Empty,
    };

    public override string ToString() => Resolve();

    public bool Equals(LocText other)
    {
        if (shape != other.shape || id != other.id || count != other.count)
        {
            return false;
        }

        return shape switch
        {
            Shape.Empty or Shape.Text0 or Shape.Plural0 => true,
            Shape.Literal => string.Equals((string?)slot0, (string?)other.slot0, StringComparison.Ordinal),
            Shape.Keyed => string.Equals((string?)slot0, (string?)other.slot0, StringComparison.Ordinal)
                && ArraysEqual((object?[]?)slot1, (object?[]?)other.slot1),
            Shape.Text1 or Shape.Plural1 => Equals(slot0, other.slot0),
            Shape.Text2 or Shape.Plural2 => Equals(slot0, other.slot0) && Equals(slot1, other.slot1),
            Shape.TextN or Shape.PluralN => ArraysEqual((object?[]?)slot0, (object?[]?)other.slot0),
            _ => false,
        };
    }

    private static bool ArraysEqual(object?[]? leftArray, object?[]? rightArray)
    {
        var left = leftArray.AsSpan();
        var right = rightArray.AsSpan();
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

    public override int GetHashCode() => shape switch
    {
        Shape.Literal or Shape.Text1 or Shape.Plural1 => HashCode.Combine((byte)shape, id, count, slot0),
        Shape.Text2 or Shape.Plural2 => HashCode.Combine((byte)shape, id, count, slot0, slot1),
        Shape.Keyed => HashCode.Combine((byte)shape, id, count, slot0, ((object?[]?)slot1)?.Length ?? 0),
        Shape.TextN or Shape.PluralN => HashCode.Combine((byte)shape, id, count, ((object?[]?)slot0)?.Length ?? 0),
        _ => HashCode.Combine((byte)shape, id, count),
    };

    public static bool operator ==(LocText left, LocText right) => left.Equals(right);

    public static bool operator !=(LocText left, LocText right) => !left.Equals(right);
}
