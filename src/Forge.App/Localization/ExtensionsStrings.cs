#nullable enable
using System.Runtime.CompilerServices;

namespace Forge.App.Localization;

internal static partial class ExtensionsStrings
{
    /// <summary>The transport of an MCP server in the current language; a token that is neither <c>stdio</c> nor <c>http</c> shows as it arrived.</summary>
    public static string ToolMcpTransportText(string transport) => transport switch
    {
        "stdio" => ExtensionsToolMcpTransportStdio,
        "http" => ExtensionsToolMcpTransportHttp,
        _ => transport,
    };

}