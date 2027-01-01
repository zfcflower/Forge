using CushtyUI;
using CushtyUI.Platform;
using Forge.App.Models;
using Forge.App.UI.Theme;
using Forge.Core.Providers;

using Forge.App.Localization;

namespace Forge.App.UI.Controls;

internal sealed partial class ForgeSettingsWindowApp
{
    private readonly record struct ProviderEditorActions<TMessage>(
        TMessage Cancel,
        TMessage Primary,
        TMessage FormChanged,
        TMessage LayoutChanged,
        TMessage ToggleKeyAsSecret,
        TMessage VertexLocationChanged,
        TMessage DismissDropdown,
        Func<int, TMessage> ToggleDropdown,
        Func<int, TMessage> SelectProtocol)
        where TMessage : struct;

    private AppWindow? _providerEditorWindow;
    private ForgeProviderEditorWindowApp? _providerEditorWindowApp;

    private string ProviderEditorTitle => _isCreatingNewProvider ? Loc.Instance["providers.section.addServer"] : Loc.Instance["providers.row.edit"];

    private string ProviderEditorPrimaryText => _providerTestState switch
    {
        2 => Loc.Instance["automations.settings.editor.save"],
        1 => Loc.Instance["providers.editor.testing"],
        _ => _providerIsAcp ? Loc.Instance["providers.acp.testRefresh"] : Loc.Instance["providers.editor.test"],
    };

    private void RenderProviderEditorContent<TMessage>(
        Ui<TMessage> ui,
        ForgePalette p,
        in ProviderEditorActions<TMessage> actions)
        where TMessage : struct
    {
        var providers = _host?.EditableProviders;
        ui.ForgeTextField(_provNameEditor, string.Empty, label: Loc.Instance["providers.editor.name"], errorText: _provNameError, onChange: actions.LayoutChanged, onSubmit: actions.Primary, id: "provider_editor_name");
        var isCustom = string.Equals(_providerPresetId, ProviderPresets.CustomId, StringComparison.Ordinal) && !_providerIsAcp;
        if (isCustom)
        {
            using (ui.Column(id: "prov_editor_protocol_col").FillWidth().Gap(4f))
            {
                ui.Text(Loc.Instance["providers.editor.protocol"]).FontSize(ForgeMetrics.FontSizeBase).TextColor(p.TextSecondary);
                ui.ForgeDropdown(
                    ProtocolLabels.Value,
                    _providerProtocolIdx,
                    _openDropdownId == 5,
                    actions.ToggleDropdown(5),
                    actions.DismissDropdown,
                    actions.SelectProtocol,
                    ForgeIcons.ChevronDown,
                    ForgeIcons.Check,
                    minWidth: 300f,
                    id: 5);
                ui.Text(Loc.Instance["providers.editor.protocolHint"])
                    .FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted).Wrap();
            }
        }

