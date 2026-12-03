using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Forge.Abstractions;
using Forge.App.Agents;
using Forge.App.Approval;
using Forge.App.Composition;
using Forge.App.Preferences;
using Forge.App.Providers;
using Forge.Core.Storage;
using Forge.Eval;
using Forge.IO.Tools;

// Headless evaluation of the tool surface (reports/codemode-plan.md, item 1): each task runs as one real root turn of a
// fresh session on a shared clone of this repository's HEAD, once with full Code Mode (the extension host connected, the
// work tools reached through run_code) and once with every tool direct (no host). What it measures is what the plan's
// gate needs: success, model requests, tokens, cost and wall time.
//
//   dotnet run --project tools/Forge.Eval -c Release -- [--provider opencode-go] [--model deepseek-v4.1-flash]
//       [--thinking high] [--modes full,direct] [--reps 3] [--tasks T1,T2] [--timeout-minutes 20]
var options = EvalOptions.Parse(args);
var repository = FindRepository();
var stamp = DateTimeOffset.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
var output = Path.Combine(repository, "artifacts", "eval", stamp);
Directory.CreateDirectory(output);

// The user's own provider configuration and secrets are read where the app keeps them; everything the runs write (sessions,
// artifacts, the extension host's data) goes to a scratch root instead, so the user's forge.db never sees an evaluation.
var userPaths = AppPaths.Create();
var scratch = Directory.CreateTempSubdirectory("forge-eval-").FullName;
Environment.SetEnvironmentVariable(AppPaths.DataVariable, scratch);
var evalPaths = AppPaths.Create();
using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
var providers = new ProviderServices(userPaths.SettingsPath, userPaths.UserDataDirectory, http);
var model = new ModelSettings(options.Model, options.Thinking, ProviderId: options.Provider);
if (providers.Catalog.Find(options.Provider) is null)
{
    Console.Error.WriteLine($"Provider '{options.Provider}' is not configured in {userPaths.SettingsPath}.");
    return 2;
}

var pricing = providers.Catalog.MetadataFor(options.Model, options.Provider).Pricing;
var router = new SessionToolCallRouter();
ExtensionHostSupervisor? supervisor = null;
if (options.Modes.Contains("full"))
{
    var layout = JitHostLayout.Locate(out var problem)
        ?? throw new InvalidOperationException("No extension host: " + problem.Resolve());
    supervisor = ExtensionHostSupervisor.Create(layout, evalPaths, router);
    supervisor.Start();
    var started = Stopwatch.StartNew();
    while (supervisor.Client.Status != Forge.HostClient.HostStatus.Running)
    {
        if (started.Elapsed > TimeSpan.FromMinutes(2))
        {
            throw new InvalidOperationException($"The extension host did not start: {supervisor.Client.Status}.");
        }

        await Task.Delay(250);
    }
}

var results = new List<RunResult>();
var tasks = EvalTasks.All.Where(task => options.Tasks.Count == 0 || options.Tasks.Contains(task.Id)).ToList();
await using var jsonl = new StreamWriter(Path.Combine(output, "runs.jsonl"));
var writeGate = new SemaphoreSlim(1, 1);

// Rep-major with the modes interleaved, so a drift in the provider over the hours lands on both modes alike.
var work = (from rep in Enumerable.Range(1, options.Reps) from task in tasks from mode in options.Modes select (task, mode, rep)).ToList();
await Parallel.ForEachAsync(work, new ParallelOptions { MaxDegreeOfParallelism = options.Parallel }, async (item, _) =>
{
    var result = await RunOneAsync(item.task, item.mode, item.rep);
    await writeGate.WaitAsync(_);
    try
    {
        results.Add(result);
        await jsonl.WriteLineAsync(JsonSerializer.Serialize(result, EvalJson.Default.RunResult));
        await jsonl.FlushAsync(_);
        Console.WriteLine(
            $"{result.Task} {result.Mode,-6} #{result.Rep} {(result.Ok ? "ok  " : "FAIL")} {result.Seconds,6:F0}s req={result.Requests,3} " +
            $"in={result.InputTokens,8} out={result.OutputTokens,6} tools={result.ToolCalls,3} inner={result.InnerCalls,3} {result.Detail}");
    }
    finally
    {
        writeGate.Release();
    }
});

var summary = Report.Build(results, options, pricing);
await File.WriteAllTextAsync(Path.Combine(output, "summary.md"), summary);
Console.WriteLine();
Console.WriteLine(summary);
Console.WriteLine($"Written to {output}");
if (supervisor is not null)
{
    await supervisor.DisposeAsync();
}

