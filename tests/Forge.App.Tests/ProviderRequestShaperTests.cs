using System.Text;
using Forge.Abstractions;
using Forge.Core.Providers;
using Xunit;

namespace Forge.App.Tests;

/// <summary>Request shaping: unsupported media becomes a readable note, and password-protected PDFs are caught before a provider rejects them.</summary>
public sealed class ProviderRequestShaperTests
{
    [Fact]
    public void Password_protected_pdf_is_replaced_with_a_password_note()
    {
        var pdf = Encoding.ASCII.GetBytes(
            "%PDF-1.4\n1 0 obj\n<< /Filter /CustomHandler >>\nendobj\n2 0 obj\n<< /Encrypt 1 0 R >>\nendobj\n%%EOF\n");
        var message = new ChatMessage(
            MessageRole.User,
            [new TextBlock("read this"), new FileBlock("application/pdf", Convert.ToBase64String(pdf), "secret.pdf")]);

        var shaped = ProviderRequestShaper.Shape([message], ModelInputs.Text | ModelInputs.Pdf, wireCarries: null, includeToolImages: true);

        var single = Assert.Single(shaped);
        Assert.DoesNotContain(single.Content, static block => block is FileBlock);
        var texts = single.Content.OfType<TextBlock>().Select(static block => block.Text).ToList();
        Assert.Contains("read this", texts);
        Assert.Contains(
            "ERROR: Cannot read \"secret.pdf\" (the PDF is password protected). Inform the user and ask for a copy without a password.",
            texts);
    }

    [Fact]
    public void Unencrypted_pdf_stays_a_file_block()
    {
        var pdf = Encoding.ASCII.GetBytes("%PDF-1.4\n1 0 obj\n<< /Type /Catalog >>\nendobj\n%%EOF\n");
        var message = new ChatMessage(
            MessageRole.User,
            [new FileBlock("application/pdf", Convert.ToBase64String(pdf), "plain.pdf")]);

        var shaped = ProviderRequestShaper.Shape([message], ModelInputs.Text | ModelInputs.Pdf, wireCarries: null, includeToolImages: true);

        var single = Assert.Single(shaped);
        Assert.Same(message, single);
        Assert.IsType<FileBlock>(Assert.Single(single.Content));
    }

    [Fact]
    public void Invalid_image_data_is_reported_before_model_capability_checks()
    {
        var message = new ChatMessage(MessageRole.User, [new ImageBlock("image/png", "not base64!")]);

        var shaped = ProviderRequestShaper.Shape([message], ModelInputs.Text, wireCarries: null, includeToolImages: true);

        var text = Assert.IsType<TextBlock>(Assert.Single(Assert.Single(shaped).Content));
        Assert.Equal("ERROR: Cannot read image (the image data is empty or not valid base64). Inform the user.", text.Text);
    }

    [Fact]
    public void Named_image_uses_its_name_in_the_error_and_text_placeholder()
    {
        var image = new ImageBlock("image/png", "AAAA") { Name = "logo.png" };
        var message = new ChatMessage(MessageRole.User, [image]);

        var shaped = ProviderRequestShaper.Shape([message], ModelInputs.Text, wireCarries: null, includeToolImages: true);

        var text = Assert.IsType<TextBlock>(Assert.Single(Assert.Single(shaped).Content));
        Assert.Equal("ERROR: Cannot read \"logo.png\" (this model does not support image input). Inform the user.", text.Text);
        Assert.Equal("[image: logo.png, 1 KB]", ContentPlaceholders.ImagePlaceholder(image));
    }

    [Fact]
    public void Tool_result_images_use_the_disabled_note_when_the_model_supports_images_but_tool_images_are_off()
    {
        var result = new ToolResultBlock("call-1", [new TextBlock("tool text"), new ImageBlock("image/png", "AAAA")]);
        var message = new ChatMessage(MessageRole.Tool, [result]);

        var shaped = ProviderRequestShaper.Shape([message], ModelInputs.Text | ModelInputs.Image, wireCarries: null, includeToolImages: false);

        var tool = Assert.Single(Assert.Single(shaped).Content.OfType<ToolResultBlock>());
        var texts = tool.Blocks.OfType<TextBlock>().Select(static block => block.Text).ToList();
        Assert.Contains("tool text", texts);
        Assert.Contains("ERROR: Cannot read image (image input is disabled for this request). Inform the user.", texts);
    }

