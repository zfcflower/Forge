using Microsoft.CodeAnalysis;

namespace Forge.Localization.Generator;

/// <summary>
/// Turns <c>src/Forge.App/Localization/&lt;tag&gt;.resx</c> into the dense string tables and the typed accessors the app
/// reads, and checks the <c>.axaml</c> Loc bindings against them.
/// <para>Two pipelines, so an edit costs what it touches: the language files are parsed per file and compiled together
/// into the tables; each .axaml is parsed and checked on its own against the compiled key set, so editing a view never
/// re-emits the tables. Without any language file the generator is silent — no tables, no diagnostics, and no XAML check
/// because there is no key table to check against.</para>
/// </summary>
[Generator(LanguageNames.CSharp)]
public sealed class LocalizationGenerator : IIncrementalGenerator
{
    /// <summary>Wires the pipelines; every table and every diagnostic is produced from the additional files.</summary>
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var tables = context.AdditionalTextsProvider
            .Where(SourceFileParser.IsResx)
            .Select(SourceFileParser.ParseResx)
            .Where(static file => file is not null)
            .Select(static (file, _) => file!)
            .Collect()
            .Select(static (files, _) => StringTableCompiler.Compile(files));

        context.RegisterSourceOutput(tables, static (production, model) =>
        {
            foreach (var diagnostic in model.Diagnostics)
                production.ReportDiagnostic(diagnostic);

            if (model.CanEmit)
                Emitter.Emit(model, production);
        });

        var views = context.AdditionalTextsProvider
            .Where(SourceFileParser.IsXaml)
            .Select(SourceFileParser.ParseXaml)
            .Where(static file => file is { Bindings.Count: > 0 })
            .Combine(tables.Select(static (model, _) => model.Xaml));

        context.RegisterSourceOutput(views, static (production, pair) =>
        {
            if (pair.Right is { } keys)
                XamlCheck.Report(production, pair.Left!, keys);
        });
    }
}
