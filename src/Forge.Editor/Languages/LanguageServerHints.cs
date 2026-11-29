namespace Forge.Editor.Languages;

/// <summary>What to tell the user about a file whose language has a well-known server that is not installed.</summary>
public sealed record LanguageServerHint(string LanguageId, string DisplayName, string Install);

/// <summary>
/// Install advice per language, for a file no server serves. Advice only: Forge never downloads or installs a server. The
/// extension table is the discovery table's, so a language is hinted exactly when discovery would have served it.
/// </summary>
public static class LanguageServerHints
{
    private static readonly (string LanguageId, string DisplayName, string Install)[] Table =
    [
        ("csharp", "C#", "dotnet tool install -g roslyn-language-server --prerelease"),
        ("typescript", "TypeScript", "npm install -g typescript-language-server typescript"),
        ("javascript", "JavaScript", "npm install -g typescript-language-server typescript"),
        ("json", "JSON", "npm install -g vscode-langservers-extracted"),
        ("css", "CSS", "npm install -g vscode-langservers-extracted"),
        ("html", "HTML", "npm install -g vscode-langservers-extracted"),
        ("python", "Python", "npm install -g pyright"),
        ("go", "Go", "go install golang.org/x/tools/gopls@latest"),
        ("rust", "Rust", "rustup component add rust-analyzer"),
        ("cpp", "C/C++", "install clangd (part of LLVM)"),
        ("shell", "Shell", "npm install -g bash-language-server"),
        ("yaml", "YAML", "npm install -g yaml-language-server"),
        ("lua", "Lua", "install lua-language-server"),
    ];

    /// <summary>The hint for the language of <paramref name="path"/>, or null when the file is not one a known server serves.</summary>
    public static LanguageServerHint? ForPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        var name = Path.GetFileName(path);
        foreach (var (languageId, displayName, install) in Table)
        {
            foreach (var extension in LanguageServerDiscovery.ExtensionsFor(languageId))
            {
                if (name.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
                {
                    return new LanguageServerHint(languageId, displayName, install);
                }
            }
        }

        return null;
    }
}