    [Fact]
    public void Real_owner_encrypted_pdf_stays_while_a_user_encrypted_pdf_is_replaced()
    {
        var owner = new ChatMessage(
            MessageRole.User,
            [new FileBlock("application/pdf", Convert.ToBase64String(PdfFixture("owner-aes256.pdf")), "owner.pdf")]);
        var user = new ChatMessage(
            MessageRole.User,
            [new FileBlock("application/pdf", Convert.ToBase64String(PdfFixture("user-aes256.pdf")), "user.pdf")]);

        var shaped = ProviderRequestShaper.Shape([owner, user], ModelInputs.Text | ModelInputs.Pdf, wireCarries: null, includeToolImages: true);

        Assert.IsType<FileBlock>(Assert.Single(shaped[0].Content));
        var note = Assert.IsType<TextBlock>(Assert.Single(shaped[1].Content));
        Assert.Equal(
            "ERROR: Cannot read \"user.pdf\" (the PDF is password protected). Inform the user and ask for a copy without a password.",
            note.Text);
    }

    [Fact]
    public void Cached_image_validation_still_applies_current_model_wire_and_tool_image_policy()
    {
        var image = new ImageBlock("image/png", "aGVsbG8=");
        var user = new ChatMessage(MessageRole.User, [image]);
        var tool = new ChatMessage(MessageRole.Tool, [new ToolResultBlock("call-1", [image])]);
        var userMessages = new[] { user };
        var toolMessages = new[] { tool };
        var allowsWire = false;
        Func<string, bool> wire = _ => allowsWire;

        var modelRejected = ProviderRequestShaper.Shape(userMessages, ModelInputs.Text, wire, includeToolImages: true);
        var wireRejected = ProviderRequestShaper.Shape(userMessages, ModelInputs.Text | ModelInputs.Image, wire, includeToolImages: true);
        allowsWire = true;
        var allowed = ProviderRequestShaper.Shape(userMessages, ModelInputs.Text | ModelInputs.Image, wire, includeToolImages: true);
        var toolImagesOff = ProviderRequestShaper.Shape(toolMessages, ModelInputs.Text | ModelInputs.Image, wire, includeToolImages: false);
        var toolImagesOn = ProviderRequestShaper.Shape(toolMessages, ModelInputs.Text | ModelInputs.Image, wire, includeToolImages: true);

        Assert.Equal(
            "ERROR: Cannot read image (this model does not support image input). Inform the user.",
            Assert.IsType<TextBlock>(Assert.Single(Assert.Single(modelRejected).Content)).Text);
        Assert.Equal(
            "ERROR: Cannot read image (this provider does not support image input). Inform the user.",
            Assert.IsType<TextBlock>(Assert.Single(Assert.Single(wireRejected).Content)).Text);
        Assert.Same(userMessages, allowed);
        var toolText = Assert.IsType<TextBlock>(Assert.Single(
            Assert.IsType<ToolResultBlock>(Assert.Single(Assert.Single(toolImagesOff).Content)).Blocks));
        Assert.Equal("ERROR: Cannot read image (image input is disabled for this request). Inform the user.", toolText.Text);
        Assert.Same(toolMessages, toolImagesOn);
    }

    [Fact]
    public void Cached_pdf_validation_still_applies_current_model_wire_and_password_policy()
    {
        var file = new FileBlock("application/pdf", Convert.ToBase64String(PdfFixture("user-aes256.pdf")), "secret.pdf");
        var message = new ChatMessage(MessageRole.User, [file]);
        var messages = new[] { message };
        var allowsWire = false;
        Func<string, bool> wire = _ => allowsWire;

        var modelRejected = ProviderRequestShaper.Shape(messages, ModelInputs.Text, wire, includeToolImages: true);
        var wireRejected = ProviderRequestShaper.Shape(messages, ModelInputs.Text | ModelInputs.Pdf, wire, includeToolImages: true);
        allowsWire = true;
        var password = ProviderRequestShaper.Shape(messages, ModelInputs.Text | ModelInputs.Pdf, wire, includeToolImages: true);
        var repeated = ProviderRequestShaper.Shape(messages, ModelInputs.Text | ModelInputs.Pdf, wire, includeToolImages: true);
        var modelRejectedAgain = ProviderRequestShaper.Shape(messages, ModelInputs.Text, wire, includeToolImages: true);

        const string unsupportedModel =
            "ERROR: Cannot read \"secret.pdf\" (this model does not support pdf input). Inform the user.";
        const string unsupportedWire =
            "ERROR: Cannot read \"secret.pdf\" (this provider does not support pdf input). Inform the user.";
        const string passwordNote =
            "ERROR: Cannot read \"secret.pdf\" (the PDF is password protected). Inform the user and ask for a copy without a password.";
        Assert.Equal(unsupportedModel, Assert.IsType<TextBlock>(Assert.Single(Assert.Single(modelRejected).Content)).Text);
        Assert.Equal(unsupportedWire, Assert.IsType<TextBlock>(Assert.Single(Assert.Single(wireRejected).Content)).Text);
        Assert.Equal(passwordNote, Assert.IsType<TextBlock>(Assert.Single(Assert.Single(password).Content)).Text);
        Assert.Equal(passwordNote, Assert.IsType<TextBlock>(Assert.Single(Assert.Single(repeated).Content)).Text);
        Assert.Equal(unsupportedModel, Assert.IsType<TextBlock>(Assert.Single(Assert.Single(modelRejectedAgain).Content)).Text);
    }

