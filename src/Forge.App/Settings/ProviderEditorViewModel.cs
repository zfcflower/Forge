using System.Text.Json;
using Forge.Abstractions;
using Forge.App.Localization;
using Forge.App.Preferences;
using Forge.App.Providers;
using Forge.App.ViewModels;
using Forge.Core.Providers;

namespace Forge.App.Settings;

/// <summary>Where the add/edit dialog is in its test-then-save flow. Saving is only offered once a test has passed.</summary>
internal enum ProviderTestState
{
    /// <summary>Nothing tested since the last change to the URL or the key; the button tests.</summary>
    Untested,

    /// <summary>A test is running; the button is disabled.</summary>
    Testing,

    /// <summary>The last test passed; the button now saves.</summary>
    Passed,
}

/// <summary>One row of the protocol picker: the wire protocol and the name it goes by in the dialog.</summary>
internal sealed record ProviderProtocolChoice(ProviderProtocol Protocol, string Name);

/// <summary>
/// The shared add/edit dialog: name, base URL and an optional key (or the name of the environment variable it lives in).
/// It owns no window. A test writes a typed key under a <em>draft</em> reference, so the provider's real key is untouched
/// until its settings are saved; the save hands the definition to <c>persist</c> (the page's settings write) and, only when
/// that succeeds, moves the typed key under the real reference. Cancel, Esc and close remove the draft.
/// </summary>
/// <remarks>
/// Models, default model, thinking effort and output limit are not edited here: a provider's models come from its
/// <c>/models</c> answer, and the default model and effort belong to the agents, not to the provider. The wire protocol is
/// a choice only for a custom entry: a built-in vendor's endpoint is what its preset says, and nothing here may move it.
/// </remarks>
internal sealed class ProviderEditorViewModel : NotifyingObject, IDisposable
{
    /// <summary>The thinking effort a provider's definition carries when the dialog creates it; the agents override it.</summary>
    private const ThinkingEffort DefaultThinking = ThinkingEffort.Medium;

    /// <summary>Prefix of the temporary reference a test writes its typed key under; never a real provider's reference.</summary>
    private const string DraftReferencePrefix = "provider-draft:";

    /// <summary>The most a provider's reply cap may be set to; anything larger is a typo, not a window.</summary>
    private const int MaxOutputCeiling = 1_000_000;

    private readonly ProviderServices services;
    private readonly ProviderDefinition? original;
    private readonly IReadOnlyCollection<string> existingIds;
    private readonly ProviderPreset preset;
    private readonly Func<ProviderDefinition, Task<string?>>? persist;
    private readonly int uiThread = Environment.CurrentManagedThreadId;
    private string name = string.Empty;
    private string baseUrl = string.Empty;
    private string project = string.Empty;
    private string location = string.Empty;
    private bool keyIsSecret = true;
    private string keyText = string.Empty;
    private string headersText = string.Empty;
    private decimal? maxOutput;
    private ProviderProtocolChoice selectedProtocol;
    private ProviderTestState testState;
    private IReadOnlyList<string>? testedModels;
    private string? draftId;
    private string? draftReference;
    private int inputVersion;
    private bool abandoned;
    private CancellationTokenSource? testCancellation;
    private string? error;
    private string? status;
    private bool isBusy;
    private InputError? nameError;
    private InputError? baseUrlError;
    private InputError? keyError;
    private string? headersError;
    private bool? vertexError;
    private readonly bool isAcp;
    private string acpCommand = string.Empty;
    private string acpArguments = string.Empty;
    private string acpEnvironment = string.Empty;
    private string acpDataDir = string.Empty;
    private InputError? acpCommandError;

