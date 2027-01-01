using System.Text;
using Forge.Abstractions;
using Forge.Core.Agents;
using Forge.Core.Providers;
using Forge.Core.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Forge.App.Tests;

public sealed class MediaExternalizationTests
{
    private static readonly byte[] PngHeader = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    [Fact]
    public async Task Persisted_image_is_externalized_and_materialized_for_the_request()
    {
        var directory = TempDirectories.Create("forge-media-externalize-");
        try
        {
            var ct = TestContext.Current.CancellationToken;
            Directory.CreateDirectory(directory);
            var base64 = Convert.ToBase64String(PngHeader);
            await using var store = new SqliteSessionStore(directory);
            var session = await store.CreateSessionAsync(directory, "externalized", ct);
            await store.AppendAsync(
                session.Id,
                new ChatMessage(MessageRole.User, [new TextBlock("look"), new ImageBlock("image/png", base64) { Name = "shot.png" }]),
                null,
                ct);

            await using (var connection = new SqliteConnection($"Data Source={store.DatabasePath}"))
            {
                await connection.OpenAsync(ct);
                await using var command = connection.CreateCommand();
                command.CommandText = "SELECT content_json FROM messages WHERE session_id = $id";
                command.Parameters.AddWithValue("$id", session.Id);
                var raw = Assert.IsType<string>(await command.ExecuteScalarAsync(ct));
                Assert.Contains("\"media_id\":", raw, StringComparison.Ordinal);
                Assert.DoesNotContain(base64, raw, StringComparison.Ordinal);
            }

            StoredMessage? stored = null;
            await foreach (var message in store.ReadAsync(session.Id, 1, null, ct))
            {
                stored = message;
            }

            Assert.NotNull(stored);
            var storedImage = Assert.IsType<ImageBlock>(stored.Message.Content[1]);
            Assert.Equal(string.Empty, storedImage.Data);
            var media = Assert.IsType<MediaRef>(storedImage.Media);
            Assert.Equal(PngHeader.LongLength, media.SizeBytes);
            Assert.Equal(PngHeader, await File.ReadAllBytesAsync(Path.Combine(directory, "media", media.Id), ct));

            var materialized = ProviderRequestShaper.MaterializeMedia([stored.Message], store, ct);
            var requestImage = Assert.IsType<ImageBlock>(Assert.Single(materialized).Content[1]);
            Assert.Equal(base64, requestImage.Data);
            Assert.Null(requestImage.Media);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TempDirectories.Delete(directory);
        }
    }

    [Fact]
    public async Task Purging_removes_media_only_after_the_last_referencing_session_is_gone()
    {
        var directory = TempDirectories.Create("forge-media-purge-");
        try
        {
            var ct = TestContext.Current.CancellationToken;
            Directory.CreateDirectory(directory);
            var base64 = Convert.ToBase64String(PngHeader);
            await using var store = new SqliteSessionStore(directory);
            var source = await store.CreateSessionAsync(directory, "source", ct);
            var fork = await store.CreateSessionAsync(directory, "fork", ct);
            await store.AppendAsync(
                source.Id,
                new ChatMessage(MessageRole.User, [new ImageBlock("image/png", base64)]),
                null,
                ct);
            Assert.True(await store.CopyHistoryBeforeAsync(source.Id, fork.Id, long.MaxValue, ct));
            var path = Path.Combine(directory, "media", Assert.IsType<MediaRef>(
                Assert.IsType<ImageBlock>(Assert.Single(Assert.Single(await ReadAllAsync(store, source.Id, ct)).Message.Content)).Media).Id);
            Assert.True(File.Exists(path));

            Assert.True(await store.SetStatusAsync(source.Id, SessionStatus.Archived, ct));
            Assert.Equal([source.Id], await store.PurgeAsync(source.Id, ct));
            Assert.True(File.Exists(path), "the fork still references the shared media blob");

            Assert.True(await store.SetStatusAsync(fork.Id, SessionStatus.Archived, ct));
            Assert.Equal([fork.Id], await store.PurgeAsync(fork.Id, ct));
            Assert.False(File.Exists(path), "the last referencing session purged the media blob");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TempDirectories.Delete(directory);
        }
    }