    [Fact]
    public void Cached_valid_pdf_switches_between_rejected_and_allowed_policy_on_the_same_block()
    {
        var file = new FileBlock("application/pdf", Convert.ToBase64String(PdfFixture("owner-aes256.pdf")), "owner.pdf");
        var message = new ChatMessage(MessageRole.User, [file]);
        var messages = new[] { message };

        var denied = ProviderRequestShaper.Shape(messages, ModelInputs.Text, wireCarries: null, includeToolImages: true);
        var allowed = ProviderRequestShaper.Shape(messages, ModelInputs.Text | ModelInputs.Pdf, wireCarries: null, includeToolImages: true);
        var deniedAgain = ProviderRequestShaper.Shape(messages, ModelInputs.Text | ModelInputs.Image, wireCarries: null, includeToolImages: true);

        const string expected = "ERROR: Cannot read \"owner.pdf\" (this model does not support pdf input). Inform the user.";
        Assert.Equal(expected, Assert.IsType<TextBlock>(Assert.Single(Assert.Single(denied).Content)).Text);
        Assert.Same(messages, allowed);
        Assert.Equal(expected, Assert.IsType<TextBlock>(Assert.Single(Assert.Single(deniedAgain).Content)).Text);
    }

    [Fact]
    public void Cached_invalid_base64_stays_an_error_across_model_policy_switches()
    {
        var message = new ChatMessage(MessageRole.User, [new ImageBlock("image/png", "not base64!")]);
        var messages = new[] { message };

        var rejected = ProviderRequestShaper.Shape(messages, ModelInputs.Text, wireCarries: null, includeToolImages: true);
        var allowed = ProviderRequestShaper.Shape(messages, ModelInputs.Text | ModelInputs.Image, wireCarries: null, includeToolImages: true);
        var repeated = ProviderRequestShaper.Shape(messages, ModelInputs.Text | ModelInputs.Image, wireCarries: null, includeToolImages: true);

        const string expected = "ERROR: Cannot read image (the image data is empty or not valid base64). Inform the user.";
        Assert.Equal(expected, Assert.IsType<TextBlock>(Assert.Single(Assert.Single(rejected).Content)).Text);
        Assert.Equal(expected, Assert.IsType<TextBlock>(Assert.Single(Assert.Single(allowed).Content)).Text);
        Assert.Equal(expected, Assert.IsType<TextBlock>(Assert.Single(Assert.Single(repeated).Content)).Text);
    }

    [Fact]
    public void Detected_image_mime_drives_wire_policy_and_replaces_the_declared_type_on_repeated_calls()
    {
        var png = Convert.ToBase64String(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A });
        var image = new ImageBlock("image/jpeg", png);
        var message = new ChatMessage(MessageRole.User, [image]);
        var messages = new[] { message };
        var seenMime = string.Empty;
        var wireCalls = 0;
        Func<string, bool> wire = mime =>
        {
            seenMime = mime;
            wireCalls++;
            return mime == "image/png";
        };

        var first = ProviderRequestShaper.Shape(messages, ModelInputs.Text | ModelInputs.Image, wire, includeToolImages: true);
        var second = ProviderRequestShaper.Shape(messages, ModelInputs.Text | ModelInputs.Image, wire, includeToolImages: true);