    /// <summary>
    /// Opens the dialog for a new provider (<paramref name="startPreset"/> is the built-in vendor, or the custom entry) or for an
    /// existing one (<paramref name="definition"/>). <paramref name="existingProviderIds"/> keeps a new id unique.
    /// <paramref name="persist"/> writes the definition to the settings and returns the failure to show, or <c>null</c> on
    /// success; without it a save only raises <see cref="Saved"/>.
    /// </summary>
    public ProviderEditorViewModel(
        ProviderServices services,
        ProviderDefinition? definition,
        ProviderPreset? startPreset = null,
        IReadOnlyCollection<string>? existingProviderIds = null,
        Func<ProviderDefinition, Task<string?>>? persist = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        this.services = services;
        original = definition;
        Loc.Instance.LanguageChanged += OnLanguageChanged;
        existingIds = existingProviderIds ?? [];
        this.persist = persist;

        if (definition is null)
        {
            preset = startPreset ?? ProviderPresets.Custom;
            name = IsCustom ? string.Empty : preset.DisplayName;
            baseUrl = preset.BaseUrl;
            keyIsSecret = true;
            testState = ProviderTestState.Untested;
        }
        else
        {
            preset = ProviderPresets.FindOrDefault(definition.PresetId);
            isAcp = definition.IsAcp;
            name = definition.DisplayName;
            baseUrl = definition.BaseUrl;
            project = definition.Project ?? string.Empty;
            location = definition.Location ?? string.Empty;
            // An environment variable on the definition means the key lives there; otherwise it is the stored secret.
            keyIsSecret = definition.EnvironmentVariable is null;
            keyText = definition.EnvironmentVariable ?? string.Empty;
            headersText = FormatHeaders(definition.Headers);
            maxOutput = definition.MaxOutputTokens;
            testedModels = definition.Models;
            if (isAcp)
            {
                var config = definition.Acp ?? AcpProviderConfig.Empty;
                acpCommand = config.Command;
                acpArguments = FormatArguments(config.Arguments);
                acpEnvironment = FormatEnvironment(config.Environment);
                acpDataDir = config.DataDirectory ?? string.Empty;
            }

            // Editing a provider that already works: saving needs no re-test until the URL or the key changes.
            testState = ProviderTestState.Passed;
        }

        // The picker opens on what the entry already speaks: an edited custom provider keeps the protocol it was saved with,
        // a fresh one starts from its preset (OpenAI-compatible for the custom entry).
        ProtocolChoices =
        [
            new(ProviderProtocol.OpenAiCompatible, ProviderStrings.ProvidersProtocolOpenaiCompatible),
            new(ProviderProtocol.Anthropic, ProviderStrings.ProvidersProtocolAnthropic),
            new(ProviderProtocol.OpenAiResponses, ProviderStrings.ProvidersProtocolOpenaiResponses),
            new(ProviderProtocol.GoogleGemini, ProviderStrings.ProvidersProtocolGoogleGemini),
        ];
        // An ACP provider has no wire protocol to pick: the first choice only fills the (hidden) picker's selection.
        selectedProtocol = isAcp
            ? ProtocolChoices[0]
            : ProtocolChoices.First(choice => choice.Protocol == (definition?.Protocol ?? preset.Protocol));

        TestOrSaveCommand = new AsyncRelayCommand(_ => TestOrSaveAsync(), () => !IsBusy);
        CancelCommand = new RelayCommand(() => Cancelled?.Invoke(this, EventArgs.Empty));
    }

    /// <summary>Raised when the definition has been persisted (or there is no persister); the window closes with it.</summary>
    public event EventHandler<ProviderDefinition>? Saved;

    /// <summary>Raised when the user cancels; the window closes with nothing.</summary>
    public event EventHandler? Cancelled;

    public bool IsNew => original is null;

    public bool IsCustom => preset.Id == ProviderPresets.CustomId;

    /// <summary>True when editing a loop-owning ACP provider: the form shows command, arguments, environment and data directory instead of the HTTP fields.</summary>
    public bool IsAcp => isAcp;

    /// <summary>The HTTP-only fields (base URL, protocol, key, headers, output cap): hidden for an ACP provider.</summary>
    public bool ShowsHttpFields => !isAcp;

    /// <summary>Only a custom provider's address is typed; a built-in one comes from its preset and is shown read-only.</summary>
    public bool CanEditBaseUrl => IsCustom && !isAcp;

    /// <summary>
    /// Only a custom provider chooses its wire protocol. A built-in vendor's preset names the one its endpoint speaks, and a
    /// picker there would invite an entry that cannot reach the vendor at all.
    /// </summary>
    public bool CanChooseProtocol => IsCustom && !isAcp;

    public string ProtocolLabel => ProviderStrings.ProvidersEditorProtocol;

    public string ProtocolHint => ProviderStrings.ProvidersEditorProtocolHint;

    /// <summary>The four protocols this build speaks, in the order the picker offers them.</summary>
    public IReadOnlyList<ProviderProtocolChoice> ProtocolChoices { get; }

    /// <summary>The chosen protocol's row. Changing it is a change of endpoint, so it invalidates a passing test like the URL does.</summary>
    public ProviderProtocolChoice SelectedProtocol
    {
        get => selectedProtocol;
        set
        {
            if (value is null || !Set(ref selectedProtocol, value))
            {
                return;
            }

            MarkUntested();
        }
    }

