using Forge.Abstractions.Logging;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// <see cref="ForgeLog"/> is the one logging implementation the whole product shares, so what it must never lose: a report
/// arrives with its area as the category, a blank area is folded to <c>diagnostics.invalid</c> instead of throwing at a
/// call site inside a <c>catch</c>, repeated identical lines are written once with their count, and the file starts with a
/// line naming the build it came from. The installed factory is process wide, so this collection runs alone.
/// </summary>
[Collection(ForgeLogCollection.Name)]
public sealed class ForgeLogTests
{
    [Fact]
    public void A_report_reaches_the_installed_factory_under_its_area()
    {
        var captured = new CapturingLoggerFactory();
        using (ForgeLog.Use(captured))
        {
            ForgeLog.Report("mcp.start", new InvalidOperationException("the server never answered"));
        }

        var line = Assert.Single(captured.Lines, static record => record.Category == "mcp.start");
        Assert.Equal(LogLevel.Error, line.Level);
        Assert.Equal("mcp.start", line.Message);
        Assert.IsType<InvalidOperationException>(line.Error);
    }

    [Fact]
    public void A_blank_area_does_not_throw_at_the_caller()
    {
        var captured = new CapturingLoggerFactory();
        using (ForgeLog.Use(captured))
        {
            ForgeLog.Report("  ", new InvalidOperationException("the server never answered"));
        }

        Assert.Single(captured.Lines, static record => record.Category == ForgeLog.InvalidArea);
    }

    [Fact]
    public void Installing_a_factory_is_undone_when_the_scope_ends()
    {
        var captured = new CapturingLoggerFactory();
        using (ForgeLog.Use(captured))
        {
            Assert.Same(captured, ForgeLog.Current);
        }

        Assert.NotSame(captured, ForgeLog.Current);
    }

    [Fact]
    public void Repeated_identical_lines_are_folded_and_counted_in_the_file()
    {
        var directory = Path.Combine(Path.GetTempPath(), "forge-log-" + Guid.NewGuid().ToString("n"));
        try
        {
            using (ForgeLogStart.Start("test", directory, "C:/workspace"))
            {
                for (var i = 0; i < 3; i++)
                {
                    ForgeLog.Warn("renderer", "Attribute 'font-size' cannot be set");
                }

                ForgeLog.Warn("renderer", "a different line is its own entry");
            }

            var file = Assert.Single(Directory.GetFiles(Path.Combine(directory, "logs"), "forge-test-*.log"));
            var lines = File.ReadAllLines(file);

            // One banner, one written occurrence of the repeated line, one distinct line, and the count the folding owed
            // the repeated one when the process shut down.
            Assert.Contains(lines, static line => line.Contains("role=test", StringComparison.Ordinal) && line.Contains("C:/workspace", StringComparison.Ordinal));
            Assert.Single(lines, static line => line.Contains("Attribute 'font-size' cannot be set (x3)", StringComparison.Ordinal));
            Assert.Contains(lines, static line => line.Contains("a different line is its own entry", StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    /// <summary>Records what reached it, so a test can assert on the category, level, text and exception separately.</summary>
    private sealed class CapturingLoggerFactory : ILoggerFactory
    {
        public List<(string Category, LogLevel Level, string Message, Exception? Error)> Lines { get; } = [];

        public ILogger CreateLogger(string categoryName) => new CapturingLogger(Lines, categoryName);

        public void AddProvider(ILoggerProvider provider)
        {
        }

        public void Dispose()
        {
        }
    }

    private sealed class CapturingLogger(List<(string Category, LogLevel Level, string Message, Exception? Error)> lines, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (lines)
            {
                lines.Add((category, logLevel, formatter(state, exception), exception));
            }
        }
    }
}

/// <summary>The installed factory is one process-wide slot; only one test class may own it at a time.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
[System.Diagnostics.CodeAnalysis.SuppressMessage("Naming", "CA1711:Identifiers should not have incorrect suffix",
    Justification = "The xunit collection-definition convention names these classes after the collection they define; the suffix is the framework's vocabulary, not a type hierarchy.")]
public sealed class ForgeLogCollection
{
    public const string Name = "forge-log";
}