        Assert.Equal(2, wireCalls);
        Assert.Equal("image/png", seenMime);
        foreach (var shaped in new[] { first, second })
        {
            var block = Assert.IsType<ImageBlock>(Assert.Single(Assert.Single(shaped).Content));
            Assert.Equal("image/png", block.MediaType);
            Assert.Equal(png, block.Data);
        }
    }

    [Fact]
    public void Whitespace_separated_pdf_base64_is_still_checked_for_a_password()
    {
        var base64 = Convert.ToBase64String(PdfFixture("user-aes256.pdf"));
        var wrapped = base64[..16] + "\r\n " + base64[16..];
        var message = new ChatMessage(
            MessageRole.User,
            [new FileBlock("application/pdf", wrapped, "wrapped.pdf")]);

        var shaped = ProviderRequestShaper.Shape([message], ModelInputs.Text | ModelInputs.Pdf, wireCarries: null, includeToolImages: true);

        Assert.Equal(
            "ERROR: Cannot read \"wrapped.pdf\" (the PDF is password protected). Inform the user and ask for a copy without a password.",
            Assert.IsType<TextBlock>(Assert.Single(Assert.Single(shaped).Content)).Text);
    }

    [Fact]
    public void Bound_media_keeps_messages_below_the_trigger_unchanged()
    {
        var messages = new[]
        {
            new ChatMessage(MessageRole.User, [new ImageBlock("image/png", "aGVsbG8=")]),
        };

        Assert.Same(messages, ProviderRequestShaper.BoundMedia(messages));
    }

    [Fact]
    public void Bound_media_replaces_the_oldest_images_until_the_retained_payload_reaches_the_target()
    {
        var image = new string('a', 9 * 1024 * 1024);
        var text = new ChatMessage(MessageRole.User, [new TextBlock("plain")]);
        var third = new ChatMessage(MessageRole.User, [new ImageBlock("image/png", image), new TextBlock("third")]);
        var messages = new[]
        {
            new ChatMessage(MessageRole.User, [new ImageBlock("image/png", image)]),
            text,
            new ChatMessage(MessageRole.User, [new ImageBlock("image/png", image)]),
            third,
        };

        var result = ProviderRequestShaper.BoundMedia(messages);

        var first = Assert.IsType<TextBlock>(Assert.Single(result[0].Content));
        Assert.Contains("image was removed", first.Text, StringComparison.Ordinal);
        Assert.Same(text, result[1]);
        var replaced = Assert.IsType<TextBlock>(Assert.Single(result[2].Content));
        Assert.Contains("image was removed", replaced.Text, StringComparison.Ordinal);
        Assert.Same(third, result[3]);
    }

    [Fact]
    public void Bound_media_keeps_the_replaced_prefix_stable_as_new_images_arrive()
    {
        static ChatMessage Image(string name) =>
            new(MessageRole.User, [new ImageBlock("image/png", new string('a', 3 * 1024 * 1024)), new TextBlock(name)]);

        static int Removed(IReadOnlyList<ChatMessage> messages) =>
            messages.Count(static message => message.Content[0] is TextBlock);

        var history = Enumerable.Range(0, 9).Select(index => Image(index + ".png")).ToArray();

        Assert.Equal(4, Removed(ProviderRequestShaper.BoundMedia(history)));
        Assert.Equal(4, Removed(ProviderRequestShaper.BoundMedia([.. history, Image("9.png")])));
        Assert.Equal(4, Removed(ProviderRequestShaper.BoundMedia([.. history, Image("9.png"), Image("10.png"), Image("11.png")])));
        Assert.Equal(
            8,
            Removed(ProviderRequestShaper.BoundMedia([.. history, .. Enumerable.Range(9, 4).Select(index => Image(index + ".png"))])));
    }

    [Fact]
    public void Bound_media_keeps_the_newest_audio_and_video_and_replaces_older_ones_with_a_reread_note()
    {
        static ChatMessage Clip(string name, string mime) =>
            new(MessageRole.User, [new FileBlock(mime, "AAAA", name)]);

        var image = new ChatMessage(MessageRole.User, [new ImageBlock("image/png", "aGVsbG8=")]);
        ChatMessage[] history =
        [
            Clip("a.wav", "audio/wav"),
            image,
            Clip("b.mp4", "video/mp4"),
            Clip("c.wav", "audio/wav"),
        ];

        var below = ProviderRequestShaper.BoundMedia([.. history, Clip("d.mp4", "video/mp4")]);
        Assert.Equal(5, below.Count);
        Assert.IsType<FileBlock>(Assert.Single(below[0].Content));
        Assert.Same(image, below[1]);
        Assert.IsType<FileBlock>(Assert.Single(below[2].Content));
        Assert.IsType<FileBlock>(Assert.Single(below[3].Content));
        Assert.IsType<FileBlock>(Assert.Single(below[4].Content));

        var result = ProviderRequestShaper.BoundMedia([.. history, Clip("d.mp4", "video/mp4"), Clip("e.wav", "audio/wav")]);
        Assert.Same(image, result[1]);
        var a = Assert.IsType<TextBlock>(Assert.Single(result[0].Content));
        Assert.Equal(
            "[This audio was removed to reduce the request size and is no longer available. Do not make claims about its contents from memory. If needed, read a.wav again or ask the user to attach it again.]",
            a.Text);
        var b = Assert.IsType<TextBlock>(Assert.Single(result[2].Content));
        Assert.Contains("read b.mp4 again", b.Text, StringComparison.Ordinal);
        var c = Assert.IsType<TextBlock>(Assert.Single(result[3].Content));
        Assert.Contains("read c.wav again", c.Text, StringComparison.Ordinal);
        var d = Assert.IsType<FileBlock>(Assert.Single(result[4].Content));
        Assert.Equal("d.mp4", d.Name);
        var e = Assert.IsType<FileBlock>(Assert.Single(result[5].Content));
        Assert.Equal("e.wav", e.Name);
    }

    [Fact]
    public void Bound_media_replaces_images_nested_in_tool_results()
    {
        var image = new string('a', 13 * 1024 * 1024);
        var message = new ChatMessage(
            MessageRole.Tool,
            [new ToolResultBlock("call_1", [new ImageBlock("image/png", image), new ImageBlock("image/png", image)])]);
        var messages = new[] { message };

        var result = ProviderRequestShaper.BoundMedia(messages);

        var tool = Assert.IsType<ToolResultBlock>(Assert.Single(Assert.Single(result).Content));
        Assert.Equal(2, tool.Blocks.Count);
        var first = Assert.IsType<TextBlock>(tool.Blocks[0]);
        Assert.Contains("image was removed", first.Text, StringComparison.Ordinal);
        Assert.Same(image, Assert.IsType<ImageBlock>(tool.Blocks[1]).Data);
    }

    [Fact]
    public void Invalid_or_unpadded_base64_is_replaced_instead_of_throwing()
    {
        var image = new ChatMessage(MessageRole.User, [new ImageBlock("image/png", "QQ")]);
        var pdf = new ChatMessage(MessageRole.User, [new FileBlock("application/pdf", "QQ", "spec.pdf")]);

        var shaped = ProviderRequestShaper.Shape([image, pdf], ModelInputs.Text | ModelInputs.Image | ModelInputs.Pdf, null, true);

        Assert.Contains(
            "the image data is empty or not valid base64",
            Assert.IsType<TextBlock>(Assert.Single(shaped[0].Content)).Text,
            StringComparison.Ordinal);
        Assert.Contains(
            "the PDF data is empty or not valid base64",
            Assert.IsType<TextBlock>(Assert.Single(shaped[1].Content)).Text,
            StringComparison.Ordinal);
    }

    [Fact]
    public void Bound_media_keeps_the_newest_pdf_within_the_per_request_budget()
    {
        var large = new string('A', 17 * 1024 * 1024);
        var older = new ChatMessage(MessageRole.User, [new FileBlock("application/pdf", large, "older.pdf")]);
        var newest = new ChatMessage(MessageRole.User, [new FileBlock("application/pdf", large, "newest.pdf")]);

        var result = ProviderRequestShaper.BoundMedia([older, newest]);

        Assert.Contains("PDF was removed", Assert.IsType<TextBlock>(Assert.Single(result[0].Content)).Text, StringComparison.Ordinal);
        Assert.Same(newest, result[1]);
    }

    private static byte[] PdfFixture(string name) =>
        File.ReadAllBytes(Path.Combine(RepositoryRoot(), "tests", "Forge.App.Tests", "Fixtures", "pdf", name));

    private static string RepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Forge.slnx")))
            {
                return directory.FullName;
            }
        }

        throw new InvalidOperationException($"No Forge.slnx above {AppContext.BaseDirectory}.");
    }
}