    /// <summary>Whether the dialog asks for a key at all: a sign-in provider has none to type.</summary>
    public bool ShowsKey => !isAcp && (original?.CredentialKind ?? ProviderCredentialKind.ApiKey) == ProviderCredentialKind.ApiKey;

    public string Title => IsNew ? ProviderStrings.ProvidersEditorNew : ProviderStrings.ProvidersEditorEdit;

    public string NameLabel => ProviderStrings.ProvidersEditorName;

    public string BaseUrlLabel => ProviderStrings.ProvidersEditorBaseUrl;

    public string KeyLabel => ProviderStrings.ProvidersEditorSecret;

    public string HeadersLabel => ProviderStrings.ProvidersEditorHeaders;

    public string HeadersHint => ProviderStrings.ProvidersEditorHeadersHint;

    public string MaxOutputLabel => ProviderStrings.ProvidersEditorMaxOutput;

    public string MaxOutputHint => ProviderStrings.ProvidersEditorMaxOutputHint;

    public string KeyAsSecretText => ProviderStrings.ProvidersEditorKeyAsSecret;

    public string KeyVariableLabel => ProviderStrings.ProvidersEditorKeyVariable;

    public string KeyHint => keyIsSecret ? ProviderStrings.ProvidersEditorKeyHintSecret : ProviderStrings.ProvidersEditorKeyHintVariable;

    public string KeyPlaceholder => HasStoredKey && keyIsSecret
        ? ProviderStrings.ProvidersEditorSecretStored
        : string.Empty;

    public string CancelText => ProviderStrings.ProvidersEditorCancel;

    public string SaveText => ProviderStrings.ProvidersEditorSave;

    public static string TestText => ProviderStrings.ProvidersEditorTest;

    public static string TestingText => ProviderStrings.ProvidersEditorTesting;

    /// <summary>The footer's right-hand button: the test before a pass, the save after it.</summary>
    public string TestOrSaveText => testState switch
    {
        ProviderTestState.Passed => SaveText,
        ProviderTestState.Testing => TestingText,
        _ => isAcp ? ProviderStrings.ProvidersEditorAcpTest : TestText,
    };

    public AsyncRelayCommand TestOrSaveCommand { get; }

    public RelayCommand CancelCommand { get; }

    public string Name
    {
        get => name;
        set
        {
            if (Set(ref name, value ?? string.Empty))
            {
                RevalidateName();
            }
        }
    }

    /// <summary>Changing the address invalidates a passing test: the answer was for the old endpoint.</summary>
    public string BaseUrl
    {
        get => baseUrl;
        set
        {
            if (Set(ref baseUrl, value ?? string.Empty))
            {
                RevalidateBaseUrl();
                MarkUntested();
            }
        }
    }

    /// <summary>
    /// Whether the dialog asks for a Google Cloud project and region. Only a Vertex AI entry has them: the Gemini API
    /// addresses its endpoint by base URL alone, and every other vendor has no such notion.
    /// </summary>
    public bool ShowsVertex => !isAcp && string.Equals(preset.Id, ProviderPresets.VertexId, StringComparison.Ordinal);

    public string AcpCommandLabel => ProviderStrings.ProvidersEditorAcpCommand;

    public string AcpCommandHint => ProviderStrings.ProvidersEditorAcpCommandHint;

    public string AcpArgumentsLabel => ProviderStrings.ProvidersEditorAcpArguments;

    public string AcpEnvironmentLabel => ProviderStrings.ProvidersEditorAcpEnvironment;

    public string AcpEnvironmentHint => ProviderStrings.ProvidersEditorAcpEnvironmentHint;

    public string AcpDataDirLabel => ProviderStrings.ProvidersEditorAcpDataDir;

    public string AcpDataDirHint => ProviderStrings.ProvidersEditorAcpDataDirHint;

    /// <summary>The ACP agent's command: required, and changing it invalidates a passing probe like a URL change.</summary>
    public string AcpCommand
    {
        get => acpCommand;
        set
        {
            if (Set(ref acpCommand, value ?? string.Empty))
            {
                RevalidateAcpCommand();
                MarkUntested();
            }
        }
    }

    public string AcpArguments
    {
        get => acpArguments;
        set
        {
            if (Set(ref acpArguments, value ?? string.Empty))
            {
                MarkUntested();
            }
        }
    }

