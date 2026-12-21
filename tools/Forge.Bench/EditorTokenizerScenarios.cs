using System.Text;
using Forge.Editor.TextMate;

namespace Forge.Bench;

internal static class EditorTokenizerScenarios
{
    public static IEnumerable<BenchScenario> Create(Fixtures fixtures)
    {
        _ = fixtures;
        yield return TokenizeShared();
        yield return TokenizeFresh();
    }

    private static BenchScenario TokenizeShared() =>
        new(
            "editor.tokenize.cs",
            "editor.tokenize",
            Heavy: false,
            PrepareAsync: _ =>
            {
                var source = BuildCSharpSample(40);
                var lineCount = source.AsSpan().Count('\n') + 1;
                var registry = new GrammarRegistry(includeEmbeddedGrammars: true);
                var tokenizer = new Forge.Editor.Highlighting.Tokenizer(registry);

                return Task.FromResult(new BenchCase
                {
                    Warmup = 3,
                    Iterations = 20,
                    Note = $"{lineCount} C# lines ({source.Length / 1024} KiB); reused Forge.Editor.Highlighting.Tokenizer",
                    Run = ct =>
                    {
                        var result = tokenizer.HighlightText(source, "csharp", ct);
                        var tokens = 0;
                        for (var i = 0; i < result.LineCount; i++)
                        {
                            tokens += result.GetTokens(i).Length;
                        }

                        return Task.FromResult(new OpResult(Items: lineCount, Signature: tokens, Observation: $"lines={result.LineCount} tokens={tokens} scopes={tokenizer.Scopes.Count}"));
                    },
                });
            });

    private static BenchScenario TokenizeFresh() =>
        new(
            "editor.tokenize.fresh",
            "editor.tokenize",
            Heavy: false,
            PrepareAsync: _ =>
            {
                var source = BuildCSharpSample(40);
                var lineCount = source.AsSpan().Count('\n') + 1;
                var registry = new GrammarRegistry(includeEmbeddedGrammars: true);

                return Task.FromResult(new BenchCase
                {
                    Warmup = 2,
                    Iterations = 15,
                    Note = $"{lineCount} C# lines ({source.Length / 1024} KiB); fresh Forge.Editor.Highlighting.Tokenizer per open",
                    Run = ct =>
                    {
                        var tokenizer = new Forge.Editor.Highlighting.Tokenizer(registry);
                        var result = tokenizer.HighlightText(source, "csharp", ct);
                        var tokens = 0;
                        for (var i = 0; i < result.LineCount; i++)
                        {
                            tokens += result.GetTokens(i).Length;
                        }

                        return Task.FromResult(new OpResult(Items: lineCount, Signature: tokens, Observation: $"lines={result.LineCount} tokens={tokens} scopes={tokenizer.Scopes.Count}"));
                    },
                });
            });

    private static string BuildCSharpSample(int classCount)
    {
        var sb = new StringBuilder(classCount * 512);
        sb.AppendLine("using System;");
        sb.AppendLine("using System.Collections.Generic;");
        sb.AppendLine("using System.Threading;");
        sb.AppendLine("using System.Threading.Tasks;");
        sb.AppendLine();
        sb.AppendLine("namespace Forge.Bench.Sample;");
        sb.AppendLine();

        for (var i = 0; i < classCount; i++)
        {
            sb.Append("/// <summary>Worker #").Append(i).AppendLine(" handling batched tokenization.</summary>");
            sb.Append("public sealed class SampleWorker").Append(i).AppendLine("(string name, int capacity = 64)");
            sb.AppendLine("{");
            sb.AppendLine("    private readonly Dictionary<string, int> _counts = new(capacity, StringComparer.Ordinal);");
            sb.AppendLine("    private readonly Lock _gate = new();");
            sb.AppendLine();
            sb.AppendLine("    public async ValueTask<int> ProcessAsync(ReadOnlyMemory<char> input, CancellationToken ct = default)");
            sb.AppendLine("    {");
            sb.AppendLine("        ct.ThrowIfCancellationRequested();");
            sb.AppendLine("        var text = $\"{name}:{input.Length}\\n\"; // interpolated string with escape");
            sb.AppendLine("        var total = 0;");
            sb.AppendLine("        for (var idx = 0; idx < text.Length; idx++)");
            sb.AppendLine("        {");
            sb.AppendLine("            if (char.IsLetterOrDigit(text[idx]) && total < 0x1000)");
            sb.AppendLine("            {");
            sb.AppendLine("                total += idx * 3 + 1;");
            sb.AppendLine("            }");
            sb.AppendLine("        }");
            sb.AppendLine("        await Task.CompletedTask.ConfigureAwait(false);");
            sb.AppendLine("        return total;");
            sb.AppendLine("    }");
            sb.AppendLine("}");
            sb.AppendLine();
        }

        return sb.ToString();
    }
}
