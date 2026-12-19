using System.Text;
using Forge.Core.Providers;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The standard-security-handler checks copied from OpenCode: an empty open password (owner-only encryption) opens
/// without a password, a user password does not, and everything the parser cannot read is left to the provider.
/// </summary>
public sealed class PdfPasswordTests
{
    [Theory]
    [InlineData("plain.pdf")]
    [InlineData("owner-rc40.pdf")]
    [InlineData("owner-rc4.pdf")]
    [InlineData("owner-aes128.pdf")]
    [InlineData("owner-aes256-r5.pdf")]
    [InlineData("owner-aes256.pdf")]
    public void Permissions_only_encryption_opens_without_a_password(string name)
    {
        Assert.False(PdfPassword.NeedsPassword(Fixture(name)));
    }

    [Theory]
    [InlineData("user-rc40.pdf")]
    [InlineData("user-rc4.pdf")]
    [InlineData("user-aes128.pdf")]
    [InlineData("user-aes256-r5.pdf")]
    [InlineData("user-aes256.pdf")]
    public void User_password_encryption_needs_a_password(string name)
    {
        Assert.True(PdfPassword.NeedsPassword(Fixture(name)));
    }

    [Theory]
    [InlineData("owner-rc4.pdf", false)]
    [InlineData("user-rc4.pdf", true)]
    public void Hashes_are_read_from_literal_strings(string name, bool expected)
    {
        var text = Encoding.Latin1.GetString(Fixture(name));
        foreach (var key in new[] { "O", "U" })
        {
            var marker = "/" + key + " <";
            var start = text.IndexOf(marker, StringComparison.Ordinal);
            Assert.True(start >= 0);
            var end = text.IndexOf('>', start);
            Assert.True(end > start);
            var hex = text[(start + marker.Length)..end];
            var bytes = Convert.FromHexString(hex);
            var literal = new StringBuilder();
            foreach (var value in bytes)
            {
                switch (value)
                {
                    case (byte)'(':
                        literal.Append("\\(");
                        break;
                    case (byte)')':
                        literal.Append("\\)");
                        break;
                    case (byte)'\\':
                        literal.Append("\\\\");
                        break;
                    case >= 32 and < 127:
                        literal.Append((char)value);
                        break;
                    default:
                        literal.Append('\\').Append(Convert.ToString(value, 8).PadLeft(3, '0'));
                        break;
                }
            }

            text = text[..start] + "/" + key + " (" + literal + ")" + text[(end + 1)..];
        }

        Assert.Equal(expected, PdfPassword.NeedsPassword(Encoding.Latin1.GetBytes(text)));
    }

    [Fact]
    public void Public_key_encryption_needs_a_password()
    {
        var text = Encoding.Latin1.GetString(Fixture("owner-rc4.pdf")).Replace("/Standard", "/Adobe.PubSec", StringComparison.Ordinal);

        Assert.True(PdfPassword.NeedsPassword(Encoding.Latin1.GetBytes(text)));
    }

    [Fact]
    public void Unparseable_encryption_dictionary_is_left_to_the_provider()
    {
        var pdf = Encoding.ASCII.GetBytes(
            "%PDF-1.4\n1 0 obj<</Type/Catalog>>endobj\ntrailer<</Root 1 0 R/Encrypt 3 0 R>>\n%%EOF\n");

        Assert.False(PdfPassword.NeedsPassword(pdf));
    }

    [Fact]
    public void Trailing_non_array_id_entries_are_ignored()
    {
        var bytes = Fixture("owner-aes128.pdf");
        var extra = Encoding.ASCII.GetBytes("\n99 0 obj\n<< /Type /StructElem /S /P /ID (elem-1) >>\nendobj\n");
        var combined = new byte[bytes.Length + extra.Length];
        bytes.CopyTo(combined, 0);
        extra.CopyTo(combined, bytes.Length);

        Assert.False(PdfPassword.NeedsPassword(combined));
    }

    [Fact]
    public void Crafted_encryption_dictionaries_do_not_throw()
    {
        var overflow = Encoding.ASCII.GetBytes(
            "%PDF-1.4\n1 0 obj\n<< /Filter /Standard /R 2 /O <" + new string('0', 64) + "> /U <" + new string('0', 64)
            + "> /P 9999999999 0 R >>\nendobj\n2 0 obj\n<< /Encrypt 1 0 R >>\nendobj\n%%EOF\n");
        var nested = Encoding.ASCII.GetBytes(
            "%PDF-1.4\n1 0 obj\n<< /Encrypt " + new string('[', 200_000) + "\nendobj\n%%EOF\n");

        Assert.True(PdfPassword.NeedsPassword(overflow));
        Assert.False(PdfPassword.NeedsPassword(nested));
    }

    private static byte[] Fixture(string name) =>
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