try
{
    Directory.Delete(scratch, recursive: true);
}
catch (IOException)
{
}

return 0;

async Task<RunResult> RunOneAsync(EvalTask task, string mode, int rep)
{
    var workspace = Path.Combine(scratch, "ws", $"{task.Id}-{mode}-{rep}");
    var data = Path.Combine(scratch, "data", $"{task.Id}-{mode}-{rep}");
    Directory.CreateDirectory(data);
    var (cloned, cloneOutput) = await Shell.RunAsync(
        "git", ["clone", "--quiet", "--shared", "--no-tags", repository, workspace], repository, TimeSpan.FromMinutes(5));
    if (cloned != 0)
    {
        return RunResult.Failed(task, mode, rep, "clone failed: " + cloneOutput);
    }

    var store = new SqliteSessionStore(data);
    var counting = new CountingProviders(providers);
    var services = new AgentRuntimeServices(
        counting.Create,
        mode == "full" ? supervisor?.Client : null,
        store,
        store,
        new SqliteTodoStore(data),
        model)
    {
        FileTools = new FileTools(() => ToolPreferences.From(new AppPreferences())).All,
        Artifacts = new FileArtifactStore(Path.Combine(data, "artifacts"), store.ConnectionString),
        ToolRouter = router,
        ToolPermissionMode = () => ToolPermissionMode.Workspace,
        DisabledTools = () => ["ask_user", "spawn_agent"],
        OrchestrationEnabled = () => false,
        PlanApprovalRequired = () => false,
        StepReviewRequired = () => false,
        ReviewToolEnabled = () => false,
        CodeMode = () => CodeModeSettings.Default,
        WorkingTreeChanges = new Forge.App.Git.GitWorkingTreeChanges(new Forge.Workspace.GitCli()),
    };
    var session = await store.CreateSessionAsync(workspace, task.Id, CancellationToken.None);
    var answer = new StringBuilder();
    var log = new StringBuilder();
    int toolCalls = 0, scripts = 0, innerCalls = 0;
    string? failure = null;
    var clock = Stopwatch.StartNew();
    using (var runtime = new SessionRuntime(services, session))
    using (var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(options.TimeoutMinutes)))
    {
        try
        {
            await runtime.RunTurnAsync(
                task.Prompt,
                value =>
                {
                    if (!string.Equals(value.AgentId, "root", StringComparison.Ordinal))
                    {
                        return;
                    }

                    switch (value)
                    {
                        case AgentTextDelta delta:
                            lock (answer)
                            {
                                answer.Append(delta.Text);
                            }

                            break;
                        case AgentToolFinished finished:
                            lock (log)
                            {
                                log.Append(CultureInfo.InvariantCulture, $"[{clock.Elapsed.TotalSeconds:F0}s] {finished.Call.Name} {Clip(finished.Call.ArgumentsJson, 600)}\n  -> {(finished.Result.IsError ? "ERROR " : string.Empty)}{Clip(finished.Result.Content, 600)}\n");
                            }

                            break;
                        case AgentInnerToolFinished inner:
                            Interlocked.Increment(ref innerCalls);
                            lock (log)
                            {
                                log.Append(CultureInfo.InvariantCulture, $"    inner {inner.Inner.Name} {inner.Inner.Outcome} {Clip(inner.Inner.ArgumentsJson, 300)}\n");
                            }

                            break;
                        case AgentToolStarted started:
                            Interlocked.Increment(ref toolCalls);
                            if (started.Call.Name == "run_code")
                            {
                                Interlocked.Increment(ref scripts);
                            }

                            break;
                        case AgentFailed failed:
                            failure = failed.Error;
                            break;
                    }
                },
                deadline.Token);
        }
        catch (OperationCanceledException)
        {
            failure = $"timed out after {options.TimeoutMinutes} min";
        }
        catch (Exception exception)
        {
            failure = exception.GetType().Name + ": " + exception.Message;
        }
    }

    clock.Stop();
    string transcript;
    lock (log)
    {
        transcript = log.Append("\n=== answer ===\n").Append(answer).ToString();
    }

    await File.WriteAllTextAsync(Path.Combine(output, $"{task.Id}-{mode}-{rep}.log"), transcript);

    var (ok, detail) = failure is null
        ? await task.Check(workspace, answer.ToString())
        : (false, failure);
    store.Dispose();
    TryDelete(workspace);
    return new RunResult(
        task.Id, task.Category, mode, rep, ok, detail, clock.Elapsed.TotalSeconds, counting.Requests,
        counting.Usage.InputTokens, counting.Usage.OutputTokens, counting.Usage.CacheReadTokens, counting.Usage.CacheWriteTokens,
        toolCalls, scripts, innerCalls, counting.FirstToolDefinitionChars, answer.Length);
}