    public string AcpEnvironment
    {
        get => acpEnvironment;
        set
        {
            if (Set(ref acpEnvironment, value ?? string.Empty))
            {
                MarkUntested();
            }
        }
    }

    public string AcpDataDir
    {
        get => acpDataDir;
        set
        {
            if (Set(ref acpDataDir, value ?? string.Empty))
            {
                MarkUntested();
            }
        }
    }

    public string? AcpCommandError => acpCommandError is null ? null : InputValidationStrings.Describe(acpCommandError);

    public bool HasAcpCommandError => acpCommandError is not null;

    public string ProjectLabel => ProviderStrings.ProvidersEditorProject;

    public string LocationLabel => ProviderStrings.ProvidersEditorLocation;

    public string LocationHint => ProviderStrings.ProvidersEditorLocationHint(
        GoogleEndpoints.TryHost(Location, out var host) ? host : "—");

    /// <summary>The Google Cloud project a Vertex AI entry bills to; empty everywhere else.</summary>
    public string Project
    {
        get => project;
        set
        {
            if (Set(ref project, value ?? string.Empty))
            {
                MarkUntested();
            }
        }
    }

    /// <summary>
    /// The region a Vertex AI entry's endpoints live in. It decides the host the request goes to, so changing it invalidates
    /// a passing test exactly as changing the URL does.
    /// </summary>
    public string Location
    {
        get => location;
        set
        {
            if (Set(ref location, value ?? string.Empty))
            {
                OnPropertyChanged(nameof(LocationHint));
                MarkUntested();
            }
        }
    }

    /// <summary>
    /// True when the key box holds the key itself (stored encrypted); false when it holds an environment variable's name.
    /// Switching the mode clears the box, except that the variable name starts from the vendor's own variable.
    /// </summary>
    public bool KeyIsSecret
    {
        get => keyIsSecret;
        set
        {
            if (!Set(ref keyIsSecret, value))
            {
                return;
            }

            keyText = value ? string.Empty : preset.EnvironmentVariable ?? string.Empty;
            OnPropertyChanged(nameof(KeyText));
            OnPropertyChanged(nameof(KeyHint));
            OnPropertyChanged(nameof(KeyPlaceholder));
            RevalidateKey();
            MarkUntested();
        }
    }

    /// <summary>The key itself in secret mode, or the environment variable's name otherwise; both are the same box.</summary>
    public string KeyText
    {
        get => keyText;
        set
        {
            if (Set(ref keyText, value ?? string.Empty))
            {
                RevalidateKey();
                MarkUntested();
            }
        }
    }

    /// <summary>
    /// Extra request headers, one <c>Name: Value</c> per line; blank lines are ignored. A gateway may need them (OpenCode's
    /// <c>x-opencode-session: {session}</c>), so a change invalidates the last test like the URL does.
    /// </summary>
    public string HeadersText
    {
        get => headersText;
        set
        {
            if (Set(ref headersText, value ?? string.Empty))
            {
                RevalidateHeaders();
                MarkUntested();
            }
        }
    }

    /// <summary>Whether a key is already stored for this provider (the box then keeps the old key when left empty).</summary>
    public bool HasStoredKey => original?.SecretReference is { Length: > 0 } reference && services.Secrets.Has(reference);

    public bool IsBusy => isBusy;

    public ProviderTestState TestState => testState;

    /// <summary>The line under the fields: the test's success and the model count it fetched, or nothing.</summary>
    public string? Status
    {
        get => status;
        private set => SetAndNotify(ref status, value, nameof(HasStatus));
    }

    public bool HasStatus => Status is { Length: > 0 };

    /// <summary>The validation, test or save failure, shown above the footer.</summary>
    public string? Error
    {
        get => error;
        private set => SetAndNotify(ref error, value, nameof(HasError));
    }

    public bool HasError => Error is { Length: > 0 };

    /// <summary>Inline messages for the fields that have a rule; a null message means the field is acceptable.</summary>
    public string? NameError => nameError is null ? null : InputValidationStrings.Describe(nameError);

    public bool HasNameError => nameError is not null;

    public string? BaseUrlError => baseUrlError is null ? null : InputValidationStrings.Describe(baseUrlError);

    public bool HasBaseUrlError => baseUrlError is not null;

    public string? KeyError => keyError is null ? null : InputValidationStrings.Describe(keyError);

    public bool HasKeyError => keyError is not null;

    public string? HeadersError => headersError;

    public bool HasHeadersError => headersError is { Length: > 0 };

