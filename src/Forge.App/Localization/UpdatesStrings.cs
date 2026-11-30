#nullable enable
using System.Runtime.CompilerServices;

namespace Forge.App.Localization;

internal static partial class UpdatesStrings
{
    public static LocText SettingsProgress(long bytesRead, long? totalBytes) =>
        UpdatesSettingsProgressText(TextFormat.Number(bytesRead), TextFormat.Number(totalBytes));

    public static LocText InstallErrorPackageMissing(string path) => UpdatesInstallErrorPackageMissingText(LocText.Literal(path));

    public static LocText InstallErrorUnpack(string detail) => UpdatesInstallErrorUnpackText(LocText.Literal(detail));

    public static LocText InstallErrorRefused(string detail) => UpdatesInstallErrorRefusedText(LocText.Literal(detail));

    public static LocText InstallErrorStart(string path) => UpdatesInstallErrorStartText(LocText.Literal(path));

    public static LocText InstallErrorFailed(string detail) => UpdatesInstallErrorFailedText(LocText.Literal(detail));

    public static LocText ResultAvailable(string version, long sizeBytes) =>
        UpdatesResultAvailableText(version, TextFormat.Number(sizeBytes));

    public static LocText ErrorManifestUrlInvalid(string url) => UpdatesErrorManifestUrlInvalidText(LocText.Literal(url));

    public static LocText ErrorCheckFailed(string detail) => UpdatesErrorCheckFailedText(LocText.Literal(detail));

    public static LocText ErrorBadManifest(string detail) => UpdatesErrorBadManifestText(LocText.Literal(detail));

    public static LocText ErrorNetwork(string detail) => UpdatesErrorNetworkText(LocText.Literal(detail));

    public static LocText ErrorDownloadTooLarge(long sizeBytes) =>
        UpdatesErrorDownloadTooLargeText(TextFormat.Number(sizeBytes));

    public static LocText ErrorDownloadFailed(string detail) => UpdatesErrorDownloadFailedText(LocText.Literal(detail));

    public static LocText ErrorSizeMismatch(long actual, long declared) =>
        UpdatesErrorSizeMismatchText(TextFormat.Number(actual), TextFormat.Number(declared));

}