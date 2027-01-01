using System.Diagnostics;
using System.Globalization;
using Forge.Abstractions;
using Forge.Workspace;

namespace Forge.App.Backend;

internal enum ForgeProjectCreationMode
{
    Create = 0,
    Clone = 1,
}

internal enum ForgeProjectNameProblem
{
    None = 0,
    Empty,
    InvalidCharacters,
    ReservedName,
    TrailingDotOrSpace,
    NotASegment,
    TooLong,
    Exists,
}

internal sealed record ForgeProjectCreationPreferences(string DefaultParentDirectory, int CloneTimeoutSeconds);

/// <summary>Project creation rules kept verbatim for the add-project flow.</summary>
internal static class ForgeProjectCreationRules
{
    public const int MaxNameLength = 100;
    private const int MaxErrorCharacters = 500;
    private const string Suffix = ".git";

    private static readonly string[] ReservedNames =
    [
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    ];

    private static readonly string[] AllowedSchemes = ["https", "http", "ssh", "git+ssh", "ssh+git", "git", "file"];

    public static string ParentDirectoryOf(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        var trimmed = directory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var parent = Path.GetDirectoryName(trimmed);
        return string.IsNullOrEmpty(parent) ? trimmed : parent;
    }

    public static string SuggestNameFromUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return string.Empty;
        }

        var text = url.Trim();
        var cut = text.IndexOfAny(['?', '#']);
        if (cut >= 0)
        {
            text = text[..cut];
        }

        text = text.TrimEnd('/');
        var schemeEnd = text.IndexOf("://", StringComparison.Ordinal);
        if (schemeEnd >= 0)
        {
            var pathStart = text.IndexOf('/', schemeEnd + 3);
            if (pathStart < 0)
            {
                return string.Empty;
            }

            text = text[pathStart..];
        }
        else if (text.Contains(':'))
        {
            text = text.Replace(':', '/');
        }

        var lastSeparator = text.LastIndexOf('/');
        var segment = lastSeparator >= 0 ? text[(lastSeparator + 1)..] : text;
        return segment.EndsWith(Suffix, StringComparison.OrdinalIgnoreCase)
            ? segment[..^Suffix.Length]
            : segment;
    }

    public static bool IsUsableUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return false;
        }

        var text = url.Trim();
        if (text.IndexOfAny(Path.GetInvalidPathChars()) >= 0 || ContainsControlCharacter(text))
        {
            return false;
        }

        if (text[0] == '-')
        {
            return false;
        }

        if (HasTransportPrefix(text) || CarriesPassword(text))
        {
            return false;
        }

        var schemeEnd = text.IndexOf("://", StringComparison.Ordinal);
        if (schemeEnd >= 0)
        {
            var scheme = text[..schemeEnd];
            var allowed = false;
            foreach (var candidate in AllowedSchemes)
            {
                allowed |= string.Equals(scheme, candidate, StringComparison.OrdinalIgnoreCase);
            }

            return allowed && text.Length > schemeEnd + 3;
        }

        return text.Contains('/') || text.Contains(':');
    }

    public static string? DescribeUrlProblem(string? url)
    {
        if (IsUsableUrl(url))
        {
            return null;
        }

        return CarriesPassword(url)
            ? ForgeSidebarText.ProjectCreateHintUrlPassword()
            : ForgeSidebarText.ProjectCreateHintUrl();
    }

    public static string? DescribeParentProblem(string? parentDirectory)
    {
        if (string.IsNullOrWhiteSpace(parentDirectory))
        {
            return ForgeSidebarText.ProjectCreateHintParentMissing();
        }

        return Path.IsPathFullyQualified(parentDirectory.Trim())
            ? null
            : ForgeSidebarText.ProjectCreateHintParentRelative();
    }

    public static bool CarriesPassword(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return false;
        }

        var text = url.Trim();
        var schemeEnd = text.IndexOf("://", StringComparison.Ordinal);
        if (schemeEnd < 0)
        {
            return false;
        }

        var authorityStart = schemeEnd + 3;
        var authorityEnd = text.IndexOfAny(['/', '?', '#'], authorityStart);
        var authority = authorityEnd < 0 ? text[authorityStart..] : text[authorityStart..authorityEnd];
        var at = authority.LastIndexOf('@');
        return at >= 0 && authority[..at].Contains(':');
    }

    public static ForgeProjectNameProblem ValidateName(string? parentDirectory, string? name)
    {
        var shape = ValidateNameShape(name);
        if (shape != ForgeProjectNameProblem.None)
        {
            return shape;
        }

        if (string.IsNullOrWhiteSpace(parentDirectory) || !DirectoryIsOccupied(parentDirectory.Trim(), name!.Trim()))
        {
            return ForgeProjectNameProblem.None;
        }

        return ForgeProjectNameProblem.Exists;
    }

    public static ForgeProjectNameProblem ValidateNameShape(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return ForgeProjectNameProblem.Empty;
        }

        if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            ContainsControlCharacter(name) ||
            name.Contains('/') ||
            name.Contains('\\'))
        {
            return ForgeProjectNameProblem.InvalidCharacters;
        }

        if (name is "." or ".." || Path.IsPathRooted(name))
        {
            return ForgeProjectNameProblem.NotASegment;
        }

        if (name.Length > MaxNameLength)
        {
            return ForgeProjectNameProblem.TooLong;
        }

        if (name.EndsWith(' ') || name.EndsWith('.'))
        {
            return ForgeProjectNameProblem.TrailingDotOrSpace;
        }

        return IsReservedName(name) ? ForgeProjectNameProblem.ReservedName : ForgeProjectNameProblem.None;
    }

    public static string NameProblemText(ForgeProjectNameProblem problem) => problem switch
    {
        ForgeProjectNameProblem.Empty => ForgeSidebarText.ProjectCreateHintNameEmpty(),
        ForgeProjectNameProblem.InvalidCharacters => ForgeSidebarText.ProjectCreateHintNameInvalid(),
        ForgeProjectNameProblem.NotASegment => ForgeSidebarText.ProjectCreateHintNameNotSegment(),
        ForgeProjectNameProblem.TooLong => ForgeSidebarText.ProjectCreateHintNameTooLong(),
        ForgeProjectNameProblem.TrailingDotOrSpace => ForgeSidebarText.ProjectCreateHintNameTrailing(),
        ForgeProjectNameProblem.ReservedName => ForgeSidebarText.ProjectCreateHintNameReserved(),
        ForgeProjectNameProblem.Exists => ForgeSidebarText.ProjectCreateHintNameExists(),
        _ => ForgeSidebarText.ProjectCreateHintNameEmpty(),
    };

    public static string PhaseName(GitClonePhase phase) => phase switch
    {
        GitClonePhase.Connecting => ForgeSidebarText.ProjectCreatePhaseConnecting(),
        GitClonePhase.Enumerating => ForgeSidebarText.ProjectCreatePhaseEnumerating(),
        GitClonePhase.Counting => ForgeSidebarText.ProjectCreatePhaseCounting(),
        GitClonePhase.Compressing => ForgeSidebarText.ProjectCreatePhaseCompressing(),
        GitClonePhase.Receiving => ForgeSidebarText.ProjectCreatePhaseReceiving(),
        GitClonePhase.Resolving => ForgeSidebarText.ProjectCreatePhaseResolving(),
        GitClonePhase.Updating => ForgeSidebarText.ProjectCreatePhaseUpdating(),
        _ => ForgeSidebarText.ProjectCreatePhaseReceiving(),
    };

    public static string ProgressLine(GitCloneProgress progress)
    {
        var phase = PhaseName(progress.Phase);
        if (progress.Percent is not { } percent)
        {
            return progress.Detail.Length == 0
                ? phase
                : ForgeSidebarText.ProjectCreateProgressDetail(phase, progress.Detail);
        }

        var number = percent.ToString(CultureInfo.InvariantCulture);
        return progress.Detail.Length == 0
            ? ForgeSidebarText.ProjectCreateProgressPercent(phase, number)
            : ForgeSidebarText.ProjectCreateProgressPercentDetail(phase, number, progress.Detail);
    }

    public static string ResolveDirectory(string parentDirectory, string name) =>
        Path.GetFullPath(Path.Combine(parentDirectory, name));

    public static string ErrorTail(string text)
    {
        var trimmed = (text ?? string.Empty).Trim();
        return trimmed.Length <= MaxErrorCharacters ? trimmed : trimmed[^MaxErrorCharacters..];
    }

    private static bool HasTransportPrefix(string text)
    {
        var separator = text.IndexOf("::", StringComparison.Ordinal);
        if (separator <= 0)
        {
            return false;
        }

        for (var i = 0; i < separator; i++)
        {
            var character = text[i];
            if (!char.IsAsciiLetterOrDigit(character) && character is not ('+' or '-' or '.'))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsReservedName(string name)
    {
        var stem = name;
        var dot = name.IndexOf('.');
        if (dot >= 0)
        {
            stem = name[..dot];
        }

        foreach (var reserved in ReservedNames)
        {
            if (string.Equals(stem, reserved, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool DirectoryIsOccupied(string parentDirectory, string name)
    {
        string target;
        try
        {
            target = Path.Combine(parentDirectory, name);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException)
        {
            return false;
        }

        try
        {
            if (!Directory.Exists(target))
            {
                return false;
            }

            return Directory.EnumerateFileSystemEntries(target).GetEnumerator().MoveNext();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    private static bool ContainsControlCharacter(string text)
    {
        foreach (var character in text)
        {
            if (char.IsControl(character))
            {
                return true;
            }
        }

        return false;
    }
}

internal sealed partial class ForgeBackendService
{
    public ForgeProjectCreationPreferences LoadProjectCreationPreferences()
    {
        var snapshot = ForgeSettingsStore.LoadPreferencesSnapshot(_paths.SettingsPath);
        var fallback = ForgeProjectCreationRules.ParentDirectoryOf(_paths.GeneralWorkspaceDirectory);
        // The settings window refuses anything that is not a full path; a hand-edited relative path is ignored the same
        // way instead of cloning relative to whatever the process working directory happens to be.
        var configured = snapshot.ProjectsCloneDirectory.Trim();
        return new ForgeProjectCreationPreferences(
            Path.IsPathFullyQualified(configured) ? configured : fallback,
            snapshot.ProjectsCloneTimeoutSeconds);
    }

    public Task<bool> IsGitRepositoryAsync(string directory, CancellationToken ct = default) =>
        _git.IsRepositoryAsync(directory, ct);

    public async Task<(bool Success, string StandardError)> RunGitInitAsync(string directory, CancellationToken ct = default)
    {
        var result = await _git.RunAsync(directory, ["init"], ct).ConfigureAwait(false);
        return (result.Success, result.StandardError);
    }

    public async Task<(string? Directory, string? Error)> CreateProjectDirectoryAsync(
        ForgeProjectCreationMode mode,
        string parentDirectory,
        string name,
        string? url,
        int cloneTimeoutSeconds,
        Action<GitCloneProgress>? onProgress,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(parentDirectory))
        {
            return (null, ForgeSidebarText.ProjectCreateHintParentMissing());
        }

        var problem = ForgeProjectCreationRules.ValidateName(parentDirectory, name);
        if (problem != ForgeProjectNameProblem.None)
        {
            return (null, ForgeProjectCreationRules.NameProblemText(problem));
        }

        if (ForgeProjectCreationRules.DescribeParentProblem(parentDirectory) is { } parentProblem)
        {
            return (null, parentProblem);
        }

        var trimmedUrl = url?.Trim();
        if (mode == ForgeProjectCreationMode.Clone && ForgeProjectCreationRules.DescribeUrlProblem(trimmedUrl) is { } urlProblem)
        {
            return (null, urlProblem);
        }

        var parent = parentDirectory.Trim();
        var trimmedName = name.Trim();
        string destination;
        try
        {
            destination = ForgeProjectCreationRules.ResolveDirectory(parent, trimmedName);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return (null, exception.Message);
        }

        try
        {
            Directory.CreateDirectory(parent);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return (null, exception.Message);
        }

        return mode == ForgeProjectCreationMode.Clone
            ? await RunCloneProjectAsync(trimmedUrl!, destination, cloneTimeoutSeconds, onProgress, ct).ConfigureAwait(false)
            : await RunCreateProjectAsync(destination, ct).ConfigureAwait(false);
    }

    private async Task<(string? Directory, string? Error)> RunCloneProjectAsync(
        string url,
        string destination,
        int cloneTimeoutSeconds,
        Action<GitCloneProgress>? onProgress,
        CancellationToken ct)
    {
        try
        {
            await _git.CloneAsync(
                    url,
                    destination,
                    new GitCloneOptions
                    {
                        OnProgress = onProgress,
                        Timeout = TimeSpan.FromSeconds(cloneTimeoutSeconds),
                    },
                    ct)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (GitException exception)
        {
            var message = exception.ExitCode < 0 || string.IsNullOrWhiteSpace(exception.StandardError)
                ? exception.Message
                : ForgeProjectCreationRules.ErrorTail(exception.StandardError);
            return (null, message);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return (null, ForgeProjectCreationRules.ErrorTail(exception.Message));
        }

        return (destination, null);
    }

    private async Task<(string? Directory, string? Error)> RunCreateProjectAsync(string destination, CancellationToken ct)
    {
        var createdHere = !Directory.Exists(destination);
        try
        {
            Directory.CreateDirectory(destination);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return (null, exception.Message);
        }

        try
        {
            var init = await _git.RunAsync(destination, ["init"], ct).ConfigureAwait(false);
            if (init.Success)
            {
                return (destination, null);
            }

            var message = init.StandardError.Length > 0 ? init.StandardError : init.StandardOutput;
            await GitCli.DeleteTreeQuietlyAsync(destination, keepRoot: !createdHere).ConfigureAwait(false);
            return (null, ForgeProjectCreationRules.ErrorTail(message));
        }
        catch (OperationCanceledException)
        {
            await GitCli.DeleteTreeQuietlyAsync(destination, keepRoot: !createdHere).ConfigureAwait(false);
            throw;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            await GitCli.DeleteTreeQuietlyAsync(destination, keepRoot: !createdHere).ConfigureAwait(false);
            return (null, ForgeProjectCreationRules.ErrorTail(exception.Message));
        }
    }

    public async Task<(bool Ok, string Error)> RegisterProjectDirectoryAsync(string directory, CancellationToken ct = default)
    {
        try
        {
            var trimmed = directory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var name = Path.GetFileName(trimmed);
            if (name.Length == 0)
            {
                name = trimmed;
            }

            await _projects.AddAsync(trimmed, name, ProjectKind.Repository, ct).ConfigureAwait(false);
            return (true, string.Empty);
        }
        catch (Exception exception) when (exception is not OperationCanceledException and not OutOfMemoryException)
        {
            return (false, exception.Message);
        }
    }
}