static string Clip(string text, int max) =>
    (text.Length <= max ? text : text[..max] + $"… (+{text.Length - max})").Replace("\n", "\n     ", StringComparison.Ordinal);

static void TryDelete(string directory)
{
    try
    {
        foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
        {
            File.SetAttributes(file, FileAttributes.Normal);
        }

        Directory.Delete(directory, recursive: true);
    }
    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
    {
    }
}

static string FindRepository()
{
    for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
    {
        if (File.Exists(Path.Combine(directory.FullName, "Forge.slnx")))
        {
            return directory.FullName;
        }
    }

    throw new InvalidOperationException("Run from inside the Forge repository: no Forge.slnx above " + AppContext.BaseDirectory);
}

namespace Forge.Eval
{
    internal sealed record EvalOptions(
        string Provider, string Model, ThinkingEffort Thinking, IReadOnlyList<string> Modes, int Reps, IReadOnlySet<string> Tasks,
        int TimeoutMinutes, int Parallel)
    {
        public static EvalOptions Parse(string[] args)
        {
            string Value(string name, string fallback)
            {
                var index = Array.IndexOf(args, name);
                return index >= 0 && index + 1 < args.Length ? args[index + 1] : fallback;
            }

            return new EvalOptions(
                Value("--provider", "opencode-go"),
                Value("--model", "deepseek-v4.1-flash"),
                Enum.Parse<ThinkingEffort>(Value("--thinking", "High"), ignoreCase: true),
                Value("--modes", "full,direct").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
                int.Parse(Value("--reps", "3"), CultureInfo.InvariantCulture),
                new HashSet<string>(
                    Value("--tasks", "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
                    StringComparer.OrdinalIgnoreCase),
                int.Parse(Value("--timeout-minutes", "20"), CultureInfo.InvariantCulture),
                int.Parse(Value("--parallel", "3"), CultureInfo.InvariantCulture));
        }
    }

    internal sealed record RunResult(
        string Task, string Category, string Mode, int Rep, bool Ok, string Detail, double Seconds, int Requests,
        long InputTokens, long OutputTokens, long CacheReadTokens, long CacheWriteTokens, int ToolCalls, int Scripts,
        int InnerCalls, int ToolDefinitionChars, int AnswerChars)
    {
        public static RunResult Failed(EvalTask task, string mode, int rep, string detail) =>
            new(task.Id, task.Category, mode, rep, false, detail, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);
    }

    [System.Text.Json.Serialization.JsonSerializable(typeof(RunResult))]
    internal sealed partial class EvalJson : System.Text.Json.Serialization.JsonSerializerContext;

    /// <summary>Wraps every provider a session creates and counts what the model was asked and what it spent.</summary>
    internal sealed class CountingProviders(ProviderServices providers)
    {
        private readonly Lock gate = new();
        private TokenUsage usage = TokenUsage.Empty;
        private int requests;

        public int Requests => Volatile.Read(ref requests);

        public TokenUsage Usage
        {
            get
            {
                lock (gate)
                {
                    return usage;
                }
            }
        }

        /// <summary>The characters of the tool definitions the first request carried: the per-request cost of the surface.</summary>
        public int FirstToolDefinitionChars { get; private set; }

        public IChatProvider Create(ModelSettings settings) => new Counting(this, providers.CreateProvider(settings));

        private sealed class Counting(CountingProviders owner, IChatProvider inner) : IChatProvider
        {
            public string Id => inner.Id;

            public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
                ChatRequest request, [EnumeratorCancellation] CancellationToken ct)
            {
                if (Interlocked.Increment(ref owner.requests) == 1)
                {
                    owner.FirstToolDefinitionChars = request.Tools.Sum(tool => tool.Name.Length + tool.Description.Length + tool.InputSchemaJson.Length);
                }

                await foreach (var item in inner.StreamAsync(request, ct))
                {
                    if (item is MessageCompleted completed)
                    {
                        lock (owner.gate)
                        {
                            owner.usage += completed.Usage;
                        }
                    }

                    yield return item;
                }
            }
        }
    }
}
