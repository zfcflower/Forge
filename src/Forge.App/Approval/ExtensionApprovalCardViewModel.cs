using System.Globalization;
using Forge.App.Localization;
using Forge.App.ViewModels;
using Forge.Core.Tools;
using Forge.PluginRuntime;
using Forge.Worker.Contracts;

namespace Forge.App.Approval;

/// <summary>One declared tool of a staged plugin as its approval card lists it.</summary>
internal sealed record ExtensionToolViewModel(string Name, string Description, string Schema);

/// <summary>
/// A staged declarative plugin waiting for the user: its manifest metadata (tools, commands, permissions and
/// dependencies), the hashes the commit must echo back and any compiler diagnostics. Only approve and reject - an
/// extension can never be "remembered".
/// </summary>
internal sealed class ExtensionApprovalCardViewModel : ApprovalCardViewModel
{
    private readonly StagedPlugin staged;
    private readonly string? liveVersion;
    private readonly bool fromPreviousRun;

    public ExtensionApprovalCardViewModel(
        StagedPlugin staged,
        string sessionId,
        string sessionTitle,
        bool fromPreviousRun,
        string? liveVersion)
        : base(CardIdOf(staged), sessionId, sessionTitle, StagedAtOf(staged))
    {
        this.staged = staged;
        this.liveVersion = string.IsNullOrWhiteSpace(liveVersion) ? null : liveVersion;
        this.fromPreviousRun = fromPreviousRun;

        ApproveCommand = new RelayCommand(Approve, () => CanApprove && !IsDecided);
        RejectCommand = new RelayCommand(Reject, () => !IsDecided);
        AttachLanguageChanged(OnLanguageChanged);
    }

    protected override ApprovalCardOutcome WithdrawalOutcome => new(ApprovalCardDecision.Withdrawn);

    public string PluginId => staged.PluginId;

    public string Version => staged.Version;

    public string LiveVersion => liveVersion ?? string.Empty;

    public bool IsUpdate => liveVersion is not null;

    public bool HasLiveVersion => IsUpdate;

    public bool FromPreviousRun => fromPreviousRun;

    public string Title => Loc.Instance[(IsUpdate, fromPreviousRun) switch
    {
        (true, true) => ExtensionsStrings.Keys.ExtensionsExtensionTitleUpdatePreviousRun,
        (true, false) => ExtensionsStrings.Keys.ExtensionsExtensionTitleUpdate,
        (false, true) => ExtensionsStrings.Keys.ExtensionsExtensionTitleNewPreviousRun,
        _ => ExtensionsStrings.Keys.ExtensionsExtensionTitleNew,
    }];

    public string KindText => ApprovalText.Kind(ExtensionDraftKinds.Plugin);

    /// <summary>Whether the card can name the session it came from; a card restored after a restart cannot.</summary>
    public bool HasSession => !string.IsNullOrWhiteSpace(SessionId);

    public string PermissionsText => staged.Permissions.Count == 0
        ? ExtensionsStrings.ExtensionsExtensionNone
        : string.Join(", ", staged.Permissions.Select(PermissionText));

    public string DependenciesText => staged.Dependencies.Count == 0
        ? ExtensionsStrings.ExtensionsExtensionNone
        : string.Join(", ", staged.Dependencies.Select(static dependency => dependency.Name + " " + dependency.Version));

    public IReadOnlyList<ExtensionToolViewModel> Tools
    {
        get
        {
            if (staged.Manifest.Tools.Count == 0)
            {
                return [];
            }

            var tools = new List<ExtensionToolViewModel>(staged.Manifest.Tools.Count);
            foreach (var tool in staged.Manifest.Tools)
            {
                var description = string.IsNullOrWhiteSpace(tool.Description)
                    ? ExtensionsStrings.ExtensionsExtensionToolNoDescription
                    : tool.Description;
                tools.Add(new ExtensionToolViewModel(
                    tool.Name,
                    description,
                    string.IsNullOrWhiteSpace(tool.InputSchemaJson) ? "{}" : tool.InputSchemaJson));
            }

            return tools;
        }
    }

    public bool HasTools => staged.Manifest.Tools.Count > 0;

    public string CommandsText => string.Join(", ", staged.Manifest.Commands.Select(static command => command.Name));

    public bool HasCommands => staged.Manifest.Commands.Count > 0;

    public string SourceHash => staged.SourceHash;

    public string AssemblySha256 => staged.AssemblySha256;

    public string DependencyHash => staged.DependencyHash;

    public string SdkVersion => staged.SdkVersion;

    public string DiagnosticsText => string.Join(Environment.NewLine, staged.Diagnostics.Select(FormatDiagnostic));

    public bool HasDiagnostics => staged.Diagnostics.Count > 0;

    private bool HasErrorDiagnostic
    {
        get
        {
            foreach (var diagnostic in staged.Diagnostics)
            {
                if (string.Equals(diagnostic.Severity, "Error", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }
    }

    /// <summary>A staged draft with compile errors cannot be committed, so approving is not offered.</summary>
    public bool CanApprove => !HasErrorDiagnostic;

    /// <summary>The hashes the commit must echo back, exactly as the card shows them.</summary>
    public StagedPlugin Staged => staged;

    public RelayCommand ApproveCommand { get; }

    public RelayCommand RejectCommand { get; }

    private static string CardIdOf(StagedPlugin staged)
    {
        ArgumentNullException.ThrowIfNull(staged);
        return "extension:" + staged.PluginId;
    }

    private static DateTimeOffset StagedAtOf(StagedPlugin staged) =>
        staged.StagedAt == default ? DateTimeOffset.UtcNow : staged.StagedAt;

    private static string PermissionText(WorkerPermissionSpec permission) =>
        Loc.Instance[permission.Kind switch
        {
            0 => ExtensionsStrings.Keys.ExtensionsPermissionReadFile,
            1 => ExtensionsStrings.Keys.ExtensionsPermissionWriteFile,
            2 => ExtensionsStrings.Keys.ExtensionsPermissionExecuteCommand,
            3 => ExtensionsStrings.Keys.ExtensionsPermissionNetwork,
            4 => ExtensionsStrings.Keys.ExtensionsPermissionDatabase,
            _ => ExtensionsStrings.Keys.ExtensionsPermissionUnknown,
        }] + (string.IsNullOrWhiteSpace(permission.Scope) ? string.Empty : " · " + permission.Scope);

    private static string FormatDiagnostic(WorkerDiagnostic diagnostic)
    {
        var location = diagnostic.Line > 0
            ? " (" + diagnostic.Line.ToString(CultureInfo.InvariantCulture) + ":"
              + diagnostic.Column.ToString(CultureInfo.InvariantCulture) + ")"
            : string.Empty;
        var code = string.IsNullOrWhiteSpace(diagnostic.Code) ? string.Empty : " " + diagnostic.Code;
        return diagnostic.Severity + code + location + ": " + diagnostic.Message;
    }

    private void Approve()
    {
        if (!CanApprove || IsDecided)
        {
            return;
        }

        TryComplete(ApprovalCardOutcome.Allow);
    }

    private void Reject()
    {
        if (IsDecided)
        {
            return;
        }

        TryComplete(ApprovalCardOutcome.Deny);
    }

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(KindText));
        OnPropertyChanged(nameof(PermissionsText));
        OnPropertyChanged(nameof(Tools));
    }
}
