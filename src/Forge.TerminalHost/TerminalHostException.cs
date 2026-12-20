namespace Forge.TerminalHost;

/// <summary>A terminal host request that could not be served. <see cref="Code"/> is the stable failure code.</summary>
public sealed class TerminalHostException(string code, string message, Exception? innerException = null)
    : Exception(message, innerException)
{
    public string Code { get; } = code;
}
