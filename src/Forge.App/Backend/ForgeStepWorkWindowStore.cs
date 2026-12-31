using System.Text.Json;
using Forge.Logging;

namespace Forge.App.Backend;

/// <summary>One open step work window: the uncommitted paths (and HEAD) the worktree had when the step started.</summary>
internal sealed record StepWorkWindow(IReadOnlyList<string> Paths, string? Head, bool Shared);

/// <summary>One session's persisted work-window sidecar, tied to the worktree it was captured in.</summary>
internal sealed record StepWorkWindowFile(string SessionId, string WorktreePath, IReadOnlyDictionary<string, StepWorkWindow> Items);

/// <summary>
/// Persists per-session step work windows under the app data directory, one JSON sidecar per session. The file carries
/// the worktree path so sessions sharing a worktree can see each other's open windows and mark them shared; a session
/// with no open window leaves no file behind.
/// </summary>
internal sealed class ForgeStepWorkWindowStore
{
    private const string FileSuffix = ".json";
    private readonly string _directory;

    public ForgeStepWorkWindowStore(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        _directory = directory;
    }

    public string SessionPath(string sessionId) => Path.Combine(_directory, sessionId + FileSuffix);

    public StepWorkWindowFile Read(string sessionId, string fallbackWorktree)
    {
        var path = SessionPath(sessionId);
        if (!File.Exists(path))
        {
            return new StepWorkWindowFile(sessionId, fallbackWorktree, Empty());
        }

        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            var root = document.RootElement;
            var worktree = root.TryGetProperty("worktree", out var worktreeElement)
                           && worktreeElement.ValueKind == JsonValueKind.String
                ? worktreeElement.GetString() ?? fallbackWorktree
                : fallbackWorktree;
            var items = new Dictionary<string, StepWorkWindow>(StringComparer.Ordinal);
            if (root.TryGetProperty("items", out var itemsElement) && itemsElement.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in itemsElement.EnumerateObject())
                {
                    if (property.Value.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    var paths = new List<string>();
                    if (property.Value.TryGetProperty("paths", out var pathsElement)
                        && pathsElement.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in pathsElement.EnumerateArray())
                        {
                            if (item.ValueKind == JsonValueKind.String)
                            {
                                var value = item.GetString();
                                if (!string.IsNullOrWhiteSpace(value))
                                {
                                    paths.Add(value);
                                }
                            }
                        }
                    }

                    string? head = null;
                    if (property.Value.TryGetProperty("head", out var headElement)
                        && headElement.ValueKind == JsonValueKind.String)
                    {
                        var value = headElement.GetString();
                        if (!string.IsNullOrWhiteSpace(value))
                        {
                            head = value;
                        }
                    }

                    var shared = property.Value.TryGetProperty("shared", out var sharedElement)
                                 && sharedElement.ValueKind is JsonValueKind.True;
                    items[property.Name] = new StepWorkWindow(paths, head, shared);
                }
            }

            return new StepWorkWindowFile(sessionId, worktree, items);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            ForgeLog.Warn("step-window", $"could not read the step work windows of '{sessionId}': {exception.Message}");
            return new StepWorkWindowFile(sessionId, fallbackWorktree, Empty());
        }
    }

    public IReadOnlyList<StepWorkWindowFile> ReadAll()
    {
        if (!Directory.Exists(_directory))
        {
            return [];
        }

        var files = new List<StepWorkWindowFile>();
        string[] paths;
        try
        {
            paths = Directory.GetFiles(_directory, "*" + FileSuffix);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            ForgeLog.Warn("step-window", $"could not list the step work windows in '{_directory}': {exception.Message}");
            return files;
        }

        Array.Sort(paths, StringComparer.Ordinal);
        foreach (var path in paths)
        {
            var sessionId = Path.GetFileName(path)[..^FileSuffix.Length];
            if (sessionId.Length == 0)
            {
                continue;
            }

            files.Add(Read(sessionId, string.Empty));
        }

        return files;
    }

    public void Write(string sessionId, string worktreePath, IReadOnlyDictionary<string, StepWorkWindow> items)
    {
        var path = SessionPath(sessionId);
        if (items.Count == 0)
        {
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                ForgeLog.Warn("step-window", $"could not remove the empty step work windows of '{sessionId}': {exception.Message}");
            }

            return;
        }

        var temporary = path + "." + Guid.NewGuid().ToString("n") + ".tmp";
        try
        {
            Directory.CreateDirectory(_directory);
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new Utf8JsonWriter(stream))
            {
                writer.WriteStartObject();
                writer.WriteNumber("version", 1);
                writer.WriteString("worktree", worktreePath);
                writer.WriteStartObject("items");
                foreach (var (id, window) in items)
                {
                    writer.WriteStartObject(id);
                    writer.WriteStartArray("paths");
                    foreach (var value in window.Paths)
                    {
                        writer.WriteStringValue(value);
                    }

                    writer.WriteEndArray();
                    if (window.Head is { Length: > 0 } head)
                    {
                        writer.WriteString("head", head);
                    }
                    else
                    {
                        writer.WriteNull("head");
                    }

                    if (window.Shared)
                    {
                        writer.WriteBoolean("shared", true);
                    }

                    writer.WriteEndObject();
                }

                writer.WriteEndObject();
                writer.WriteEndObject();
            }

            File.Move(temporary, path, overwrite: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            ForgeLog.Warn("step-window", $"could not write the step work windows of '{sessionId}': {exception.Message}");
            try
            {
                if (File.Exists(temporary))
                {
                    File.Delete(temporary);
                }
            }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException)
            {
                ForgeLog.Warn("step-window", $"could not remove the temporary work-window file '{temporary}': {cleanup.Message}");
            }
        }
    }

    public void RemoveSession(string sessionId)
    {
        var path = SessionPath(sessionId);
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            ForgeLog.Warn("step-window", $"could not remove the step work windows of '{sessionId}': {exception.Message}");
        }
    }

    private static Dictionary<string, StepWorkWindow> Empty() => new(StringComparer.Ordinal);
}