    [Fact]
    public async Task Reusing_a_shared_blob_protects_it_from_a_purge_until_the_new_message_commits()
    {
        var directory = TempDirectories.Create("forge-media-reuse-purge-");
        try
        {
            var ct = TestContext.Current.CancellationToken;
            Directory.CreateDirectory(directory);
            var base64 = Convert.ToBase64String(PngHeader);
            await using var store = new SqliteSessionStore(directory);
            var source = await store.CreateSessionAsync(directory, "source", ct);
            await store.AppendAsync(
                source.Id,
                new ChatMessage(MessageRole.User, [new ImageBlock("image/png", base64)]),
                null,
                ct);
            var stored = Assert.Single(await ReadAllAsync(store, source.Id, ct));
            var media = Assert.IsType<MediaRef>(Assert.IsType<ImageBlock>(Assert.Single(stored.Message.Content)).Media);
            var path = Path.Combine(directory, "media", media.Id);
            Assert.True(File.Exists(path));

            // Another session has resolved the same content-addressed blob but has not committed its message row yet.
            var reused = await store.StoreBase64Async(base64, ct);
            Assert.Equal(media, reused);
            Assert.True(await store.SetStatusAsync(source.Id, SessionStatus.Archived, ct));
            Assert.Equal([source.Id], await store.PurgeAsync(source.Id, ct));
            Assert.True(File.Exists(path), "a blob handed out for reuse must survive a concurrent purge");

            var target = await store.CreateSessionAsync(directory, "target", ct);
            await store.AppendAsync(
                target.Id,
                new ChatMessage(MessageRole.User, [new ImageBlock("image/png", string.Empty) { Media = reused }]),
                null,
                ct);
            var targetStored = Assert.Single(await ReadAllAsync(store, target.Id, ct));
            var targetImage = Assert.IsType<ImageBlock>(Assert.Single(targetStored.Message.Content));
            Assert.Equal(media, targetImage.Media);
            Assert.Equal(base64, store.ReadBase64(media, ct));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TempDirectories.Delete(directory);
        }
    }

    [Fact]
    public async Task Rewinding_removes_unreferenced_media_and_reopening_sweeps_orphans()
    {
        var directory = TempDirectories.Create("forge-media-sweep-");
        try
        {
            var ct = TestContext.Current.CancellationToken;
            Directory.CreateDirectory(directory);
            var base64 = Convert.ToBase64String(PngHeader);
            string path;
            await using (var store = new SqliteSessionStore(directory))
            {
                var session = await store.CreateSessionAsync(directory, "rewind", ct);
                await store.AppendAsync(
                    session.Id,
                    new ChatMessage(MessageRole.User, [new ImageBlock("image/png", base64)]),
                    null,
                    ct);
                var stored = Assert.Single(await ReadAllAsync(store, session.Id, ct));
                var media = Assert.IsType<MediaRef>(Assert.IsType<ImageBlock>(Assert.Single(stored.Message.Content)).Media);
                path = Path.Combine(directory, "media", media.Id);
                Assert.True(File.Exists(path));
                Assert.Null(store.ReadBase64(new MediaRef(media.Id, media.SizeBytes - 1), ct));
                Assert.True(await store.DeleteFromAsync(session.Id, 1, 0, ct));
                Assert.False(File.Exists(path), "rewinding the last referencing message removes its blob");
            }

            var mediaDirectory = Path.Combine(directory, "media");
            Directory.CreateDirectory(mediaDirectory);
            var orphan = Path.Combine(mediaDirectory, new string('a', 32));
            var temp = Path.Combine(mediaDirectory, "tmp-crashed");
            await File.WriteAllBytesAsync(orphan, PngHeader, ct);
            await File.WriteAllBytesAsync(temp, PngHeader, ct);
            await using (var reopened = new SqliteSessionStore(directory))
            {
                _ = await reopened.ListSessionsAsync(null, ct);
            }

            Assert.False(File.Exists(orphan));
            Assert.False(File.Exists(temp));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TempDirectories.Delete(directory);
        }
    }

