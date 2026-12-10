namespace Forge.Abstractions;

/// <summary>
/// The user's home directory as the file tools spell it: <c>~</c> is the directory itself and <c>~/…</c> (or <c>~\…</c>) is a
/// path below it. One implementation, because the path resolver (<c>Forge.IO.WorkspacePath</c>) and the approval scan that has to
/// judge an argument without resolving it (<see cref="ToolScopes"/>) must answer "what does <c>~</c> mean" the same way.
/// <para>Only <c>~</c> itself is understood: <c>~user</c> has no cross-platform call and is refused rather than guessed at, and
/// a host whose home directory cannot be determined refuses <c>~</c> instead of writing a literal <c>~</c> directory. The
/// directory comes from <see cref="Environment.SpecialFolder.UserProfile"/>, falling back to <c>HOME</c>; it is resolved once
/// per process (a home directory does not move under a running process).</para>
/// </summary>
public static class HomePath
{
    private static readonly Lazy<string?> Home = new(FindHome, LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>The user's home directory, normalized; null when this host cannot name one.</summary>
    public static string? Directory => Home.Value;

    /// <summary>
    /// Expands a leading <c>~</c> to <see cref="Directory"/>: <c>~</c> becomes the directory, <c>~/x</c> (or <c>~\x</c>) becomes
    /// <c>x</c> below it. A path that does not start with <c>~</c> is returned unchanged.
    /// </summary>
    /// <exception cref="ArgumentException">
    /// The home directory is unknown, or the path uses <c>~user</c> / an absolute path after <c>~</c> - forms this product
    /// refuses rather than interpreting.
    /// </exception>
    public static string Expand(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var trimmed = path.TrimStart();
        if (trimmed[0] != '~')
        {
            return path;
        }

        var home = Home.Value
                   ?? throw new ArgumentException(
                       "the user's home directory could not be determined; pass an absolute path instead of '~'.");
        if (trimmed.Length == 1)
        {
            return home;
        }

        if (trimmed[1] is not ('/' or '\\'))
        {
            throw new ArgumentException(
                $"'{path}' uses '~' with a user name, which is not supported: only '~' and '~/' name the user's home directory.");
        }

        // One redundant separator (`~//x`) is the same place; anything still rooted after that (`~//server/share`, `~/C:/x`) would
        // leave the home directory by way of Path.Combine's rooted-path rule, so it is refused rather than quietly rebased.
        var remainder = trimmed[2..];
        var candidate = remainder.Length > 0 && remainder[0] is '/' or '\\' ? remainder[1..] : remainder;
        if (Path.IsPathRooted(candidate))
        {
            throw new ArgumentException(
                $"'{path}' names an absolute path after '~', which is not supported: use '~/…' for a path below your home directory.");
        }

        var rest = candidate.TrimStart('/', '\\');
        if (rest.Length == 0)
        {
            return home;
        }

        return Path.Combine(home, rest);
    }

    /// <summary><see cref="Expand"/> for a caller that only wants the better spelling when it is available (a grant or a message).</summary>
    internal static string ExpandOrSelf(string path)
    {
        try
        {
            return Path.GetFullPath(Expand(path));
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return path;
        }
    }

    private static string? FindHome()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrWhiteSpace(home))
        {
            home = Environment.GetEnvironmentVariable("HOME");
        }

        if (string.IsNullOrWhiteSpace(home))
        {
            return null;
        }

        try
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(home));
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            // A HOME of `~` or a value the platform refuses cannot name a directory; refusing `~` is the only honest answer.
            return null;
        }
    }
}