    /// <summary>The sentence under the project and region boxes when a Vertex entry is missing one of them.</summary>
    public string? VertexError => vertexError is null ? null : ProviderStrings.ProvidersEditorVertexRequired;

    public bool HasVertexError => vertexError is true;

    /// <summary>
    /// The largest single reply this provider's models accept, in tokens; empty means unknown, which makes compaction reserve
    /// 20% of the window instead. It is also the request's <c>max_tokens</c>, so a wrong value truncates replies or wastes input
    /// - which is why the field's bounds are the rule and why there is no error state left: a number field refuses a value
    /// outside <see cref="MinMaxOutputBound"/>/<see cref="MaxMaxOutputBound"/> and an empty box is the documented "unknown",
    /// so the box cannot hold anything this dialog would have to reject.
    /// </summary>
    public decimal? MaxOutput
    {
        get => maxOutput;
        set => Set(ref maxOutput, IntegerField.Of(value));
    }

    /// <summary>The bounds as the number field takes them (<c>Minimum</c>/<c>Maximum</c> are <c>decimal</c>); the ceiling is a
    /// typo guard, not a window.</summary>
    public static decimal MinMaxOutputBound => 1;

    public static decimal MaxMaxOutputBound => MaxOutputCeiling;

    private void RevalidateName()
    {
        if (nameError is not null)
        {
            SetError(ref nameError, InputRules.ValidateRequired(Name), nameof(NameError), nameof(HasNameError));
        }
    }

    private void RevalidateAcpCommand()
    {
        if (acpCommandError is not null)
        {
            SetError(ref acpCommandError, InputRules.ValidateRequired(AcpCommand), nameof(AcpCommandError), nameof(HasAcpCommandError));
        }
    }

    private void RevalidateBaseUrl()
    {
        if (baseUrlError is not null)
        {
            SetError(ref baseUrlError, InputRules.ValidateAbsoluteHttpUrl(BaseUrl), nameof(BaseUrlError), nameof(HasBaseUrlError));
        }
    }

    private void RevalidateKey()
    {
        if (keyError is not null)
        {
            SetError(
                ref keyError,
                ShowsKey && !KeyIsSecret ? InputRules.ValidateEnvironmentVariable(KeyText) : null,
                nameof(KeyError),
                nameof(HasKeyError));
        }
    }

    private void RevalidateHeaders()
    {
        if (headersError is not null)
        {
            SetHeadersError(TryParseHeaders(HeadersText, out _, out var badLine)
                ? null
                : ProviderStrings.ProvidersEditorHeadersInvalid(badLine));
        }
    }

    private void SetError(ref InputError? field, InputError? value, string errorName, string hasErrorName)
    {
        if (Nullable.Equals(field, value))
        {
            return;
        }

        field = value;
        OnPropertyChanged(errorName);
        OnPropertyChanged(hasErrorName);
    }

    private void SetVertexError(bool value)
    {
        if (Nullable.Equals(vertexError, value))
        {
            return;
        }

        vertexError = value;
        OnPropertyChanged(nameof(VertexError));
        OnPropertyChanged(nameof(HasVertexError));
    }

    private void SetHeadersError(string? value)
    {
        if (string.Equals(headersError, value, StringComparison.Ordinal))
        {
            return;
        }

        headersError = value;
        OnPropertyChanged(nameof(HeadersError));
        OnPropertyChanged(nameof(HasHeadersError));
    }