    private static async Task<List<StoredMessage>> ReadAllAsync(SqliteSessionStore store, string sessionId, CancellationToken ct)
    {
        var messages = new List<StoredMessage>();
        await foreach (var message in store.ReadAsync(sessionId, 1, null, ct))
        {
            messages.Add(message);
        }

        return messages;
    }

    [Fact]
    public async Task Http_provider_materializes_external_media_only_for_the_wire_send()
    {
        var directory = TempDirectories.Create("forge-media-http-");
        try
        {
            var ct = TestContext.Current.CancellationToken;
            Directory.CreateDirectory(directory);
            var base64 = Convert.ToBase64String(PngHeader);
            await using var store = new SqliteSessionStore(directory);
            var session = await store.CreateSessionAsync(directory, "http media", ct);
            await store.AppendAsync(
                session.Id,
                new ChatMessage(MessageRole.User, [new ImageBlock("image/png", base64)]),
                null,
                ct);
            var stored = Assert.Single(await ReadAllAsync(store, session.Id, ct));
            var handler = new CapturingHandler();
            using var http = new HttpClient(handler);
            var provider = new OpenAiCompatibleProvider(
                new ProviderConfig("p-http", "openai-compatible", "https://gateway.example/v1", "k"),
                http);
            var request = new ChatRequest("sys", [], [stored.Message], new ModelSettings("deepseek-v4.1-flash"))
            {
                MediaStore = store,
            };

            await foreach (var _ in provider.StreamAsync(request, ct))
            {
            }

            var sent = Encoding.UTF8.GetString(handler.Sent);
            Assert.Contains("data:image/png;base64," + base64, sent, StringComparison.Ordinal);
            var external = Assert.IsType<ImageBlock>(Assert.Single(stored.Message.Content));
            Assert.Equal(string.Empty, external.Data);
            Assert.NotNull(external.Media);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TempDirectories.Delete(directory);
        }
    }

    [Fact]
    public async Task Provider_json_streams_external_media_to_the_same_wire_bytes_as_inline_data()
    {
        var directory = TempDirectories.Create("forge-media-stream-wire-");
        try
        {
            var ct = TestContext.Current.CancellationToken;
            Directory.CreateDirectory(directory);
            await using var store = new SqliteSessionStore(directory);
            var imageBytes = new byte[9_000];
            PngHeader.CopyTo(imageBytes, 0);
            Array.Fill(imageBytes, (byte)0x5A, PngHeader.Length, imageBytes.Length - PngHeader.Length);
            var pdfBytes = Encoding.ASCII.GetBytes("%PDF-1.4\n1 0 obj\n<< /Type /Catalog >>\nendobj\n" + new string('x', 4_000));
            var imageBase64 = Convert.ToBase64String(imageBytes);
            var pdfBase64 = Convert.ToBase64String(pdfBytes);
            var imageRef = await store.StoreBase64Async(imageBase64, ct);
            var fileRef = await store.StoreBase64Async(pdfBase64, ct);
            Assert.NotNull(imageRef);
            Assert.NotNull(fileRef);

            var inlineImage = new ImageBlock("image/png", imageBase64) { Name = "shot.png" };
            var inlineFile = new FileBlock("application/pdf", pdfBase64, "doc.pdf");
            var externalImage = new ImageBlock("image/png", string.Empty) { Name = "shot.png", Media = imageRef };
            var externalFile = new FileBlock("application/pdf", string.Empty, "doc.pdf") { Media = fileRef };

            Assert.Equal(
                WriteMediaBlocks(inlineImage, inlineFile, mediaStore: null),
                WriteMediaBlocks(externalImage, externalFile, store));
            var wire = Encoding.UTF8.GetString(WriteMediaBlocks(externalImage, externalFile, store));
            Assert.Contains("\"image_url\":\"data:image/png;base64," + imageBase64 + "\"", wire, StringComparison.Ordinal);
            Assert.Contains("\"file_data\":\"data:application/pdf;base64," + pdfBase64 + "\"", wire, StringComparison.Ordinal);
            Assert.Contains("\"raw_file\":\"" + pdfBase64 + "\"", wire, StringComparison.Ordinal);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TempDirectories.Delete(directory);
        }
    }

