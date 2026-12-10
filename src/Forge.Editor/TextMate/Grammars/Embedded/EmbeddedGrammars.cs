// Governed by THIRD_PARTY_NOTICES.md: the bundled grammar files come from the Visual Studio Code extensions, each
// under the license of the project it was converted from; see THIRD_PARTY_NOTICES.md for the per-grammar sources,
// commits, licenses and copyright lines.

namespace Forge.Editor.TextMate.Grammars.Embedded;

// One bundled grammar: what it covers and a deferred accessor for its document text so the CLR does not materialize
// megabytes of literal strings until a grammar is actually compiled.
internal readonly record struct EmbeddedGrammar(string ScopeName, string? LanguageId, string[] FileExtensions, Func<string> LoadContent)
{
    public static IReadOnlyList<EmbeddedGrammar> All { get; } =
    [
        new("source.cs", "csharp", [".cs", ".csx"], static () => CSharpGrammarSource.Content),
        new("source.json", "json", [".json"], static () => JsonGrammarSource.Content),
        new("source.json.comments", "jsonc", [".jsonc"], static () => JsoncGrammarSource.Content),
        new("text.xml", "xml", [".xml", ".xsd", ".xsl", ".xslt", ".svg", ".csproj", ".props", ".targets"], static () => XmlGrammarSource.Content),
        new("text.html.basic", "html", [".html", ".htm", ".xhtml"], static () => HtmlGrammarSource.Content),
        new("text.html.derivative", null, [], static () => HtmlDerivativeGrammarSource.Content),
        new("source.css", "css", [".css"], static () => CssGrammarSource.Content),
        new("text.html.markdown", "markdown", [".md", ".markdown", ".mdx"], static () => MarkdownGrammarSource.Content),
        new("source.yaml", "yaml", [".yaml", ".yml"], static () => YamlGrammarSource.Content),
        new("source.yaml.1.2", null, [], static () => Yaml12GrammarSource.Content),
        new("source.yaml.embedded", null, [], static () => YamlEmbeddedGrammarSource.Content),
        new("source.js", "javascript", [".js", ".mjs", ".cjs", ".jsx"], static () => JavaScriptGrammarSource.Content),
        new("source.js.regexp", null, [], static () => JavaScriptRegexpGrammarSource.Content),
        new("source.ts", "typescript", [".ts", ".mts", ".cts", ".tsx"], static () => TypeScriptGrammarSource.Content),
        new("source.python", "python", [".py", ".pyi", ".pyw"], static () => PythonGrammarSource.Content),
        new("source.rust", "rust", [".rs"], static () => RustGrammarSource.Content),
        new("source.go", "go", [".go"], static () => GoGrammarSource.Content),
        new("source.shell", "shellscript", [".sh", ".bash", ".zsh", ".ksh"], static () => ShellGrammarSource.Content),
    ];
}
