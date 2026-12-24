using System.Windows.Input;
using Forge.App.Localization;
using Forge.Editor.Languages;
using Forge.Editor.Lsp;

namespace Forge.App.ViewModels;

internal sealed partial class FileDocumentViewModel
{
    /// <summary>Banners the user dismissed ("kind:language"); one dismissal quiets every file of that language until the app restarts.</summary>
    private static readonly HashSet<string> DismissedLspBanners = new(StringComparer.OrdinalIgnoreCase);

    private LocText lspBanner;
    private string? lspBannerKey;
    private RelayCommand? dismissLspBannerCommand;

    /// <summary>
    /// The notice above the code when the file has no working language server: it names what is missing and how to install it.
    /// A transient event (a server fell back, a config error) is a toast instead; this one stays while the situation does.
    /// </summary>
    public string? LspBanner => lspBanner.IsEmpty ? null : lspBanner.Resolve();

    public bool HasLspBanner => !lspBanner.IsEmpty;

    public ICommand DismissLspBannerCommand => dismissLspBannerCommand ??= new RelayCommand(() =>
    {
        if (lspBannerKey is { } key)
        {
            DismissedLspBanners.Add(key);
        }

        SetLspBanner(default, null);
    });

    private void UpdateLspBanner(LanguageSession? opened)
    {
        var registry = sessions?.GetRegistry(openWorkspace ?? Workspace);
        if (opened is { State: not LanguageSessionState.Unavailable })
        {
            SetLspBanner(default, null);
            return;
        }

        LocText banner = default;
        string? key = null;
        var language = registry?.DetectByPath(Path);
        var hint = LanguageServerHints.ForPath(Path);
        if (language?.Server is { } server && hint is not null && !ServerExists(server.Command))
        {
            // The server is named (the built-in C# one, a discovered one, or the user's) but is not on this machine: say how to get it.
            key = "missing:" + hint.LanguageId;
            banner = InspectorStrings.FilesLspBannerMissingText(LocText.Literal(hint.DisplayName), LocText.Literal(hint.Install));
        }
        else if ((opened is { State: LanguageSessionState.Unavailable } || (lspStarted && opened is null)) &&
                 language?.Server is { } configured)
        {
            // A server is named for this file and it did not come up (session unavailable, or none could be created).
            var reason = opened?.LastError is { Length: > 0 } error ? FirstLine(error) : System.IO.Path.GetFileName(configured.Command);
            key = "stopped:" + language.Id;
            banner = InspectorStrings.FilesLspBannerStoppedText(LocText.Literal(language.DisplayName ?? language.Id), LocText.Literal(reason));
        }
        else if (language is null && hint is not null)
        {
            key = "missing:" + hint.LanguageId;
            banner = InspectorStrings.FilesLspBannerMissingText(LocText.Literal(hint.DisplayName), LocText.Literal(hint.Install));
        }

        SetLspBanner(key is null || DismissedLspBanners.Contains(key) ? default : banner, key);
    }

    private static bool ServerExists(string command)
    {
        try
        {
            LanguageServerProcess.ResolveExecutable(command);
            return true;
        }
        catch (LanguageServerNotFoundException)
        {
            return false;
        }
    }

    private static string FirstLine(string text)
    {
        var end = text.AsSpan().IndexOfAny('\r', '\n');
        return end < 0 ? text : text[..end];
    }

    private void SetLspBanner(LocText value, string? key)
    {
        lspBanner = value;
        lspBannerKey = key;
        OnPropertyChanged(nameof(LspBanner));
        OnPropertyChanged(nameof(HasLspBanner));
    }
}
