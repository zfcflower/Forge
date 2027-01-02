using CushtyUI;
using CushtyUI.Platform;
using Forge.Acp;
using Forge.Acp.Protocol;
using Forge.App.Models;

using Forge.App.Localization;
using Forge.App.UI.Theme;

namespace Forge.App.UI.Controls;

internal sealed partial class ForgeSettingsWindowApp
{
    private readonly record struct AcpCatalogActions<TMessage>(
        TMessage SearchChanged,
        TMessage Refresh,
        TMessage Close,
        TMessage ToggleManual,
        TMessage AddManual,
        TMessage UpdateAll,
        Func<int, TMessage> InstallEntry,
        Func<int, TMessage> AddAnother,
        Func<int, TMessage> UseLocal,
        Func<int, TMessage> ProbeConnected,
        Func<int, TMessage> RemoveConnected,
        Func<int, TMessage> OpenAuthLink,
        Func<int, TMessage> AuthAction)
        where TMessage : struct;

    private AppWindow? _acpCatalogWindow;
    private ForgeAcpCatalogWindowApp? _acpCatalogWindowApp;

    private static void RenderAcpDivider<TMessage>(Ui<TMessage> ui, ForgePalette p, int id)
        where TMessage : struct
    {
        ui.Box(id: id).FillWidth().Height(1f).Margin(new Edges(12f, 0f, 12f, 0f)).Fill(p.DividerSubtle);
    }

    private void InvalidateAcpCatalogView()
    {
        if (_acpCatalogWindowApp is { } app)
        {
            app.Invalidate();
        }
        else if (!_closed)
        {
            Invalidate();
        }
    }