    /// <summary>
    /// Validates the form and builds the definition; <c>null</c> when something is wrong (<see cref="Error"/> says what).
    /// The key itself is never part of the definition — only the reference it is stored under.
    /// </summary>
    public ProviderDefinition? TryBuild()
    {
        if (isAcp)
        {
            return TryBuildAcp();
        }

        var trimmedName = Name.Trim();
        var url = BaseUrl.Trim();
        var variable = KeyText.Trim();
        SetError(ref nameError, InputRules.ValidateRequired(trimmedName), nameof(NameError), nameof(HasNameError));
        SetError(ref baseUrlError, InputRules.ValidateAbsoluteHttpUrl(url), nameof(BaseUrlError), nameof(HasBaseUrlError));
        SetError(
            ref keyError,
            ShowsKey && !KeyIsSecret ? InputRules.ValidateEnvironmentVariable(variable) : null,
            nameof(KeyError),
            nameof(HasKeyError));

        var headersOk = TryParseHeaders(HeadersText, out var headers, out var badLine);
        SetHeadersError(headersOk ? null : ProviderStrings.ProvidersEditorHeadersInvalid(badLine));
        SetVertexError(ShowsVertex && (string.IsNullOrWhiteSpace(Project) || string.IsNullOrWhiteSpace(Location)));
        if (nameError is not null
            || baseUrlError is not null
            || keyError is not null
            || headersError is not null
            || vertexError is true)
        {
            Error = null;
            return null;
        }

        Error = null;
        // The id is fixed at the first build: the key is stored under it, so a later rename must not orphan that key.
        var id = original?.Id ?? (draftId ??= ProviderIdentity.Unique(ProviderIdentity.Slug(trimmedName), existingIds));
        // This dialog is the key way in, so it names that kind rather than following the preset's sign-in priority: a preset
        // that also signs in (OpenAI, GitHub Copilot) still creates a key provider here, on the key endpoint. A sign-in is the
        // login dialog's job.
        var basis = original ?? ProviderDefinition.FromPreset(preset, id, credentialKind: ProviderCredentialKind.ApiKey);
        var kind = basis.CredentialKind;
        var models = testedModels ?? original?.Models ?? basis.Models;
        var remembered = original?.DefaultModel ?? string.Empty;
        var defaultModel = remembered.Length > 0 && models.Contains(remembered, StringComparer.Ordinal)
            ? remembered
            : models.Count > 0 ? models[0] : string.Empty;

        return basis with
        {
            DisplayName = trimmedName,
            Protocol = IsCustom ? selectedProtocol.Protocol : basis.Protocol,
            BaseUrl = url,
            EnvironmentVariable = ShowsKey ? (KeyIsSecret ? null : variable) : basis.EnvironmentVariable,
            SecretReference = kind == ProviderCredentialKind.ApiKey ? "provider:" + id : basis.SecretReference,
            Models = [.. models],
            DefaultModel = defaultModel,
            Thinking = original?.Thinking ?? DefaultThinking,
            Headers = headers,
            Project = ShowsVertex ? Project.Trim() : basis.Project,
            Location = ShowsVertex ? Location.Trim() : basis.Location,
            MaxOutputTokens = (int?)maxOutput,
        };
    }

    /// <summary>
    /// Builds an ACP provider: only the name, command, arguments, environment and data directory are editable (the agent id
    /// and version stay as the catalogue entry or the last save recorded), and the probed model list is kept.
    /// </summary>
    private ProviderDefinition? TryBuildAcp()
    {
        var trimmedName = Name.Trim();
        var commandText = AcpCommand.Trim();
        SetError(ref nameError, InputRules.ValidateRequired(trimmedName), nameof(NameError), nameof(HasNameError));
        SetError(ref acpCommandError, InputRules.ValidateRequired(commandText), nameof(AcpCommandError), nameof(HasAcpCommandError));
        if (nameError is not null || acpCommandError is not null)
        {
            Error = null;
            return null;
        }

        Error = null;
        var basis = original!;
        var models = testedModels ?? basis.Models;
        var remembered = basis.DefaultModel;
        var defaultModel = remembered.Length > 0 && models.Contains(remembered, StringComparer.Ordinal)
            ? remembered
            : models.Count > 0 ? models[0] : string.Empty;
        return basis with
        {
            DisplayName = trimmedName,
            Models = [.. models],
            DefaultModel = defaultModel,
            Acp = new AcpProviderConfig(
                commandText,
                AcpDefinitions.ParseArguments(AcpArguments),
                AcpDefinitions.ParseEnvironment(AcpEnvironment),
                string.IsNullOrWhiteSpace(AcpDataDir) ? null : AcpDataDir.Trim(),
                basis.Acp?.AgentId,
                basis.Acp?.AgentVersion),
        };
    }

    /// <summary>
    /// Reads the header box: each non-blank line is <c>Name: Value</c>, split at the first colon; a later line of the same name
    /// wins. A line without a colon, with an empty side or with whitespace in the name fails with its 1-based number.
    /// </summary>
    internal static bool TryParseHeaders(string text, out Dictionary<string, string> headers, out int badLine)
    {
        headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        badLine = 0;
        var number = 0;
        foreach (var raw in text.AsSpan().EnumerateLines())
        {
            number++;
            var line = raw.Trim();
            if (line.IsEmpty)
            {
                continue;
            }

            var colon = line.IndexOf(':');
            var headerName = colon > 0 ? line[..colon].Trim() : default;
            var value = colon > 0 ? line[(colon + 1)..].Trim() : default;
            if (headerName.IsEmpty || value.IsEmpty || headerName.ContainsAnyWhiteSpace())
            {
                badLine = number;
                headers.Clear();
                return false;
            }

            headers[headerName.ToString()] = value.ToString();
        }

        return true;
    }