    [Fact]
    public async Task Provider_media_preparation_replaces_missing_and_encrypted_external_blobs()
    {
        var directory = TempDirectories.Create("forge-media-prepare-");
        try
        {
            var ct = TestContext.Current.CancellationToken;
            Directory.CreateDirectory(directory);
            await using var store = new SqliteSessionStore(directory);
            var pdf = Encoding.ASCII.GetBytes(
                "%PDF-1.4\n1 0 obj\n<< /Filter /CustomHandler >>\nendobj\n2 0 obj\n<< /Encrypt 1 0 R >>\nendobj\n%%EOF\n");
            var encryptedRef = await store.StoreBase64Async(Convert.ToBase64String(pdf), ct);
            Assert.NotNull(encryptedRef);
            var missingRef = new MediaRef("0123456789abcdef0123456789abcdef", 10);
            var request = new ChatRequest(
                "sys",
                [],
                [
                    new ChatMessage(
                        MessageRole.User,
                        [
                            new ImageBlock("image/png", string.Empty) { Media = missingRef },
                            new FileBlock("application/pdf", string.Empty, "secret.pdf") { Media = encryptedRef },
                        ]),
                ],
                new ModelSettings("model"))
            {
                MediaStore = store,
            };

            var prepared = ProviderRequestShaper.PrepareProviderMediaRequest(request, ct);
            var blocks = Assert.Single(prepared.Messages).Content;
            Assert.Equal(2, blocks.Count);
            Assert.Equal(
                "ERROR: Cannot read image (the image data is empty or not valid base64). Inform the user.",
                Assert.IsType<TextBlock>(blocks[0]).Text);
            Assert.Equal(
                "ERROR: Cannot read \"secret.pdf\" (the PDF is password protected). Inform the user and ask for a copy without a password.",
                Assert.IsType<TextBlock>(blocks[1]).Text);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TempDirectories.Delete(directory);
        }
    }

    private static byte[] WriteMediaBlocks(ImageBlock image, FileBlock file, IMediaStore? mediaStore)
    {
        using var buffer = ProviderJson.Write(writer =>
        {
            writer.WriteStartObject("blocks");
            ProviderJson.WriteDataUrl(writer, "image_url"u8, image.MediaType, image.Data, image.Media, mediaStore);
            ProviderJson.WriteDataUrl(writer, "file_data"u8, file.MediaType, file.Data, file.Media, mediaStore);
            ProviderJson.WriteMediaString(writer, "raw_file"u8, file.Data, file.Media, mediaStore);
            writer.WriteEndObject();
        });
        using var wire = new MemoryStream();
        buffer.CopyTo(wire);
        return wire.ToArray();
    }

    private sealed class CapturingHandler : HttpMessageHandler
    {
        public byte[] Sent { get; private set; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            using var wire = new MemoryStream();
            await request.Content!.CopyToAsync(wire, ct);
            Sent = wire.ToArray();
            return FakeSse.Ok(FakeSse.Body(
            [
                FakeSse.Frame("""{"choices":[{"delta":{"content":"ok"}}]}"""),
                FakeSse.Frame("""{"choices":[{"delta":{},"finish_reason":"stop"}]}"""),
                FakeSse.Done,
            ]));
        }
    }

