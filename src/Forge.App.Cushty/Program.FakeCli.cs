using System.Text;

namespace Forge.App.Cushty;

internal static partial class Program
{
    private sealed record FakeCliCall(string[] Args, string Body);

    private static string PrepareFakeCliBin(string root)
    {
        var bin = Path.Combine(root, "fakebin");
        Directory.CreateDirectory(bin);
        var source = AppContext.BaseDirectory;
        foreach (var dll in Directory.GetFiles(source, "*.dll", SearchOption.TopDirectoryOnly))
        {
            File.Copy(dll, Path.Combine(bin, Path.GetFileName(dll)), overwrite: true);
        }

        var appHostName = OperatingSystem.IsWindows() ? "Forge.App.Cushty.exe" : "Forge.App.Cushty";
        var appHost = Path.Combine(source, appHostName);
        if (!File.Exists(appHost))
        {
            throw new InvalidOperationException("The application host needed for the fake CLI binaries was not found: " + appHost);
        }

        foreach (var alias in new[]
                 {
                     OperatingSystem.IsWindows() ? "gh.exe" : "gh",
                     OperatingSystem.IsWindows() ? "glab.exe" : "glab",
                 })
        {
            var destination = Path.Combine(bin, alias);
            File.Copy(appHost, destination, overwrite: true);
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(
                    destination,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }

        var deps = Path.Combine(source, "Forge.App.Cushty.deps.json");
        if (File.Exists(deps))
        {
            File.Copy(deps, Path.Combine(bin, "Forge.App.Cushty.deps.json"), overwrite: true);
        }

        File.Copy(
            Path.Combine(source, "Forge.App.Cushty.runtimeconfig.json"),
            Path.Combine(bin, "Forge.App.Cushty.runtimeconfig.json"),
            overwrite: true);
        return bin;
    }

    private static List<FakeCliCall> ReadFakeCliLog(string? logPath)
    {
        var calls = new List<FakeCliCall>();
        if (string.IsNullOrEmpty(logPath) || !File.Exists(logPath))
        {
            return calls;
        }

        foreach (var line in File.ReadLines(logPath))
        {
            var fields = line.Split('\t');
            if (fields.Length != 2)
            {
                continue;
            }

            byte[] argBytes;
            byte[] bodyBytes;
            try
            {
                argBytes = Convert.FromBase64String(fields[0]);
                bodyBytes = Convert.FromBase64String(fields[1]);
            }
            catch (FormatException)
            {
                continue;
            }

            var argsText = Encoding.UTF8.GetString(argBytes);
            calls.Add(new FakeCliCall(
                argsText.Length == 0 ? [] : argsText.Split('\u001f'),
                Encoding.UTF8.GetString(bodyBytes)));
        }

        return calls;
    }

    private static bool TryRunFakeCli(string[] args, out int exitCode)
    {
        var exeName = Path.GetFileNameWithoutExtension(Environment.ProcessPath ?? string.Empty);
        var isGlab = string.Equals(exeName, "glab", StringComparison.OrdinalIgnoreCase);
        var isGh = !isGlab
            && (string.Equals(exeName, "gh", StringComparison.OrdinalIgnoreCase)
                || string.Equals(Environment.GetEnvironmentVariable("FORGE_FAKE_CLI"), "gh", StringComparison.OrdinalIgnoreCase));
        if (!isGh && !isGlab)
        {
            exitCode = 0;
            return false;
        }

        exitCode = RunFakeCliCore(isGlab ? "glab" : "gh", args);
        return true;
    }

    private static int RunFakeCliCore(string kind, string[] args)
    {
        try
        {
            var logPath = Environment.GetEnvironmentVariable("FORGE_FAKE_CLI_LOG");
            var command = args.Length >= 2
                ? args[0] + " " + args[1]
                : args.Length > 0 ? args[0] : string.Empty;
            if (kind == "gh")
            {
                if (command == "auth status")
                {
                    WriteFakeStdout("Logged in to github.com as verify\n");
                    return 0;
                }

                if (command == "pr view")
                {
                    AppendFakeCliLog(args, null, logPath);
                    var json = Environment.GetEnvironmentVariable("FORGE_FAKE_PR_VIEW_JSON");
                    if (string.IsNullOrEmpty(json))
                    {
                        WriteFakeStderr("no pull requests found for branch\n");
                        return 1;
                    }

                    WriteFakeStdout(json + "\n");
                    return 0;
                }

                if (command == "pr checks")
                {
                    AppendFakeCliLog(args, null, logPath);
                    var json = Environment.GetEnvironmentVariable("FORGE_FAKE_CHECKS_JSON");
                    if (string.IsNullOrEmpty(json))
                    {
                        WriteFakeStderr("no checks reported on the 'verify' branch\n");
                        return 1;
                    }

                    WriteFakeStdout(json + "\n");
                    return 0;
                }

                if (command == "run view")
                {
                    AppendFakeCliLog(args, null, logPath);
                    var log = Environment.GetEnvironmentVariable("FORGE_FAKE_CHECK_LOG");
                    if (log is null)
                    {
                        WriteFakeStderr("log not found\n");
                        return 1;
                    }

                    WriteFakeStdout(log);
                    return 0;
                }

                if (command == "pr create")
                {
                    var bodyFile = ReadFakeOptionValue(args, "--body-file");
                    var body = bodyFile is not null && File.Exists(bodyFile)
                        ? File.ReadAllText(bodyFile, Encoding.UTF8)
                        : null;
                    AppendFakeCliLog(args, body, logPath);
                    var failure = Environment.GetEnvironmentVariable("FORGE_FAKE_PR_CREATE_FAIL");
                    if (!string.IsNullOrEmpty(failure))
                    {
                        WriteFakeStderr(failure + "\n");
                        return 1;
                    }

                    var created = Environment.GetEnvironmentVariable("FORGE_FAKE_PR_CREATE_OUTPUT");
                    WriteFakeStdout((string.IsNullOrEmpty(created)
                        ? "https://github.com/verify/repo/pull/42"
                        : created) + "\n");
                    return 0;
                }

                if (command is "pr ready" or "pr reopen")
                {
                    AppendFakeCliLog(args, null, logPath);
                    var failure = Environment.GetEnvironmentVariable("FORGE_FAKE_PR_STATE_FAIL");
                    if (!string.IsNullOrEmpty(failure))
                    {
                        WriteFakeStderr(failure + "\n");
                        return 1;
                    }

                    WriteFakeStdout("ok\n");
                    return 0;
                }
            }
            else
            {
                if (args.Length > 0 && string.Equals(args[0], "--version", StringComparison.Ordinal))
                {
                    WriteFakeStdout("glab version 1.0.0\n");
                    return 0;
                }

                if (command == "mr create")
                {
                    var body = ReadFakeOptionValue(args, "--description");
                    AppendFakeCliLog(args, body, logPath);
                    var failure = Environment.GetEnvironmentVariable("FORGE_FAKE_MR_CREATE_FAIL");
                    if (!string.IsNullOrEmpty(failure))
                    {
                        WriteFakeStderr(failure + "\n");
                        return 1;
                    }

                    WriteFakeStdout("https://gitlab.com/verify/repo/-/merge_requests/7\n");
                    return 0;
                }
            }

            AppendFakeCliLog(args, null, logPath);
            WriteFakeStderr("unexpected fake " + kind + " command: " + string.Join(' ', args) + "\n");
            return 1;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            WriteFakeStderr("fake cli error: " + ex.Message + "\n");
            return 1;
        }
    }

    private static string? ReadFakeOptionValue(string[] args, string option)
    {
        for (var i = 0; i + 1 < args.Length; i++)
        {
            if (string.Equals(args[i], option, StringComparison.Ordinal))
            {
                return args[i + 1];
            }
        }

        return null;
    }

    private static void AppendFakeCliLog(string[] args, string? body, string? logPath)
    {
        if (string.IsNullOrEmpty(logPath))
        {
            return;
        }

        var fields = string.Join('\u001f', args);
        var line = Convert.ToBase64String(Encoding.UTF8.GetBytes(fields))
            + "\t" + Convert.ToBase64String(Encoding.UTF8.GetBytes(body ?? string.Empty))
            + "\n";
        File.AppendAllText(logPath, line, new UTF8Encoding(false));
    }

    private static void WriteFakeStdout(string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        using var stream = Console.OpenStandardOutput();
        stream.Write(bytes, 0, bytes.Length);
    }

    private static void WriteFakeStderr(string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        using var stream = Console.OpenStandardError();
        stream.Write(bytes, 0, bytes.Length);
    }
}