    private static string FormatHeaders(IReadOnlyDictionary<string, string> headers) =>
        string.Join(Environment.NewLine, headers.Select(pair => pair.Key + ": " + pair.Value));

    /// <summary>Arguments one per line back as a command line: words with spaces or quotes are double-quoted (undoes <see cref="AcpDefinitions.ParseArguments"/>).</summary>
    private static string FormatArguments(IReadOnlyList<string> arguments) =>
        string.Join(" ", arguments.Select(static argument =>
            argument.Length > 0 && argument.IndexOfAny([' ', '\t', '"', '\'']) < 0
                ? argument
                : "\"" + argument + "\""));

    /// <summary>The agent environment as <c>KEY=VALUE</c> lines, one per variable (undoes <see cref="AcpDefinitions.ParseEnvironment"/>).</summary>
    private static string FormatEnvironment(IReadOnlyDictionary<string, string?> environment) =>
        string.Join(Environment.NewLine, environment.Select(static pair => pair.Key + "=" + (pair.Value ?? string.Empty)));

    /// <summary>Detaches the language subscription; the window calls this on every close, saved or not.</summary>
    public void Dispose() => Loc.Instance.LanguageChanged -= OnLanguageChanged;

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        if (Environment.CurrentManagedThreadId != uiThread)
        {
            return;
        }

