using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Forge.App.Prerequisites;
using Forge.App.Services;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The catalog and the extraction guards behind L1: which entries count as installable, how the remote manifest overrides the
/// snapshot, and that an archive cannot write outside the directory it is extracted into. Downloads themselves are covered by
/// the update tests' loopback HTTP pattern; these rules are pure and stay cheap.
/// </summary>
public sealed class DependencyCatalogTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("forge-deps-").FullName;

    public void Dispose() => Directory.Delete(root, recursive: true);

    [Fact]
    public void A_schema_one_catalog_reads_runtimes_and_tools()
    {
        var catalog = DependencyCatalog.Parse(Doc(
            runtimes: "\"win-x64\":" + Entry("11.0.1", "https://example.test/dotnet.zip", Hash('a'), 1024),
            tools: "\"git:win-x64\":" + Entry("2.56.1", "https://example.test/git.zip", Hash('b'), 0, Hash('c'))));

        Assert.NotNull(catalog);
        Assert.Equal("11.0.1", catalog!.Runtime("win-x64")!.Version);
        Assert.Equal(1024, catalog.Runtime("win-x64")!.SizeBytes);
        Assert.Equal("2.56.1", catalog.Tool("git", "win-x64")!.Version);
        Assert.Single(catalog.Tool("git", "win-x64")!.Extra);
    }

    [Fact]
    public void A_malformed_document_or_entry_is_rejected()
    {
        Assert.Null(DependencyCatalog.Parse("not json"));
        Assert.Null(DependencyCatalog.Parse("{\"schema\":2,\"runtimes\":{}}"));
        Assert.Null(DependencyCatalog.Parse(new string('x', 1024 * 1024 + 1)));

        var catalog = DependencyCatalog.Parse(Doc(runtimes:
            "\"bad-sha\":" + Entry("1.0", "https://example.test/a.zip", "abc") + "," +
            "\"relative\":" + Entry("1.0", "/a.zip", Hash('b')) + "," +
            "\"good\":" + Entry("1.0", "https://example.test/b.zip", Hash('b'))));

        Assert.NotNull(catalog);
        Assert.Null(catalog!.Runtime("bad-sha"));
        Assert.Null(catalog.Runtime("relative"));
        Assert.NotNull(catalog.Runtime("good"));
    }

    [Fact]
    public void The_remote_catalog_overrides_the_snapshot_entry_by_entry()
    {
        var snapshot = DependencyCatalog.Parse(Doc(runtimes: "\"win-x64\":" + Entry("11.0.0", "https://example.test/a.zip", Hash('a'))))!;
        var remote = DependencyCatalog.Parse(Doc(runtimes: "\"win-x64\":" + Entry("11.0.5", "https://example.test/b.zip", Hash('b'))))!;

        Assert.Equal("11.0.5", snapshot.Over(remote).Runtime("win-x64")!.Version);
        Assert.Equal("11.0.0", snapshot.Runtime("win-x64")!.Version);
    }

    /// <summary>
    /// The dependency catalog compiled into this build must be a schema-1 catalog. <see cref="DependencySource.Snapshot"/> logs a
    /// warning and degrades to an empty catalog when it is missing or unparsable, so no assertion on its result can see the
    /// defect - this reads the embedded bytes and runs the same parser, which is the only place a broken build input fails.
    /// </summary>
    [Fact]
    public void The_snapshot_shipped_in_the_app_parses_as_a_catalog()
    {
        var assembly = typeof(DependencySource).Assembly;
        var name = Assert.Single(
            assembly.GetManifestResourceNames(),
            static resource => resource.EndsWith("deps.snapshot.json", StringComparison.Ordinal));
        var resource = assembly.GetManifestResourceStream(name);
        Assert.NotNull(resource);
        using var reader = new StreamReader(resource, Encoding.UTF8);

        // Parse enforces the file's shape: an invalid JSON document, a missing schema, or any version but 1 comes back null.
        Assert.NotNull(DependencyCatalog.Parse(reader.ReadToEnd()));
    }

    [Fact]
    public void A_zip_entry_that_escapes_the_target_directory_is_rejected()
    {
        var archive = Path.Combine(root, "evil.zip");
        using (var zip = ZipFile.Open(archive, ZipArchiveMode.Create))
        {
            var entry = zip.CreateEntry("../escaped.txt");
            using var writer = new StreamWriter(entry.Open());
            writer.Write("x");
        }

        var target = Path.Combine(root, "tree");
        Assert.Throws<InvalidDataException>(() => UpdatePackages.Extract(archive, target));
        Assert.False(File.Exists(Path.Combine(root, "escaped.txt")));
    }

    [Fact]
    public async Task A_runtime_payload_installs_verified_lists_and_removes_whole()
    {
        // Directory entries ("host/fxr/") are what real runtime and MinGit archives carry; they once failed extraction.
        var payload = Zip(
            ("host/", null),
            ("host/fxr/", null),
            ("host/fxr/11.0.1/", null),
            ("shared/Microsoft.NETCore.App/11.0.1/System.Runtime.dll", "runtime"),
            (OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet", "muxer"));
        var installer = new DependencyInstaller(new HttpClient(new StubHandler(payload)), root);

        var directory = await installer.InstallAsync(DependencyKind.DotNetRuntime, EntryFor("11.0.1", payload), progress: null, CancellationToken.None);

        Assert.Equal(Path.Combine(root, "deps", "dotnet", "11.0.1"), directory);
        Assert.True(DependencyInstaller.IsUsable(DependencyKind.DotNetRuntime, directory));
        var installed = Assert.Single(installer.List());
        Assert.Equal(("11.0.1", "runtime".Length + "muxer".Length), (installed.Version, installed.Bytes));

        Assert.Equal(installed.Bytes, installer.Remove(DependencyKind.DotNetRuntime, "11.0.1"));
        Assert.False(Directory.Exists(directory));
        Assert.Empty(installer.List());
    }

    [Fact]
    public async Task A_manifest_version_that_names_a_parent_directory_is_refused_before_anything_is_touched()
    {
        var existing = Path.Combine(root, "deps", "dotnet", "11.0.1");
        Directory.CreateDirectory(existing);
        var payload = Zip(("dotnet", "muxer"));
        var installer = new DependencyInstaller(new HttpClient(new StubHandler(payload)), root);

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            installer.InstallAsync(DependencyKind.DotNetRuntime, EntryFor("..", payload), progress: null, CancellationToken.None));

        Assert.True(Directory.Exists(existing));
    }

    [Fact]
    public async Task A_remote_manifest_is_used_only_with_a_valid_signature()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var publicKey = key.ExportSubjectPublicKeyInfo();
        var manifest = System.Text.Encoding.UTF8.GetBytes(Doc("\"test-rid\":" + Entry("11.0.9", "https://example.test/r.zip", Hash('a'))));
        var signature = System.Text.Encoding.ASCII.GetBytes(Convert.ToBase64String(key.SignData(manifest, HashAlgorithmName.SHA256)));
        // Still a valid catalog, so only the signature can be what refuses it.
        var tampered = System.Text.Encoding.UTF8.GetBytes(Doc("\"test-rid\":" + Entry("11.0.8", "https://example.test/r.zip", Hash('a'))));

        var signed = await Load(new() { ["deps.json"] = manifest, ["deps.json.sig"] = signature });
        var forged = await Load(new() { ["deps.json"] = tampered, ["deps.json.sig"] = signature });
        var unsigned = await Load(new() { ["deps.json"] = manifest });

        Assert.Equal("11.0.9", signed.Runtime("test-rid")?.Version);
        Assert.Null(forged.Runtime("test-rid"));
        Assert.Null(unsigned.Runtime("test-rid"));

        Task<DependencyCatalog> Load(Dictionary<string, byte[]> files) => DependencySource.LoadAsync(
            new HttpClient(new FilesHandler(files)), "https://example.test/manifest/deps.json", publicKey, CancellationToken.None);
    }

    private static DependencyEntry EntryFor(string version, byte[] payload) =>
        new(version, "https://example.test/payload.zip", Convert.ToHexStringLower(SHA256.HashData(payload)), payload.Length, []);

    private static byte[] Zip(params (string Name, string? Text)[] entries)
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, text) in entries)
            {
                var entry = zip.CreateEntry(name);
                if (text is not null)
                {
                    using var writer = new StreamWriter(entry.Open());
                    writer.Write(text);
                }
            }
        }

        return buffer.ToArray();
    }

    /// <summary>Serves files by the last path segment of the request; anything else is a 404.</summary>
    private sealed class FilesHandler(Dictionary<string, byte[]> files) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(files.TryGetValue(Path.GetFileName(request.RequestUri!.AbsolutePath), out var body)
                ? new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new ByteArrayContent(body) }
                : new HttpResponseMessage(System.Net.HttpStatusCode.NotFound));
    }

    private sealed class StubHandler(byte[] body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new ByteArrayContent(body) });
    }

    private static string Hash(char c) => new(c, 64);

    private static string Doc(string runtimes, string tools = "") =>
        "{\"schema\":1,\"runtimes\":{" + runtimes + "},\"tools\":{" + tools + "}}";

    private static string Entry(string version, string url, string sha, long sizeBytes = 0, string? extraHash = null)
    {
        var text = "{\"version\":\"" + version + "\",\"url\":\"" + url + "\",\"sha256\":\"" + sha + "\"";
        if (sizeBytes > 0)
        {
            text += ",\"sizeBytes\":" + sizeBytes;
        }

        if (extraHash is not null)
        {
            text += ",\"extra\":[" + Entry(version, "https://example.test/gcm.zip", extraHash, 5) + "]";
        }

        return text + "}";
    }

    [Fact]
    public void A_runtime_tree_is_only_usable_with_the_muxer_host_and_shared_framework()
    {
        var tree = Path.Combine(root, "runtime");
        Directory.CreateDirectory(Path.Combine(tree, "host", "fxr", "11.0.1"));
        Directory.CreateDirectory(Path.Combine(tree, "shared", "Microsoft.NETCore.App", "11.0.1"));
        File.WriteAllText(Path.Combine(tree, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet"), "x");

        Assert.True(DependencyInstaller.IsUsable(DependencyKind.DotNetRuntime, tree));

        Directory.Delete(Path.Combine(tree, "shared"), recursive: true);
        Assert.False(DependencyInstaller.IsUsable(DependencyKind.DotNetRuntime, tree));
    }
}
