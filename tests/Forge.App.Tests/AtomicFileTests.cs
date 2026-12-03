using System.Text.Json.Serialization;
using Forge.IO;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The atomic file primitives (forge-io "Rules"): a replacement is all-or-nothing, a read-only destination keeps its
/// bytes and attributes, and a corrupt state file is an error rather than an empty state.
/// </summary>
public sealed partial class AtomicFileTests : IDisposable
{
    private readonly string dir = TempDirectories.Create("forge-atomic-file-");

    public void Dispose() => TempDirectories.Delete(dir);

    // forge-io/R1
    [Fact]
    public void A_read_only_destination_keeps_its_bytes_and_a_writable_one_is_replaced_whole()
    {
        var target = Path.Combine(dir, "settings.json");
        File.WriteAllText(target, "original");
        File.SetAttributes(target, FileAttributes.ReadOnly);

        Assert.Throws<UnauthorizedAccessException>(() => AtomicFile.WriteAllBytes(target, "replacement"u8, cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal("original", File.ReadAllText(target));
        Assert.True(File.GetAttributes(target).HasFlag(FileAttributes.ReadOnly));

        File.SetAttributes(target, FileAttributes.Normal);
        AtomicFile.WriteAllBytes(target, "replacement"u8, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("replacement", File.ReadAllText(target));
        Assert.Single(Directory.GetFiles(dir));
    }

    // forge-io/R2
    [Fact]
    public void A_corrupt_state_file_is_an_error_and_not_an_empty_state()
    {
        var path = Path.Combine(dir, "state.json");
        File.WriteAllText(path, """{"value": """);
        var store = new AtomicJsonStore<StateFile>(path, StateFileJsonContext.Default.StateFile);

        Assert.Throws<InvalidDataException>(() => store.Read(TestContext.Current.CancellationToken));
    }

    internal sealed partial record StateFile
    {
        public string Value { get; init; } = "";
    }

    [JsonSerializable(typeof(StateFile))]
    internal sealed partial class StateFileJsonContext : JsonSerializerContext;
}