    private void RenderAcpCatalogContent<TMessage>(
        Ui<TMessage> ui,
        ForgePalette p,
        in AcpCatalogActions<TMessage> actions)
        where TMessage : struct
    {
        using (ui.Column().FillWidth().Gap(18f))
        {
            ui.Text(Loc.Instance["providers.acp.intro"])
                .FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted).Wrap();

            using (ui.Column(id: "acp_registry_section").FillWidth().Gap(8f))
            {
                using (ui.Row(id: "acp_registry_title_row").FillWidth().Gap(8f).ItemsCenter())
                {
                    ui.Text(Loc.Instance["providers.acp.title"]).FontSize(ForgeMetrics.FontSizeBase).UiBold().TextColor(p.TextPrimary).Grow();
                    if (_acpRegistryCountText.Length > 0)
                    {
                        ui.ForgeGroupBadge(_acpRegistryCountText, ForgeTone.Neutral);
                    }
                }

                ui.ForgeTextField(
                    _acpSearchEditor,
                    Loc.Instance["providers.acp.searchPlaceholder"],
                    onChange: actions.SearchChanged,
                    id: "acp_search");

                using (ui.Column(id: "acp_registry_card").FillWidth().Radius(ForgeMetrics.RadiusLg).Fill(p.SidebarBg).Border(1f, p.Border).Clip())
                {
                    if (_acpRegistryRows.Count == 0)
                    {
                        using (ui.Row().FillWidth().Pad(new Edges(16f, 14f, 16f, 14f)))
                        {
                            ui.Text(_acpRegistryLoading && _acpCuratedEntries.Count > 0 ? Loc.Instance["providers.acp.empty"] : _acpEmptyText)
                                .FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted).Wrap();
                        }
                    }
                    else
                    {
                        for (var i = 0; i < _acpRegistryRows.Count; i++)
                        {
                            if (i > 0)
                            {
                                RenderAcpDivider(ui, p, 7600 + i);
                            }

                            var row = _acpRegistryRows[i];
                            using (ui.Row(id: 8000 + i).FillWidth().Pad(new Edges(12f, 10f, 12f, 10f)).Gap(12f).ItemsCenter())
                            {
                                using (ui.Column(id: 8001 + i).Width(34f).Height(34f).Radius(ForgeMetrics.RadiusMd).Fill(p.SurfaceSubtle).Border(1f, p.Border).ItemsCenter().JustifyCenter().KeepSize())
                                {
                                    if (row.Icon is not null)
                                    {
                                        ui.Image(row.Icon).Size(22f).Fit(ImageFit.Contain).Decorative();
                                    }
                                    else
                                    {
                                        ui.Text(row.Monogram).FontSize(13f).UiBold().TextColor(p.TextSecondary);
                                    }
                                }

                                using (ui.Column().Grow().MinWidth(0f).Gap(4f))
                                {
                                    using (ui.Row(id: 8020 + i).FillWidth().Gap(8f).ItemsCenter())
                                    {
                                        ui.Text(row.Title).FontSize(ForgeMetrics.FontSizeMd).UiBold().TextColor(p.TextPrimary);
                                        ui.ForgeGroupBadge(row.StateText, row.StateTone);
                                    }

                                    if (row.Description.Length > 0)
                                    {
                                        ui.Text(row.Description).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted).Wrap();
                                    }

                                    using (ui.Row(id: 8050 + i).Gap(6f).Wrap().ItemsCenter())
                                    {
                                        ui.ForgeGroupBadge(row.DistText, row.DistTone);
                                        if (row.LocalText.Length > 0)
                                        {
                                            ui.ForgeGroupBadge(row.LocalText, ForgeTone.Brand);
                                        }
                                    }
                                }

                                using (ui.Row(id: 8080 + i).Gap(6f).ItemsCenter())
                                {
                                    if (!row.Connected)
                                    {
                                        var confirmInstall = string.Equals(_acpConfirmUnverifiedKey, row.Entry.Id, StringComparison.Ordinal);
                                        ui.ForgeButton(
                                            confirmInstall ? Loc.Instance["providers.acp.confirmUnverified"] : Loc.Instance["providers.acp.install"],
                                            actions.InstallEntry(i),
                                            tier: ForgeButtonTier.Primary,
                                            size: ForgeButtonSize.Large,
                                            disabled: _acpActionBusy,
                                            id: 8100 + i);
                                        if (row.LocalText.Length > 0)
                                        {
                                            ui.ForgeButton(Loc.Instance["providers.acp.useLocal"], actions.UseLocal(i), tier: ForgeButtonTier.Outlined, size: ForgeButtonSize.Small, disabled: _acpActionBusy, id: 8200 + i);
                                        }
                                    }
                                    else
                                    {
                                        if (row.UpdateAvailable)
                                        {
                                            var confirmUpdate = string.Equals(_acpConfirmUnverifiedKey, row.Entry.Id, StringComparison.Ordinal);
                                            ui.ForgeButton(
                                                confirmUpdate ? Loc.Instance["providers.acp.confirmUnverified"] : Loc.Instance["providers.acp.update"],
                                                actions.InstallEntry(i),
                                                tier: ForgeButtonTier.Primary,
                                                size: ForgeButtonSize.Large,
                                                disabled: _acpActionBusy,
                                                id: 8100 + i);
                                        }

                                        var confirmAnother = string.Equals(_acpConfirmUnverifiedKey, row.Entry.Id + ":add", StringComparison.Ordinal);
                                        ui.ForgeButton(
                                            confirmAnother ? Loc.Instance["providers.acp.confirmUnverified"] : Loc.Instance["providers.acp.addAnother"],
                                            actions.AddAnother(i),
                                            tier: ForgeButtonTier.Outlined,
                                            size: ForgeButtonSize.Small,
                                            disabled: _acpActionBusy,
                                            id: 8300 + i);
                                    }
                                }
                            }
                        }
                    }
                }
            }

            using (ui.Column(id: "acp_connected_section").FillWidth().Gap(8f))
            {
                using (ui.Row(id: "acp_connected_title_row").FillWidth().Gap(8f).ItemsCenter())
                {
                    ui.Text(Loc.Instance["providers.acp.connected"]).FontSize(ForgeMetrics.FontSizeBase).UiBold().TextColor(p.TextPrimary).Grow();
                    if (_acpHasOutdated)
                    {
                        ui.ForgeButton(Loc.Instance["providers.acp.updateAll"], actions.UpdateAll, tier: ForgeButtonTier.Outlined, size: ForgeButtonSize.Small, disabled: _acpActionBusy, id: "acp_update_all");
                    }
                }

                using (ui.Column(id: "acp_connected_card").FillWidth().Radius(ForgeMetrics.RadiusLg).Fill(p.SidebarBg).Border(1f, p.Border).Clip())
                {
                    if (_acpConnectedRows.Count == 0)
                    {
                        using (ui.Row().FillWidth().Pad(new Edges(16f, 14f, 16f, 14f)))
                        {
                            ui.Text(Loc.Instance["providers.acp.connectedEmpty"]).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted).Wrap();
                        }
                    }
                    else
                    {
                        for (var i = 0; i < _acpConnectedRows.Count; i++)
                        {
                            if (i > 0)
                            {
                                RenderAcpDivider(ui, p, 7700 + i);
                            }

                            var row = _acpConnectedRows[i];
                            using (ui.Column(id: 9000 + i).FillWidth().Pad(new Edges(12f, 10f, 12f, 10f)).Gap(4f))
                            {
                                using (ui.Row().FillWidth().Gap(8f).ItemsCenter())
                                {
                                    ui.Text(row.Line).FontSize(ForgeMetrics.FontSizeBase).TextColor(p.TextPrimary).Wrap().Grow();
                                    ui.ForgeButton(Loc.Instance["providers.acp.testRefresh"], actions.ProbeConnected(i), tier: ForgeButtonTier.Outlined, size: ForgeButtonSize.Small, disabled: _acpActionBusy, id: 9100 + i);
                                    ui.ForgeDangerLinkButton(Loc.Instance["providers.acp.remove"], actions.RemoveConnected(i), disabled: _acpActionBusy, id: 9200 + i);
                                }

                                if (row.AuthActions.Count > 0)
                                {
                                    using (ui.Column(id: 9010 + i).FillWidth().Margin(new Edges(0f, 8f, 0f, 0f)).Pad(new Edges(12f, 10f, 12f, 10f)).Radius(ForgeMetrics.RadiusMd).Fill(p.SurfaceSubtle).Border(1f, p.Border).Gap(8f))
                                    {
                                        for (var a = 0; a < row.AuthActions.Count; a++)
                                        {
                                            var action = row.AuthActions[a];
                                            using (ui.Column(id: 9800 + action.ActionIndex).FillWidth().Gap(6f))
                                            {
                                                ui.Text(action.Description).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextSecondary).Wrap();
                                                if (action.Method.Kind == AcpAuthMethodKind.Environment)
                                                {
                                                    if (action.Link.Length > 0)
                                                    {
                                                        ui.ForgeButton(action.Link, actions.OpenAuthLink(action.ActionIndex), tier: ForgeButtonTier.Outlined, size: ForgeButtonSize.Large, id: 9300 + action.ActionIndex);
                                                    }

                                                    for (var v = 0; v < action.Inputs.Count; v++)
                                                    {
                                                        var input = action.Inputs[v];
                                                        if (input.Variable.Secret)
                                                        {
                                                            ui.ForgePasswordField(
                                                                input.Editor,
                                                                input.Variable.Name,
                                                                label: input.Label,
                                                                id: 9400 + action.ActionIndex * 8 + v);
                                                        }
                                                        else
                                                        {
                                                            ui.ForgeTextField(
                                                                input.Editor,
                                                                input.Variable.Name,
                                                                label: input.Label,
                                                                id: 9400 + action.ActionIndex * 8 + v);
                                                        }
                                                    }

                                                    if (action.Inputs.Count > 0)
                                                    {
                                                        using (ui.Row().Gap(6f).ItemsCenter())
                                                        {
                                                            ui.ForgeButton(action.ButtonText, actions.AuthAction(action.ActionIndex), tier: ForgeButtonTier.Primary, size: ForgeButtonSize.Large, disabled: _acpActionBusy, id: 9310 + action.ActionIndex);
                                                        }
                                                    }
                                                }
                                                else if (action.Method.Kind == AcpAuthMethodKind.Agent)
                                                {
                                                    ui.ForgeButton(action.ButtonText, actions.AuthAction(action.ActionIndex), tier: ForgeButtonTier.Primary, size: ForgeButtonSize.Large, disabled: _acpActionBusy, id: 9310 + action.ActionIndex);
                                                }
                                                else
                                                {
                                                    if (action.Link.Length > 0)
                                                    {
                                                        ui.ForgeButton(action.Link, actions.OpenAuthLink(action.ActionIndex), tier: ForgeButtonTier.Outlined, size: ForgeButtonSize.Large, id: 9300 + action.ActionIndex);
                                                    }

                                                    using (ui.Row().Gap(6f).ItemsCenter())
                                                    {
                                                        ui.ForgeButton(action.ButtonText, actions.AuthAction(action.ActionIndex), tier: ForgeButtonTier.Outlined, size: ForgeButtonSize.Small, disabled: _acpActionBusy, id: 9310 + action.ActionIndex);
                                                    }
                                                }
                                            }
                                        }
                                    }
                                }
                            }
                        }
                    }
                }
            }

            using (ui.Column(id: "acp_manual_box").FillWidth().Pad(new Edges(14f, 10f, 14f, 10f)).Radius(10f).Fill(p.SurfaceSubtle).Border(1f, p.Border).Gap(10f))
            {
                using (ui.Row(id: "acp_manual_head", role: Role.Button, label: Loc.Instance["providers.acp.addByCommand"]).FillWidth().Gap(8f).ItemsCenter().Cursor(PointerCursor.Pointer).Focusable(true).FocusRing(true).OnClick(actions.ToggleManual))
                {
                    ui.Icon(_acpManualOpen ? ForgeIcons.ChevronDown : ForgeIcons.ChevronRight).Size(12f).TextColor(p.TextSecondary).Decorative();
                    ui.Text(Loc.Instance["providers.acp.addByCommand"]).FontSize(ForgeMetrics.FontSizeBase).UiBold().TextColor(p.TextPrimary).Grow();
                }

                if (_acpManualOpen)
                {
                    using (ui.Column().FillWidth().Gap(10f).Pad(new Edges(0f, 8f, 0f, 2f)))
                    {
                        using (ui.Grid().FillWidth().Columns(Track.Fr(1f), Track.Fr(1f)).Gap(10f).ItemsStart())
                        {
                            using (ui.Column().Cell(0, 0, 1, 1))
                            {
                                ui.ForgeTextField(_acpManualNameEditor, Loc.Instance["providers.acp.placeholderName"], id: "acp_manual_name");
                            }

                            using (ui.Column().Cell(1, 0, 1, 1))
                            {
                                ui.ForgeTextField(_acpManualCommandEditor, Loc.Instance["providers.acp.placeholderCommand"], id: "acp_manual_command");
                            }
                        }

                        using (ui.Grid().FillWidth().Columns(Track.Fr(1f), Track.Fr(1f)).Gap(10f).ItemsStart())
                        {
                            using (ui.Column().Cell(0, 0, 1, 1))
                            {
                                ui.ForgeTextField(_acpManualArgsEditor, Loc.Instance["providers.acp.placeholderArguments"], id: "acp_manual_args");
                            }

                            using (ui.Column().Cell(1, 0, 1, 1))
                            {
                                ui.ForgeTextField(_acpManualDataDirEditor, Loc.Instance["providers.acp.placeholderDataDir"], id: "acp_manual_datadir");
                            }
                        }

                        ui.ForgeTextArea(_acpManualEnvEditor, Loc.Instance["providers.acp.placeholderEnvironment"], minHeight: 64f, maxHeight: 64f, id: "acp_manual_env");
                        using (ui.Row().Gap(8f).ItemsCenter())
                        {
                            ui.Spacer();
                            ui.ForgeButton(Loc.Instance["providers.acp.addProvider"], actions.AddManual, tier: ForgeButtonTier.Primary, size: ForgeButtonSize.Large, disabled: _acpActionBusy, id: "acp_manual_add");
                        }
                    }
                }
            }
        }
    }

    private void RenderAcpCatalogStatus<TMessage>(Ui<TMessage> ui, ForgePalette p, bool inFooter)
        where TMessage : struct
    {
        if (_acpStatus.Length > 0)
        {
            ui.Text(_acpStatus).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted).Wrap();
        }

        if (_acpStage.Length > 0)
        {
            ui.Text(_acpStage).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted).Wrap();
            if (inFooter)
            {
                if (_acpProgressPercent >= 0)
                {
                    ui.Progress(_acpProgressPercent / 100f).FillWidth().Height(4f).Radius(2f).Label(_acpStage);
                }
                else
                {
                    ui.Progress(color: p.BrandAction).FillWidth().Height(4f).Radius(2f).Label(_acpStage);
                }
            }
        }
    }

    private AcpCatalogActions<Command> OwnerAcpCatalogActions() => new(
        SearchChanged: AcpSearchChangedCommand,
        Refresh: RefreshAcpCatalogCommand,
        Close: ToggleAcpCatalogPanelCommand,
        ToggleManual: ToggleAcpManualCommand,
        AddManual: AddAcpManualCommand,
        UpdateAll: AcpUpdateAllCommand,
        InstallEntry: AcpInstallEntryCommand,
        AddAnother: AcpAddAnotherCommand,
        UseLocal: AcpUseLocalCommand,
        ProbeConnected: AcpProbeConnectedCommand,
        RemoveConnected: AcpRemoveConnectedCommand,
        OpenAuthLink: AcpOpenAuthLinkCommand,
        AuthAction: AcpAuthActionCommand);

    private void RenderAcpCatalogPanel(Ui<Command> ui, ForgePalette p)
    {
        if (!_acpPanelOpen || _acpCatalogWindowApp is not null)
        {
            return;
        }

        using (BeginGroupCard(ui, p, Loc.Instance["providers.acp.title"], "card_prov_acp_cat"))
        {
            using (ui.Column().FillWidth().Pad(new Edges(14f, 10f, 14f, 10f)).Gap(8f))
            {
                RenderAcpCatalogContent(ui, p, OwnerAcpCatalogActions());
                RenderAcpCatalogStatus(ui, p, inFooter: false);
            }
        }
    }

    private bool TryOpenAcpCatalogWindow()
    {
        if (_host is null)
        {
            return false;
        }

        if (_acpCatalogWindow is { IsOpen: true } && _acpCatalogWindowApp is not null)
        {
            _acpCatalogWindow.Raise();
            _acpCatalogWindowApp.Invalidate();
            return true;
        }

        var app = new ForgeAcpCatalogWindowApp(this);
        try
        {
            var window = OpenWindow(app, new WindowOptions
            {
                Title = Loc.Instance["providers.acp.title"],
                Width = 780,
                Height = 680,
                MinWidth = 600,
                MinHeight = 480,
                Resizable = true,
                Frame = WindowFrame.Custom,
                Modal = true,
            });
            _acpCatalogWindowApp = app;
            _acpCatalogWindow = window;
            return true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            app.Dispose();
            return false;
        }
    }

    private void CloseAcpCatalogWindowOnly()
    {
        var window = _acpCatalogWindow;
        var app = _acpCatalogWindowApp;
        _acpCatalogWindow = null;
        _acpCatalogWindowApp = null;
        app?.MarkOwnerClosing();
        window?.Close();
    }

    private void NotifyAcpCatalogWindowClosed(ForgeAcpCatalogWindowApp app)
    {
        if (!ReferenceEquals(_acpCatalogWindowApp, app))
        {
            return;
        }

        _acpCatalogWindowApp = null;
        _acpCatalogWindow = null;
        if (_acpPanelOpen)
        {
            CloseAcpCatalogState();
        }

        if (!_closed)
        {
            Invalidate();
        }
    }

    private sealed partial class ForgeAcpCatalogWindowApp : CushtyUI.App, IDisposable
    {
        private readonly ForgeSettingsWindowApp _owner;
        private bool _ownerClosing;

        public ForgeAcpCatalogWindowApp(ForgeSettingsWindowApp owner)
        {
            _owner = owner;
            Theme = owner.Theme;
        }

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
                _owner.NotifyAcpCatalogWindowClosed(this);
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
        private void SearchChanged() => _owner.AcpSearchChanged();

        [Command]
        private async void RefreshCatalog() => await _owner.RefreshAcpCatalogCoreAsync().ConfigureAwait(true);

        [Command]
        private void CloseCatalog()
        {
            _owner.CloseAcpCatalogState();
            Window.Close();
        }

        [Command]
        private void ToggleManual() => _owner.ToggleAcpManual();

        [Command]
        private async void AddManual() => await _owner.AddAcpManualAsync().ConfigureAwait(true);

        [Command]
        private async void UpdateAll() => await _owner.AcpUpdateAllAsync().ConfigureAwait(true);

        [Command]
        private async void InstallEntry(int index) => await _owner.AcpInstallEntryAsync(index).ConfigureAwait(true);

        [Command]
        private async void AddAnother(int index) => await _owner.AcpAddAnotherAsync(index).ConfigureAwait(true);

        [Command]
        private async void UseLocal(int index) => await _owner.AcpUseLocalAsync(index).ConfigureAwait(true);

        [Command]
        private async void ProbeConnected(int index) => await _owner.AcpProbeConnectedAsync(index).ConfigureAwait(true);

        [Command]
        private void RemoveConnected(int index) => _owner.AcpRemoveConnected(index);

        [Command]
        private void OpenAuthLink(int index) => _owner.AcpOpenAuthLink(index);

        [Command]
        private async void AuthAction(int index) => await _owner.AcpAuthActionAsync(index).ConfigureAwait(true);

        private AcpCatalogActions<Command> Actions() => new(
            SearchChanged: SearchChangedCommand,
            Refresh: RefreshCatalogCommand,
            Close: CloseCatalogCommand,
            ToggleManual: ToggleManualCommand,
            AddManual: AddManualCommand,
            UpdateAll: UpdateAllCommand,
            InstallEntry: InstallEntryCommand,
            AddAnother: AddAnotherCommand,
            UseLocal: UseLocalCommand,
            ProbeConnected: ProbeConnectedCommand,
            RemoveConnected: RemoveConnectedCommand,
            OpenAuthLink: OpenAuthLinkCommand,
            AuthAction: AuthActionCommand);

        protected override void Render()
        {
            ForgeTextContextMenu.BeginRender(this);
            var ui = CurrentUi;
            var p = ui.Palette();
            WindowTitle(Loc.Instance["providers.acp.title"]);
            Root.Font(ForgeFonts.UiRegular);
            using (Content(Loc.Instance["providers.acp.title"]).Fill(p.WindowBg))
            {
                using (ui.BeginForgeTitleBar())
                {
                    ui.Text(Loc.Instance["providers.acp.title"]).FontSize(ForgeMetrics.FontSizeMd).UiBold().TextColor(p.TextPrimary);
                    ui.Spacer();
                    ui.ForgeIconButton(
                        ForgeIcons.Refresh,
                        Loc.Instance["providers.section.refresh"],
                        RefreshCatalogCommand,
                        size: ForgeIconButtonSize.Large,
                        disabled: _owner._acpRegistryLoading || _owner._acpActionBusy,
                        usePrimaryInk: true,
                        tooltip: Loc.Instance["providers.section.refresh"],
                        id: "acp_refresh");
                }

                using (ui.Column().Grow().MinHeight(0f).Fill(p.CardBg).Direction(Axis.Column))
                {
                    using (ui.Column().FillWidth().Grow().MinHeight(0f).ScrollY().Scrollbars(ForgeMetrics.ScrollBarSize, gutter: true).Pad(new Edges(16f, 16f, 6f, 16f)))
                    {
                        _owner.RenderAcpCatalogContent(ui, p, Actions());
                    }

                    using (ui.Row(id: "acp_footer").FillWidth().Fill(p.CardBg).BorderTop(1f, p.Border).Pad(new Edges(16f, 12f, 16f, 12f)).Gap(14f).ItemsCenter())
                    {
                        using (ui.Column(id: "acp_footer_status").Grow().MinWidth(0f).Gap(4f))
                        {
                            _owner.RenderAcpCatalogStatus(ui, p, inFooter: true);
                        }

                        ui.ForgeButton(Loc.Instance["providers.acp.close"], CloseCatalogCommand, tier: ForgeButtonTier.Outlined, size: ForgeButtonSize.Small, id: "acp_close");
                    }
                }

                ForgeTextContextMenu.Render(ui, this);
            }
        }
    }
}
