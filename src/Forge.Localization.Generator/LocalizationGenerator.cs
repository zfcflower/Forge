using Microsoft.CodeAnalysis;

namespace Forge.Localization.Generator;

/// <summary>
/// Turns <c>src/Forge.App/Localization/Text/**/*.resx</c> into the dense string tables and the typed accessors the app
/// reads, and checks the <c>.axaml</c> bindings against them.
/// <para>One pipeline pass parses every additional file into a small immutable model and collects it, so nothing
/// re-runs on a build that changed no input. Until the first <c>.resx</c> arrives under <c>Text/</c> the generator is
/// silent — no tables, no diagnostics; the XAML check needs a key table to check against, so it stays off too.</para>
/// </summary>
[Generator(LanguageNames.CSharp)]
public sealed class LocalizationGenerator : IIncrementalGenerator
{
    /// <summary>Wires the pipeline; every table and every diagnostic is produced from the additional files.</summary>
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var files = context.AdditionalTextsProvider
            .SelectMany(static (text, cancellation) => SourceFileParser.Parse(text, cancellation));

        context.RegisterSourceOutput(files.Collect(), static (production, collected) =>
        {
            var model = StringTableCompiler.Compile(collected);
            foreach (var diagnostic in model.Diagnostics)
                production.ReportDiagnostic(diagnostic);

            if (model.CanEmit)
                Emitter.Emit(model, production);
        });
    }
}
