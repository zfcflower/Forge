using System.Globalization;
using System.Text.Json;

namespace Forge.Abstractions;

/// <summary>
/// The one shape a cut tool answer ends with: the exact call that continues it. Every tool that can be continued prints
/// <c>next: &lt;tool&gt; {&lt;arguments&gt;}</c>, with the arguments already JSON-escaped, so the model copies one line instead of
/// reconstructing an offset (and the tools that cannot be continued say how to narrow instead - there is no third shape).
/// </summary>
public static class Continuation
{
    /// <summary><c>next: read {"path":"a.cs","offset":200}</c> - printed verbatim, so it can be sent as it stands.</summary>
    public static string Next(string tool, string argumentsJson)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tool);
        ArgumentNullException.ThrowIfNull(argumentsJson);
        return string.Concat("next: ", tool, " ", argumentsJson);
    }

    /// <summary>One argument pair of the call above, with the value escaped as JSON requires.</summary>
    public static string Json(string name, string value) =>
        string.Concat(Quote(name), ":", Quote(value));

    /// <summary>One numeric argument pair of the call above; numbers are culture-invariant so the call parses anywhere.</summary>
    public static string Json(string name, long value) =>
        string.Concat(Quote(name), ":", value.ToString(CultureInfo.InvariantCulture));

    /// <summary>The whole argument object, in the order the pairs were given.</summary>
    public static string Arguments(params string[] pairs)
    {
        ArgumentNullException.ThrowIfNull(pairs);
        return string.Concat("{", string.Join(',', pairs), "}");
    }

    private static string Quote(string value) =>
        string.Concat("\"", JsonEncodedText.Encode(value ?? string.Empty).ToString(), "\"");
}
