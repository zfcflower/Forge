using System.Text.Json;
using Forge.Abstractions;
using Forge.Core.Agents;
using Forge.Core.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The session_read wire shape matches OpenCode's read formatter: conversation text is returned whole, while a shell
/// message shows its command alone unless full is true, and message kinds keep their own type words.
/// </summary>
public sealed class SessionReadFormattingTests : IDisposable
{
    private readonly string directory = TempDirectories.Create("forge-session-read-format-");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        TempDirectories.Delete(directory);
    }

    [Fact]
    public async Task Read_keeps_message_text_whole_and_hides_shell_output_unless_full()
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var session = await store.CreateSessionAsync(directory, "format", TestContext.Current.CancellationToken);
        var longUser = "user-" + new string('u', 500);
        var longAnswer = "answer-" + new string('a', 500);
        await store.AppendAsync(session.Id, ChatMessage.User(longUser), null, CancellationToken.None);
        await store.AppendAsync(session.Id, ChatMessage.Assistant(longAnswer), null, CancellationToken.None);
        await store.AppendAsync(session.Id, ChatMessage.Shell("echo hi", "shell output body"), null, CancellationToken.None);
        await store.AppendAsync(session.Id, ChatMessage.Synthetic("automation notice", source: SyntheticSources.Automation), null, CancellationToken.None);
        var read = new SessionReadTool(store);

        var brief = await ReadAsync(read, session.Id, full: false);
        var briefMessages = brief.RootElement.GetProperty("messages").EnumerateArray().ToArray();
        Assert.Equal(
            ["user", "assistant", "shell", "synthetic"],
            briefMessages.Select(static message => message.GetProperty("type").GetString()));
        Assert.Equal(longUser, briefMessages[0].GetProperty("text").GetString());
        Assert.Equal(longAnswer, briefMessages[1].GetProperty("text").GetString());
        Assert.Equal("$ echo hi", briefMessages[2].GetProperty("text").GetString());
        Assert.Equal("automation notice", briefMessages[3].GetProperty("text").GetString());

        var full = await ReadAsync(read, session.Id, full: true);
        var fullShell = Assert.Single(
            full.RootElement.GetProperty("messages").EnumerateArray(),
            static message => message.GetProperty("type").GetString() == "shell");
        Assert.Equal("$ echo hi\nshell output body", fullShell.GetProperty("text").GetString());
    }

    private static async Task<JsonDocument> ReadAsync(SessionReadTool tool, string sessionId, bool full)
    {
        var result = await tool.InvokeAsync(
            new ToolCall("r1", SessionReadTool.Name, JsonSerializer.Serialize(new { sessionID = sessionId, full })),
            new ToolContext(sessionId, "."),
            CancellationToken.None);
        Assert.False(result.IsError, result.Content);
        return JsonDocument.Parse(result.Content);
    }
}
