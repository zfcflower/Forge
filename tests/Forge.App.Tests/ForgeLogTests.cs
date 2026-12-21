using Forge.Logging;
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

    /// <summary>
    /// A task nobody awaited fails long after its owner is gone, so the line is the whole record: the exception itself is what
    /// names the faulted code, and its type name alone names nothing a reader could open.
    /// </summary>
    [Fact]
    public void An_unobserved_task_exception_is_recorded_with_its_own_exception()
    {
        var captured = new CapturingLoggerFactory();
        var fault = new AggregateException(new InvalidOperationException("the store was already closed"));

        using (ForgeLog.Use(captured))
        {
            ForgeLogStart.ReportUnobservedTaskException(fault);
        }

        var line = Assert.Single(captured.Lines, static record => record.Category == ForgeLogStart.CrashCategory);
        Assert.Equal(LogLevel.Warning, line.Level);
        Assert.Equal("unobserved task exception", line.Message);
        Assert.Same(fault, line.Error);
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
    public void A_line_inside_a_scope_carries_that_flow_session()
    {
        var captured = new CapturingLoggerFactory();
        using (ForgeLog.Use(captured))
        using (ForgeLog.Scope("s1"))
        {
            ForgeLog.Info("turn", "turn started");
        }

        var line = Assert.Single(captured.Lines);
        Assert.Equal("turn", line.Category);
        Assert.Equal("turn started", line.Message);
        Assert.Equal("s1", line.Session);
    }

    [Fact]
    public void A_line_after_the_scope_ends_carries_no_session()
    {
        var captured = new CapturingLoggerFactory();
        using (ForgeLog.Use(captured))
        {
            using (ForgeLog.Scope("s1"))
            {
                ForgeLog.Info("turn", "inside");
            }

            ForgeLog.Info("turn", "after the scope ended");
        }

        Assert.Equal("s1", captured.Lines[0].Session);
        Assert.Null(captured.Lines[1].Session);
    }

    [Fact]
    public void A_nested_scope_hides_the_outer_session_until_it_ends()
    {
        var captured = new CapturingLoggerFactory();
        using (ForgeLog.Use(captured))
        {
            using (ForgeLog.Scope("outer"))
            {
                ForgeLog.Info("turn", "outer only");
                using (ForgeLog.Scope("inner"))
                {
                    ForgeLog.Info("turn", "innermost wins");
                }

                ForgeLog.Info("turn", "outer again");
            }
        }

        // The documented rule is innermost wins: the inner scope hides the outer while it is open, and the outer is back
        // the moment it is disposed — falling back, not falling to none.
        Assert.Equal("outer", captured.Lines[0].Session);
        Assert.Equal("inner", captured.Lines[1].Session);
        Assert.Equal("outer", captured.Lines[2].Session);
    }

    [Fact]
    public async Task A_scope_survives_an_await_and_does_not_leak_into_a_later_flow()
    {
        var captured = new CapturingLoggerFactory();
        using (ForgeLog.Use(captured))
        {
            using (ForgeLog.Scope("s1"))
            {
                await Task.Run(() => ForgeLog.Info("turn", "from a worker thread"), TestContext.Current.CancellationToken).ConfigureAwait(true);
                ForgeLog.Info("turn", "after the await, same flow");
            }

            // A later flow on a reused pool thread is an unrelated turn: it must start with no session, not inherit the
            // one a finished turn left behind on that thread.
            await Task.Run(() => ForgeLog.Info("turn", "an unrelated turn"), TestContext.Current.CancellationToken).ConfigureAwait(true);
        }

        Assert.Equal("s1", captured.Lines[0].Session);
        Assert.Equal("s1", captured.Lines[1].Session);
        Assert.Null(captured.Lines[2].Session);
    }

    [Fact]
    public void A_line_without_a_scope_is_unchanged_and_a_scoped_line_names_its_session()
    {
        var directory = Path.Combine(Path.GetTempPath(), "forge-log-" + Guid.NewGuid().ToString("n"));
        try
        {
            using (ForgeLogStart.Start("test", directory))
            {
                ForgeLog.Warn("renderer", "no scope carries no column");
                using (ForgeLog.Scope("s1"))
                {
                    ForgeLog.Warn("renderer", "a scoped line names its session");

                    // Nesting is decided by the writer's own scope walk, so the innermost value has to win here and the
                    // outer one has to come back - the fake logger in this file cannot prove that.
                    using (ForgeLog.Scope("s2"))
                    {
                        ForgeLog.Warn("renderer", "an inner scope wins");
                    }

                    ForgeLog.Warn("renderer", "the outer scope is back");
                }
            }

            var file = Assert.Single(Directory.GetFiles(Path.Combine(directory, "logs"), "forge-test-*.log"));
            var lines = File.ReadAllLines(file).Where(static line => !line.Contains("role=test", StringComparison.Ordinal)).ToArray();

            // Byte for byte the header the writer always wrote: local-longdate, WRN, the category, the message — no extra
            // column, no placeholder, not even another space. The scoped line alone carries session=s1 between the level
            // and the category.
            Assert.Matches(@"^\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\.\d{3} WRN renderer no scope carries no column$", lines[0]);
            Assert.Matches(@"^\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\.\d{3} WRN session=s1 renderer a scoped line names its session$", lines[1]);
            Assert.Matches(@"^\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\.\d{3} WRN session=s2 renderer an inner scope wins$", lines[2]);
            Assert.Matches(@"^\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\.\d{3} WRN session=s1 renderer the outer scope is back$", lines[3]);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void Deferred_start_creates_no_file_until_logging_is_used_and_then_writes_the_banner_first()
    {
        var directory = Path.Combine(Path.GetTempPath(), "forge-log-" + Guid.NewGuid().ToString("n"));
        try
        {
            using (ForgeLogStart.StartDeferred("worker", directory))
            {
            }

            var logs = Path.Combine(directory, "logs");
            Assert.False(Directory.Exists(logs), "a worker that logged nothing must not create a log directory or file");

            using (ForgeLogStart.StartDeferred("worker", directory))
            {
                ForgeLog.Error("worker.run", "the first line created the sink", new InvalidOperationException("boom"));
            }

            var file = Assert.Single(Directory.GetFiles(logs, "forge-worker-*.log"));
            var lines = File.ReadAllLines(file);
            var bannerIndex = Array.FindIndex(lines, static line => line.Contains("role=worker", StringComparison.Ordinal));
            var errorIndex = Array.FindIndex(lines, static line => line.Contains("the first line created the sink", StringComparison.Ordinal));
            Assert.Equal(0, bannerIndex);
            Assert.True(errorIndex > bannerIndex, "the banner must precede the first log line");
            Assert.Single(Array.FindAll(lines, static line => line.Contains("role=worker", StringComparison.Ordinal)));
            Assert.Contains(lines, static line => line.Contains("InvalidOperationException: boom", StringComparison.Ordinal));
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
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

    [Fact]
    public void IsEnabled_treats_a_broken_logging_factory_as_disabled()
    {
        using (ForgeLog.Use(new ThrowingLoggerFactory()))
        {
            Assert.False(ForgeLog.IsEnabled(LogLevel.Debug, "cache"));
        }
    }

    /// <summary>
    /// Records what reached it, so a test can assert on the category, level, text, exception and session separately. The
    /// session is the scope <see cref="ForgeLog.Scope"/> pushed on the flow that wrote the line, so the capture mirrors the
    /// AsyncLocal semantics the real writer snapshots: pushed scopes flow across awaits and never leak to a later flow.
    /// </summary>
    private sealed class CapturingLoggerFactory : ILoggerFactory
    {
        public List<(string Category, LogLevel Level, string Message, Exception? Error, string? Session)> Lines { get; } = [];

        private readonly AsyncLocal<Scope?> current = new();

        public ILogger CreateLogger(string categoryName) => new CapturingLogger(this, categoryName);

        public void AddProvider(ILoggerProvider provider)
        {
        }

        public void Dispose()
        {
        }

        /// <summary>The innermost session the flow holds, or null when it holds none.</summary>
        public string? SessionOfCurrentFlow()
        {
            for (var scope = current.Value; scope is not null; scope = scope.Parent)
            {
                if (scope.State is KeyValuePair<string, object?> { Key: ForgeLog.SessionScopeKey, Value: string session })
                {
                    return session;
                }
            }

            return null;
        }

        private sealed class Scope : IDisposable
        {
            private readonly CapturingLoggerFactory owner;

            public Scope(CapturingLoggerFactory owner, object? state, Scope? parent)
            {
                this.owner = owner;
                State = state;
                Parent = parent;
            }

            public object? State { get; }

            public Scope? Parent { get; }

            public void Dispose()
            {
                // The handle belongs to the flow that pushed it, like the writer's own scope; tests dispose it there.
                owner.current.Value = Parent;
            }
        }

        public IDisposable? Begin<TState>(TState state)
        {
            var parent = current.Value;
            current.Value = new Scope(this, state, parent);
            return current.Value;
        }
    }

    private sealed class ThrowingLoggerFactory : ILoggerFactory
    {
        public ILogger CreateLogger(string categoryName) => new ThrowingLogger();

        public void AddProvider(ILoggerProvider provider)
        {
        }

        public void Dispose()
        {
        }

        private sealed class ThrowingLogger : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => throw new InvalidOperationException("the logger is broken");

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter) =>
                throw new InvalidOperationException("the logger is broken");
        }
    }

    private sealed class CapturingLogger(CapturingLoggerFactory owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => owner.Begin(state);

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (owner.Lines)
            {
                owner.Lines.Add((category, logLevel, formatter(state, exception), exception, owner.SessionOfCurrentFlow()));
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