        if (_providerIsAcp)
        {
            using (ui.Column(id: "prov_editor_acp_col").FillWidth().Gap(4f))
            {
                ui.ForgeTextField(_provAcpCmdEditor, Loc.Instance["providers.acp.placeholderCommand"], label: Loc.Instance["providers.editor.acpCommand"], errorText: _provAcpCommandError, onChange: actions.FormChanged, id: "provider_editor_acp_command");
                ui.Text(Loc.Instance["providers.editor.acpCommandHint"]).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted).Wrap();
                ui.ForgeTextField(_provAcpArgsEditor, string.Empty, label: Loc.Instance["providers.editor.acpArguments"], onChange: actions.FormChanged, id: "provider_editor_acp_arguments");
                ui.ForgeTextArea(_provAcpEnvEditor, string.Empty, label: Loc.Instance["providers.editor.acpEnvironment"], minHeight: 64f, maxHeight: 100f, onChange: actions.FormChanged, id: "provider_editor_acp_environment", mono: true);
                ui.Text(Loc.Instance["providers.editor.acpEnvironmentHint"]).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted).Wrap();
                ui.ForgeTextField(_provAcpDataDirEditor, string.Empty, label: Loc.Instance["providers.editor.acpDataDir"], onChange: actions.FormChanged, id: "provider_editor_acp_data_dir");
                ui.Text(Loc.Instance["providers.editor.acpDataDirHint"]).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted).Wrap();
            }
        }
        else
        {
            using (ui.Column(id: "prov_editor_http_col").FillWidth().Gap(12f))
            {
                ui.ForgeTextField(_provBaseUrlEditor, string.Empty, label: Loc.Instance["providers.editor.baseUrl"], errorText: _provBaseUrlError, readOnly: !isCustom, onChange: actions.FormChanged, onSubmit: actions.Primary, id: "provider_editor_baseurl");
                if (string.Equals(_providerPresetId, ProviderPresets.VertexId, StringComparison.Ordinal))
                {
                    using (ui.Column(id: "prov_editor_vertex_group").FillWidth().Gap(4f))
                    {
                        ui.ForgeTextField(_provVertexProjEditor, string.Empty, label: Loc.Instance["providers.editor.project"], onChange: actions.FormChanged, id: "provider_editor_project");
                        ui.ForgeTextField(_provVertexLocEditor, string.Empty, label: Loc.Instance["providers.editor.location"], onChange: actions.VertexLocationChanged, id: "provider_editor_location");
                        if (_provVertexError.Length > 0)
                        {
                            ui.Text(_provVertexError).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.StatusError).Wrap();
                        }

                        if (_providerLocationHint.Length > 0)
                        {
                            ui.Text(_providerLocationHint).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted).Wrap();
                        }
                    }
                }

                using (ui.Column(id: "prov_editor_max_output_group").FillWidth().Gap(4f))
                {
                    ui.Text(Loc.Instance["providers.editor.maxOutput"]).FontSize(ForgeMetrics.FontSizeBase).TextColor(p.TextSecondary);
                    using (ui.Column(id: "prov_editor_max_output_col").FillWidth().Gap(4f))
                    {
                        ui.ForgeTextField(_provMaxOutEditor, string.Empty, ariaLabel: Loc.Instance["providers.editor.maxOutput"], errorText: _provMaxOutError, onChange: actions.LayoutChanged, onSubmit: actions.Primary, id: "provider_editor_max_output");
                    }

                    ui.Text(Loc.Instance["providers.editor.maxOutputHint"])
                        .FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted).Wrap();
                }

                var showsKey = !IsSubscriptionAuthKind(_providerExistingAuthKind);
                if (showsKey)
                {
                    using (ui.Column(id: "prov_editor_key_col").FillWidth().Gap(6f))
                    {
                        ui.Text(Loc.Instance["providers.editor.secret"]).FontSize(ForgeMetrics.FontSizeBase).TextColor(p.TextSecondary);
                        ui.ForgeCheckbox(Loc.Instance["providers.editor.keyAsSecret"], _providerAuthModeIdx == 0, actions.ToggleKeyAsSecret, ForgeIcons.Check, id: "provider_editor_key_as_secret");
                        if (_providerAuthModeIdx == 0)
                        {
                            var hasStoredSecret = !_isCreatingNewProvider && providers is { Count: > 0 } &&
                                                  _selectedProviderIdx >= 0 && _selectedProviderIdx < providers.Count &&
                                                  providers[_selectedProviderIdx].HasStoredSecret;
                            ui.ForgePasswordField(_provApiKeyEditor, hasStoredSecret ? Loc.Instance["providers.editor.secretStored"] : string.Empty, id: "provider_editor_secret", ariaLabel: Loc.Instance["providers.editor.secret"], onChange: actions.FormChanged, onSubmit: actions.Primary);
                            ui.Text(Loc.Instance["providers.editor.keyHintSecret"]).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted).Wrap();
                        }
                        else
                        {
                            ui.ForgeTextField(_provEnvVarEditor, string.Empty, ariaLabel: Loc.Instance["providers.editor.keyVariable"], errorText: _provKeyError, onChange: actions.FormChanged, id: "provider_editor_envvar");
                            ui.Text(Loc.Instance["providers.editor.keyHintVariable"]).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted).Wrap();
                        }
                    }
                }

                using (ui.Column(id: "prov_editor_headers_group").FillWidth().Gap(4f))
                {
                    ui.ForgeTextArea(_provHeadersEditor, string.Empty, label: Loc.Instance["providers.editor.headers"], minHeight: 64f, maxHeight: 120f, errorText: _provHeadersError, onChange: actions.FormChanged, id: "provider_editor_headers", mono: true);
                    ui.Text(Loc.Instance["providers.editor.headersHint"])
                        .FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted).Wrap();
                }
            }
        }

        if (_providerTestStatus.Length > 0)
        {
            ui.Text(_providerTestStatus).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.StatusSuccess).Wrap();
        }

        if (_providerProblem.Length > 0)
        {
            ui.Text(_providerProblem).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.StatusError).Wrap();
        }
    }

    private ProviderEditorActions<Command> OwnerProviderEditorActions() => new(
        Cancel: CancelProviderEditCommand,
        Primary: ProviderTestOrSaveCommand,
        FormChanged: ProviderFormChangedCommand,
        LayoutChanged: ProviderLayoutChangedCommand,
        ToggleKeyAsSecret: ToggleProviderKeyIsSecretCommand,
        VertexLocationChanged: ProviderVertexLocationChangedCommand,
        DismissDropdown: DismissDropdownCommand,
        ToggleDropdown: ToggleDropdownCommand,
        SelectProtocol: SelectProviderProtocolCommand);

    private void RenderProviderEditorDialog(Ui<Command> ui, ForgePalette p)
    {
        if (!_isEditingProvider || _providerEditorWindowApp is not null)
        {
            return;
        }

        using (ui.BeginForgeDialog(
            ProviderEditorTitle,
            CancelProviderEditCommand,
            ForgeIcons.Close,
            width: 520f,
            id: "provider_editor_dialog"))
        {
            using (ui.BeginForgeDialogBody(maxBodyHeight: 600f))
            {
                using (ui.Column().FillWidth().Gap(12f))
                {
                    RenderProviderEditorContent(ui, p, OwnerProviderEditorActions());
                }
            }

            using (ui.BeginForgeDialogFooter())
            {
                ui.Spacer();
                ui.ForgeButton(Loc.Instance["automations.banner.cancel"], CancelProviderEditCommand, tier: ForgeButtonTier.Outlined, size: ForgeButtonSize.Large, id: "provider_editor_cancel");
                ui.ForgeButton(ProviderEditorPrimaryText, ProviderTestOrSaveCommand, tier: ForgeButtonTier.Primary, size: ForgeButtonSize.Large, disabled: _providerTestState == 1 || _providerSaving, id: "provider_editor_test_or_save");
            }
        }
    }

    private bool TryOpenProviderEditorWindow()
    {
        if (_host is null)
        {
            return false;
        }

        if (_providerEditorWindow is { IsOpen: true } && _providerEditorWindowApp is not null)
        {
            _providerEditorWindow.Raise();
            _providerEditorWindowApp.Invalidate();
            return true;
        }

        var app = new ForgeProviderEditorWindowApp(this);
        try
        {
            var window = OpenWindow(app, new WindowOptions
            {
                Title = app.Title,
                Width = 520,
                SizeToContent = SizeToContent.Height,
                Resizable = false,
                MaxHeight = 720,
                Frame = WindowFrame.Custom,
                Modal = true,
            });
            _providerEditorWindowApp = app;
            _providerEditorWindow = window;
            return true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            app.Dispose();
            return false;
        }
    }

    private void ShowProviderEditorWindow()
    {
        if (!TryOpenProviderEditorWindow())
        {
            _providerEditorWindowApp = null;
            _providerEditorWindow = null;
        }

        Invalidate();
    }

    private void CloseProviderEditorWindowOnly()
    {
        var window = _providerEditorWindow;
        var app = _providerEditorWindowApp;
        _providerEditorWindow = null;
        _providerEditorWindowApp = null;
        app?.MarkOwnerClosing();
        window?.Close();
    }

    private void NotifyProviderEditorWindowClosed(ForgeProviderEditorWindowApp app)
    {
        if (!ReferenceEquals(_providerEditorWindowApp, app))
        {
            return;
        }

        _providerEditorWindowApp = null;
        _providerEditorWindow = null;
        if (_isEditingProvider)
        {
            CancelProviderEditCore();
        }

        if (!_closed)
        {
            Invalidate();
        }
    }

    private sealed partial class ForgeProviderEditorWindowApp : CushtyUI.App, IDisposable
    {
        private readonly ForgeSettingsWindowApp _owner;
        private bool _ownerClosing;

        public ForgeProviderEditorWindowApp(ForgeSettingsWindowApp owner)
        {
            _owner = owner;
            Theme = owner.Theme;
        }

        public string Title => _owner.ProviderEditorTitle;

        public void SyncTheme(global::CushtyUI.Theme theme)
        {
            if (!ReferenceEquals(Theme, theme))
            {
                Theme = theme;
                Invalidate();
            }
        }

        public void SyncTextScale(float scale)
        {
            Context.TextScale = scale;
            Invalidate();
        }

        public void SyncLanguage(string tag)
        {
            Language = tag;
            _owner.RefreshProviderEditorLocalizedState();
            Invalidate();
        }

        public void MarkOwnerClosing() => _ownerClosing = true;

        public void Dispose()
        {
            _ownerClosing = true;
            ForgeFonts.UnregisterWindow(this);
        }

        public override void OnClosed(UiContext ui)
        {
            ForgeFonts.UnregisterWindow(this);
            if (!_ownerClosing)
            {
                _owner.NotifyProviderEditorWindowClosed(this);
            }

            Forge.App.Backend.ForgeNotificationWindowTracker.Untrack(Window);
            base.OnClosed(ui);
        }

        public override void OnWindowChanged(UiContext ui, WindowChanges changes)
        {
            base.OnWindowChanged(ui, changes);
            Forge.App.Backend.ForgeNotificationWindowTracker.Update(Window);
        }

        protected override void Started(UiContext ui)
        {
            base.Started(ui);
            ForgeWindowShell.SuppressTaskbarButtonForOwnedWindow(Window);
            ForgeWindowShell.ApplyWindowIcon(Window);
            ForgeFonts.RegisterWindow(this);
            Forge.App.Backend.ForgeNotificationWindowTracker.Track(Window);
            ui.TextScale = _owner.UiTextScale;
        }

        [Command]
        private void CancelEditor()
        {
            _owner.CancelProviderEditCore();
            Window.Close();
        }

        [Command]
        private async void Primary()
        {
            await _owner.ProviderTestOrSaveAsync().ConfigureAwait(true);
            if (!_owner._isEditingProvider)
            {
                Window.Close();
            }
        }

        [Command]
        private void FormChanged() => _owner.ProviderFormChanged();

        [Command]
        private void LayoutChanged() => _owner.ProviderLayoutChanged();

        [Command]
        private void ToggleKeyAsSecret() => _owner.ToggleProviderKeyIsSecret();

        [Command]
        private void VertexLocationChanged() => _owner.ProviderVertexLocationChanged();

        [Command]
        private void SelectProtocol(int idx) => _owner.SelectProviderProtocol(idx);

        [Command]
        private void ToggleDropdown(int id) => _owner.ToggleDropdown(id);

        [Command]
        private void DismissDropdown() => _owner.DismissDropdown();

        private ProviderEditorActions<Command> Actions() => new(
            Cancel: CancelEditorCommand,
            Primary: PrimaryCommand,
            FormChanged: FormChangedCommand,
            LayoutChanged: LayoutChangedCommand,
            ToggleKeyAsSecret: ToggleKeyAsSecretCommand,
            VertexLocationChanged: VertexLocationChangedCommand,
            DismissDropdown: DismissDropdownCommand,
            ToggleDropdown: ToggleDropdownCommand,
            SelectProtocol: SelectProtocolCommand);

        protected override void Render()
        {
            var ui = CurrentUi;
            var p = ui.Palette();
            WindowTitle(Title);
            Root.Font(ForgeFonts.UiRegular);
            using (Content(Title).Fill(p.WindowBg))
            {
                using (ui.BeginForgeTitleBar())
                {
                    ui.Text(Title).FontSize(ForgeMetrics.FontSizeMd).UiBold().TextColor(p.TextPrimary);
                }

                using (ui.Column().FillWidth().Fill(p.CardBg).Direction(Axis.Column))
                {
                    using (ui.Column().FillWidth().MaxHeight(620f).ScrollY().Scrollbars(ForgeMetrics.ScrollBarSize, gutter: true).Pad(new Edges(16f, 16f, 6f, 16f)))
                    {
                        using (ui.Column().FillWidth().Gap(12f))
                        {
                            _owner.RenderProviderEditorContent(ui, p, Actions());
                        }
                    }

                    using (ui.Row(id: "provider_editor_footer").FillWidth().Fill(p.CardBg).BorderTop(1f, p.Border).Pad(new Edges(16f, 12f, 16f, 12f)).Gap(8f).ItemsCenter())
                    {
                        ui.Spacer();
                        ui.ForgeButton(Loc.Instance["automations.banner.cancel"], CancelEditorCommand, tier: ForgeButtonTier.Outlined, size: ForgeButtonSize.Large, id: "provider_editor_cancel");
                        ui.ForgeButton(_owner.ProviderEditorPrimaryText, PrimaryCommand, tier: ForgeButtonTier.Primary, size: ForgeButtonSize.Large, disabled: _owner._providerTestState == 1 || _owner._providerSaving, id: "provider_editor_test_or_save");
                    }
                }
            }
        }
    }
}