        OnPropertyChanged(nameof(NameError));
        OnPropertyChanged(nameof(HasNameError));
        OnPropertyChanged(nameof(AcpCommandError));
        OnPropertyChanged(nameof(HasAcpCommandError));
        OnPropertyChanged(nameof(BaseUrlError));
        OnPropertyChanged(nameof(HasBaseUrlError));
        OnPropertyChanged(nameof(KeyError));
        OnPropertyChanged(nameof(HasKeyError));
        OnPropertyChanged(nameof(VertexError));
        OnPropertyChanged(nameof(LocationHint));
        if (headersError is not null)
        {
            RevalidateHeaders();
        }
    }

    /// <summary>The first button: test when nothing has passed, save when the last test passed.</summary>
    internal async Task TestOrSaveAsync()
    {
        if (testState != ProviderTestState.Passed)
        {
            await TestAsync().ConfigureAwait(true);
            return;
        }

        if (TryBuild() is not { } definition)
        {
            return;
        }

        var typed = KeyText.Trim();
        isBusy = true;
        RaiseTestState();
        try
        {
            // Settings first: only a definition that was written may receive the key, so a refused write keeps the old one.
            var failure = persist is null ? null : await persist(definition).ConfigureAwait(true);
            if (failure is not null)
            {
                Error = failure;
                return;
            }

            await CommitKeyAsync(definition, typed).ConfigureAwait(true);
            Saved?.Invoke(this, definition);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            Error = exception.Message;
        }
        finally
        {
            isBusy = false;
            RaiseTestState();
        }
    }

    /// <summary>
    /// Runs the connection test against the typed values: <c>GET /models</c> where the preset can list models, otherwise one
    /// tiny turn (Anthropic-protocol vendors have no listing this app can rely on); an ACP provider runs its probe session.
    /// A pass records the fetched models. A result that arrives after the URL or the key changed, or after the dialog closed,
    /// is discarded.
    /// </summary>
    private async Task TestAsync()
    {
        if (TryBuild() is not { } definition)
        {
            return;
        }

        var version = inputVersion;
        testCancellation?.Cancel();
        testCancellation = new CancellationTokenSource();
        var token = testCancellation.Token;
        isBusy = true;
        testState = ProviderTestState.Testing;
        RaiseTestState();
        Error = null;
        Status = null;
        try
        {
            if (isAcp)
            {
                // 「测试/刷新模型」 on an ACP provider: one probe session reads the agent's configOptions and closes; no
                // model is probed one by one and no FORGE key is written (forge-app-settings R9).
                var probed = await services.ProbeAcpDefinitionAsync(definition.Id, definition, token).ConfigureAwait(true);
                if (version == inputVersion && !abandoned)
                {
                    if (probed.Ok)
                    {
                        testedModels = probed.Models;
                        Status = ProviderStrings.ProvidersEditorAcpTestPassed(
                            TextFormat.Number(probed.Models.Count),
                            string.IsNullOrWhiteSpace(definition.Acp?.AgentVersion)
                                ? ProviderStrings.ProvidersEditorAcpVersionUnknown
                                : definition.Acp!.AgentVersion!);
                        testState = ProviderTestState.Passed;
                    }
                    else
                    {
                        Error = probed.LoginRequired
                            ? probed.Error + " " + ProviderStrings.ProvidersAcpLoginHint
                            : probed.Error;
                    }
                }

                return;
            }

            var testReference = await WriteDraftKeyAsync(definition).ConfigureAwait(true);
            var transient = services.CreateTransient(definition with { SecretReference = testReference });
            if (preset.SupportsModelListing)
            {
                var list = await services.RefreshModelsAsync(transient, token).ConfigureAwait(true);
                if (version == inputVersion && !abandoned)
                {
                    testedModels = list.Ids;
                    Status = ProviderStrings.ProvidersEditorTestPassed(TextFormat.Number(list.Ids.Count));
                    testState = ProviderTestState.Passed;
                }
            }
            else
            {
                await services.VerifyChatAsync(transient, token).ConfigureAwait(true);
                if (version == inputVersion && !abandoned)
                {
                    testedModels = definition.Models;
                    Status = ProviderStrings.ProvidersEditorTestPassedNoList;
                    testState = ProviderTestState.Passed;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Closed or superseded by a newer test: nothing to report.
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            if (version == inputVersion && !abandoned)
            {
                Error = exception.Message;
            }
        }
        finally
        {
            if (version == inputVersion && testState == ProviderTestState.Testing)
            {
                testState = ProviderTestState.Untested;
            }

            testCancellation?.Dispose();
            testCancellation = null;
            isBusy = false;
            RaiseTestState();
            if (abandoned)
            {
                _ = RemoveDraftAsync();
            }
        }
    }

    /// <summary>
    /// Called when the dialog closes without a save (Cancel, Esc, the title-bar close button): an in-flight test is cancelled
    /// and the draft key is removed. A real key is never touched, because a draft is the only thing a test writes.
    /// </summary>
    public async Task AbandonAsync()
    {
        abandoned = true;
        try
        {
            testCancellation?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The test finished and disposed its source between the read and the cancel.
        }

        await RemoveDraftAsync().ConfigureAwait(true);
    }

    /// <summary>
    /// Writes the typed key under a draft reference. Empty or variable mode writes nothing; the provider's own reference
    /// (its stored key, if any) is used instead.
    /// </summary>
    private async Task<string?> WriteDraftKeyAsync(ProviderDefinition definition)
    {
        var typed = KeyText.Trim();
        if (!ShowsKey || !KeyIsSecret || typed.Length == 0 || definition.SecretReference is null)
        {
            return definition.SecretReference;
        }

        var reference = DraftReferencePrefix + definition.Id;
        await Task.Run(() => services.Secrets.Set(reference, typed)).ConfigureAwait(true);
        draftReference = reference;
        return reference;
    }

    /// <summary>After a successful save: the typed key moves under the provider's real reference, and the draft is removed.</summary>
    private async Task CommitKeyAsync(ProviderDefinition saved, string typed)
    {
        if (ShowsKey && KeyIsSecret && typed.Length > 0 && saved.SecretReference is { Length: > 0 } reference)
        {
            await Task.Run(() => services.Secrets.Set(reference, typed)).ConfigureAwait(true);
        }

        await RemoveDraftAsync().ConfigureAwait(true);
    }

    private async Task RemoveDraftAsync()
    {
        if (draftReference is not { } reference)
        {
            return;
        }

        draftReference = null;
        try
        {
            await Task.Run(() => services.Secrets.Remove(reference)).ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Error = exception.Message;
        }
    }

    /// <summary>Any change to the address or the key makes the last test's answer stale, so the save is offered again only after a new test.</summary>
    private void MarkUntested()
    {
        inputVersion++;
        if (testState == ProviderTestState.Untested)
        {
            return;
        }

        testState = ProviderTestState.Untested;
        testedModels = original?.Models;
        Status = null;
        RaiseTestState();
    }

    private void RaiseTestState()
    {
        OnPropertyChanged(nameof(TestState));
        OnPropertyChanged(nameof(TestOrSaveText));
        OnPropertyChanged(nameof(IsBusy));
        TestOrSaveCommand.NotifyCanExecuteChanged();
    }
}
