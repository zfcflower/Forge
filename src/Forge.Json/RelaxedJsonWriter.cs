using System.Text;
using System.Text.Json;
using Odinson;

namespace Forge.Json;

/// <summary>
/// Writes JSON through Odinson's <see cref="JsonWriter"/> with its <c>Put</c> methods only, so a string can carry the
/// escapes Forge's existing <c>UnsafeRelaxedJsonEscaping</c> output uses and a document can be indented.
/// </summary>
/// <remarks>
/// Odinson's <c>Write</c> methods keep their comma state inside the writer and its <c>Put</c> methods do not: after a
/// <c>Put</c> call the next <c>Write</c> call sees a value where a separator was due and throws. This wrapper writes
/// every separator itself and calls only <c>Put</c> methods, so hand-written <see cref="IJson{TSelf}"/> code never
/// touches that state.
/// </remarks>
public ref struct RelaxedJsonWriter
{
    private readonly ref JsonWriter writer;
    private readonly bool relaxed;
    private readonly bool indented;
    private ulong filled;
    private int depth;
    private bool afterName;

    public RelaxedJsonWriter(ref JsonWriter writer, bool relaxed = true, bool indented = false)
    {
        this.writer = ref writer;
        this.relaxed = relaxed;
        this.indented = indented;
    }

    /// <summary>The bit of the container that is open now.</summary>
    private readonly ulong Level => 1UL << (depth - 1);

    public void StartObject()
    {
        BeforeValue();
        if (writer.PutStart((byte)'{'))
        {
            Push();
        }
    }

    public void EndObject() => End((byte)'}');

    public void StartArray()
    {
        BeforeValue();
        if (writer.PutStart((byte)'['))
        {
            Push();
        }
    }

    public void EndArray() => End((byte)']');

    /// <summary>Writes a member's name and the colon that follows it; its value comes next.</summary>
    public void PropertyName(ReadOnlySpan<char> name)
    {
        if (depth == 0)
        {
            throw new InvalidOperationException("A property name needs an open object.");
        }

        Separate();
        WriteText(name);
        writer.PutRaw(":"u8);
        if (indented)
        {
            writer.PutRaw(" "u8);
        }

        afterName = true;
    }

    public void PropertyName(string name) => PropertyName(name.AsSpan());

    public void String(string? value)
    {
        BeforeValue();
        if (relaxed)
        {
            writer.PutRelaxedStringOrNull(value);
        }
        else
        {
            writer.PutStringOrNull(value);
        }
    }

    public void String(ReadOnlySpan<char> value)
    {
        BeforeValue();
        WriteText(value);
    }

    public void Number(long value)
    {
        BeforeValue();
        writer.PutSigned(value);
    }

    public void Number(ulong value)
    {
        BeforeValue();
        writer.PutUnsigned(value);
    }

    public void Number(double value)
    {
        BeforeValue();
        writer.PutDouble(value);
    }

    public void Number(float value)
    {
        BeforeValue();
        writer.PutSingle(value);
    }

    public void Number(decimal value)
    {
        BeforeValue();
        writer.PutDecimal(value);
    }

    public void Boolean(bool value)
    {
        BeforeValue();
        writer.PutBoolean(value);
    }

    public void Null()
    {
        BeforeValue();
        writer.PutRaw("null"u8);
    }

    /// <summary>Writes JSON that is known to be valid as it stands.</summary>
    public void Raw(ReadOnlySpan<byte> json)
    {
        BeforeValue();
        writer.PutRaw(json);
    }

    /// <summary>Writes a value of a type with Odinson's <c>[Json]</c>.</summary>
    public void Value<T>(T value)
        where T : IJson<T>
    {
        BeforeValue();
        value.WriteJson(ref writer);
    }

    /// <summary>Writes any JSON value, re-escaping its strings the way this writer is set up to.</summary>
    public void Json(JsonAny value)
    {
        switch (value.Kind)
        {
            case JsonValueKind.Object:
                StartObject();
                foreach (var (name, member) in value.Properties)
                {
                    PropertyName(name);
                    Json(member);
                }

                EndObject();
                break;
            case JsonValueKind.Array:
                StartArray();
                foreach (var item in value.Items)
                {
                    Json(item);
                }

                EndArray();
                break;
            case JsonValueKind.String:
                String(value.GetString());
                break;
            default:
                BeforeValue();
                RawScalar(value);
                break;
        }
    }

    private void RawScalar(JsonAny value)
    {
        var text = value.ToString();
        Span<byte> buffer = stackalloc byte[64];
        if (Encoding.UTF8.TryGetBytes(text, buffer, out var written))
        {
            writer.PutRaw(buffer[..written]);
            return;
        }

        writer.PutRaw(Encoding.UTF8.GetBytes(text));
    }

    private void BeforeValue()
    {
        if (afterName)
        {
            afterName = false;
            return;
        }

        Separate();
    }

    private void Separate()
    {
        if (depth == 0)
        {
            return;
        }

        if ((filled & Level) != 0)
        {
            writer.PutRaw(","u8);
        }

        filled |= Level;
        if (indented)
        {
            NewLine(depth);
        }
    }

    private void End(byte close)
    {
        if (depth == 0)
        {
            return;
        }

        if (indented && (filled & Level) != 0)
        {
            NewLine(depth - 1);
        }

        filled &= ~Level;
        depth--;
        afterName = false;
        writer.PutEnd(close);
    }

    private void Push()
    {
        depth++;
        filled &= ~Level;
    }

    private void NewLine(int level)
    {
        writer.PutRaw("\n"u8);
        for (var i = 0; i < level; i++)
        {
            writer.PutRaw("  "u8);
        }
    }

    private void WriteText(ReadOnlySpan<char> text)
    {
        if (relaxed)
        {
            writer.PutRelaxedString(text);
        }
        else
        {
            writer.PutString(text);
        }
    }
}