    [Fact]
    public async Task Legacy_inline_media_is_externalized_when_the_session_history_loads()
    {
        var directory = TempDirectories.Create("forge-media-legacy-");
        try
        {
            var ct = TestContext.Current.CancellationToken;
            Directory.CreateDirectory(directory);
            var base64 = Convert.ToBase64String(PngHeader);
            await using var store = new SqliteSessionStore(directory);
            var session = await store.CreateSessionAsync(directory, "legacy inline", ct);
            await store.AppendAsync(session.Id, ChatMessage.User("look"), null, ct);
            var legacy = MessageJson.Serialize(new ChatMessage(MessageRole.User, [new ImageBlock("image/png", base64)]));
            await using (var connection = new SqliteConnection($"Data Source={store.DatabasePath}"))
            {
                await connection.OpenAsync(ct);
                await using var command = connection.CreateCommand();
                command.CommandText = "UPDATE messages SET content_json = $content WHERE session_id = $id AND seq = 1";
                command.Parameters.AddWithValue("$content", legacy);
                command.Parameters.AddWithValue("$id", session.Id);
                Assert.Equal(1, await command.ExecuteNonQueryAsync(ct));
            }

            using var host = new AgentHost(new AgentHostOptions
            {
                Providers = _ => new UnusedProvider(),
                Tools = [],
                Layers = new PromptLayers("sys", null, null),
                Store = store,
                Options = new AgentOptions { DefaultModel = new ModelSettings("model") },
            });
            var root = await host.ResumeRootAsync(session.Id, directory, ct);
            var loadedImage = Assert.IsType<ImageBlock>(Assert.Single(Assert.Single(root.History).Content));
            Assert.Equal(string.Empty, loadedImage.Data);
            var media = Assert.IsType<MediaRef>(loadedImage.Media);
            Assert.Equal(PngHeader, await File.ReadAllBytesAsync(Path.Combine(directory, "media", media.Id), ct));

            await using var connection2 = new SqliteConnection($"Data Source={store.DatabasePath}");
            await connection2.OpenAsync(ct);
            await using var command2 = connection2.CreateCommand();
            command2.CommandText = "SELECT content_json FROM messages WHERE session_id = $id AND seq = 1";
            command2.Parameters.AddWithValue("$id", session.Id);
            var rewritten = Assert.IsType<string>(await command2.ExecuteScalarAsync(ct));
            Assert.Contains("\"media_id\":", rewritten, StringComparison.Ordinal);
            Assert.DoesNotContain(base64, rewritten, StringComparison.Ordinal);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TempDirectories.Delete(directory);
        }
    }

    private sealed class UnusedProvider : IChatProvider
    {
        public string Id => "unused";

        public IAsyncEnumerable<ChatStreamEvent> StreamAsync(ChatRequest request, CancellationToken ct) =>
            throw new NotSupportedException();
    }

    [Fact]
    public async Task Externalized_encrypted_pdf_is_replaced_when_the_request_is_materialized()
    {
        var directory = TempDirectories.Create("forge-media-pdf-");
        try
        {
            var ct = TestContext.Current.CancellationToken;
            Directory.CreateDirectory(directory);
            var pdf = Encoding.ASCII.GetBytes(
                "%PDF-1.4\n1 0 obj\n<< /Filter /CustomHandler >>\nendobj\n2 0 obj\n<< /Encrypt 1 0 R >>\nendobj\n%%EOF\n");
            await using var store = new SqliteSessionStore(directory);
            var session = await store.CreateSessionAsync(directory, "externalized pdf", ct);
            await store.AppendAsync(
                session.Id,
                new ChatMessage(MessageRole.User, [new FileBlock("application/pdf", Convert.ToBase64String(pdf), "secret.pdf")]),
                null,
                ct);

            StoredMessage? stored = null;
            await foreach (var message in store.ReadAsync(session.Id, 1, null, ct))
            {
                stored = message;
            }

            Assert.NotNull(stored);
            var storedFile = Assert.IsType<FileBlock>(Assert.Single(stored.Message.Content));
            Assert.Equal(string.Empty, storedFile.Data);
            Assert.NotNull(storedFile.Media);

            var shaped = ProviderRequestShaper.Shape(
                [stored.Message],
                ModelInputs.Text | ModelInputs.Pdf,
                wireCarries: null,
                includeToolImages: true);
            Assert.IsType<FileBlock>(Assert.Single(Assert.Single(shaped).Content));
            var materialized = ProviderRequestShaper.MaterializeMedia(shaped, store, ct);
            Assert.Equal(
                "ERROR: Cannot read \"secret.pdf\" (the PDF is password protected). Inform the user and ask for a copy without a password.",
                Assert.IsType<TextBlock>(Assert.Single(Assert.Single(materialized).Content)).Text);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TempDirectories.Delete(directory);
        }
    }
}
