using CushtyUI;
using CushtyUI.Platform;
using Forge.Abstractions;
using Forge.App.Models;

using Forge.App.Localization;
using Forge.App.UI.Theme;

namespace Forge.App.UI.Controls;

internal sealed partial class ForgeSettingsWindowApp
{
    private readonly record struct AutomationEditorActions<TMessage>(
        TMessage Cancel,
        TMessage Save,
        TMessage ToggleEnabled,
        TMessage ToggleReadOnly,
        TMessage ToggleCatchUp,
        TMessage AddTrigger,
        TMessage PreviewChanged,
        TMessage DismissDropdown,
        Func<int, TMessage> ToggleDropdown,
        Func<int, TMessage> RemoveTrigger,
        Func<int, TMessage> ToggleTriggerDay,
        Func<int, TMessage> CommitTriggerNumber,
        Func<int, TMessage> SelectAction,
        Func<int, TMessage> SelectPlacement,
        Func<int, TMessage> SelectProject,
        Func<int, TMessage> SelectSession,
        Func<int, int, TMessage> SelectTriggerKind)
        where TMessage : struct;

    private AppWindow? _automationEditorWindow;
    private ForgeAutomationEditorWindowApp? _automationEditorWindowApp;

    private static Func<int, TMessage> AutomationTriggerKindSelector<TMessage>(
        AutomationEditorActions<TMessage> actions,
        int triggerIndex)
        where TMessage : struct
    {
        return kind => actions.SelectTriggerKind(triggerIndex, kind);
    }

    private void RenderAutomationEditorContent<TMessage>(
        Ui<TMessage> ui,
        ForgePalette p,
        in AutomationEditorActions<TMessage> actions)
        where TMessage : struct
    {
        ui.ForgeTextField(_automationNameEditor, string.Empty, label: Loc.Instance["automations.settings.editor.name"], onSubmit: actions.Save, id: "automation_editor_name");
        ui.ForgeCheckbox(Loc.Instance["automations.settings.list.enabled"], _automationEditEnabled, actions.ToggleEnabled, ForgeIcons.Check, id: "automation_editor_enabled");

        using (ui.Column(id: "automation_editor_action_col").FillWidth().Gap(3f))
        {
            ui.Text(Loc.Instance["automations.settings.editor.action"]).FontSize(ForgeMetrics.FontSizeBase).TextColor(p.TextSecondary);
            ui.ForgeDropdown(
                AutomationActionLabels.Value,
                _automationEditAction,
                _openDropdownId == 300,
                actions.ToggleDropdown(300),
                actions.DismissDropdown,
                actions.SelectAction,
                ForgeIcons.ChevronDown,
                ForgeIcons.Check,
                minWidth: 300f,
                id: 300);
        }

        ui.ForgeTextArea(_automationPromptEditor, string.Empty, label: _automationEditAction == 1 ? Loc.Instance["automations.settings.editor.remindText"] : Loc.Instance["automations.settings.editor.prompt"], minHeight: 120f, maxHeight: 240f, id: "automation_editor_prompt");

        using (ui.Row(id: "automation_editor_triggers_row").FillWidth().Gap(8f).ItemsCenter())
        {
            ui.Text(Loc.Instance["automations.settings.editor.triggers"]).FontSize(ForgeMetrics.FontSizeBase).TextColor(p.TextSecondary).Grow();
            ui.ForgeButton(Loc.Instance["automations.settings.editor.addTrigger"], actions.AddTrigger, tier: ForgeButtonTier.Outlined, size: ForgeButtonSize.Large, id: "automation_editor_add_trigger");
        }

        if (_automationTriggerDrafts.Count == 0)
        {
            ui.Text(Loc.Instance["automations.settings.editor.noTriggers"]).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted);
        }
        else
        {
            using (ui.Column(id: "automation_editor_triggers").FillWidth().Gap(0f))
            {
                for (var i = 0; i < _automationTriggerDrafts.Count; i++)
                {
                    var draft = _automationTriggerDrafts[i];
                    using (ui.Column(id: 2700 + i).FillWidth().Pad(new Edges(10f, 10f, 10f, 10f)).Margin(new Edges(0f, 0f, 0f, 8f)).Radius(6f).Border(1f, p.Border).Gap(8f))
                    {
                        using (ui.Row().FillWidth().Gap(8f).ItemsCenter())
                        {
                            using (ui.Column(id: 2100 + i).Grow().MinWidth(0f))
                            {
                                ui.ForgeDropdown(
                                    AutomationTriggerKindLabels.Value,
                                    draft.Kind,
                                    _openDropdownId == 200 + i,
                                    actions.ToggleDropdown(200 + i),
                                    actions.DismissDropdown,
                                    AutomationTriggerKindSelector(actions, i),
                                    ForgeIcons.ChevronDown,
                                    ForgeIcons.Check,
                                    minWidth: 180f,
                                    id: 200 + i);
                            }

                            ui.ForgeButton(Loc.Instance["automations.settings.editor.removeTrigger"], actions.RemoveTrigger(i), tier: ForgeButtonTier.Outlined, size: ForgeButtonSize.Small, id: "automation_trigger_remove");
                        }

                        if (draft.Kind == (int)AutomationTriggerKind.Hourly)
                        {
                            using (ui.Column(id: 2750 + i).FillWidth().Gap(6f))
                            {
                                ui.Text(Loc.Instance["automations.settings.editor.interval"]).FontSize(ForgeMetrics.FontSizeBase).TextColor(p.TextSecondary);
                                ui.NumberField(draft.IntervalState, actions.CommitTriggerNumber(i * 2), id: 2200 + i, label: Loc.Instance["automations.settings.editor.interval"]).Width(120f);
                                ui.Text(Loc.Instance["automations.settings.editor.minute"]).FontSize(ForgeMetrics.FontSizeBase).TextColor(p.TextSecondary);
                                ui.NumberField(draft.MinuteState, actions.CommitTriggerNumber(i * 2 + 1), id: 2300 + i, label: Loc.Instance["automations.settings.editor.minute"]).Width(120f);
                            }
                        }

                        if (draft.Kind == (int)AutomationTriggerKind.Weekly)
                        {
                            using (ui.Column(id: 2760 + i).FillWidth().Gap(6f))
                            {
                                ui.Text(Loc.Instance["automations.settings.editor.days"]).FontSize(ForgeMetrics.FontSizeBase).TextColor(p.TextSecondary);
                                using (ui.Row().Gap(8f).Wrap().ItemsCenter())
                                {
                                    for (var d = 0; d < AutomationDayOrder.Length; d++)
                                    {
                                        var dayIndex = AutomationDayOrder[d];
                                        ui.ForgeCheckbox(
                                            AutomationDaysLabels[d],
                                            draft.Days[dayIndex],
                                            actions.ToggleTriggerDay(i * 8 + dayIndex),
                                            ForgeIcons.Check,
                                            id: 2400 + i * 8 + d);
                                    }
                                }
                            }
                        }

                        if (draft.Kind is (int)AutomationTriggerKind.Daily or (int)AutomationTriggerKind.Weekly)
                        {
                            ui.ForgeTextField(
                                draft.TimesEditor,
                                Loc.Instance["automations.settings.editor.timesHint"],
                                label: Loc.Instance["automations.settings.editor.times"],
                                onSubmit: actions.Save,
                                onChange: actions.PreviewChanged,
                                id: 2500 + i);
                        }

                        if (draft.Kind == (int)AutomationTriggerKind.Cron)
                        {
                            ui.ForgeTextField(
                                draft.CronEditor,
                                Loc.Instance["automations.settings.editor.cronHint"],
                                label: Loc.Instance["automations.settings.editor.cron"],
                                onSubmit: actions.Save,
                                onChange: actions.PreviewChanged,
                                id: 2600 + i);
                        }
                    }
                }
            }
        }

        using (ui.Column(id: "automation_editor_preview").FillWidth().Gap(3f))
        {
            ui.Text(Loc.Instance["automations.settings.editor.preview"]).FontSize(ForgeMetrics.FontSizeBase).TextColor(p.TextSecondary);
            for (var i = 0; i < _automationPreviewLines.Count; i++)
            {
                ui.Text(_automationPreviewLines[i]).Id(2800 + i).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted);
            }

            if (_automationPreviewError.Length > 0)
            {
                ui.Text(_automationPreviewError).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.StatusError).Wrap();
            }
        }

        if (_automationEditAction == 0)
        {
            using (ui.Column(id: "automation_editor_placement_col").FillWidth().Gap(8f))
            {
                using (ui.Column(id: "automation_editor_placement_block").FillWidth().Gap(3f))
                {
                    ui.Text(Loc.Instance["automations.settings.editor.placement"]).FontSize(ForgeMetrics.FontSizeBase).TextColor(p.TextSecondary);
                    ui.ForgeDropdown(
                        AutomationPlacementLabels.Value,
                        _automationEditPlacement,
                        _openDropdownId == 301,
                        actions.ToggleDropdown(301),
                        actions.DismissDropdown,
                        actions.SelectPlacement,
                        ForgeIcons.ChevronDown,
                        ForgeIcons.Check,
                        minWidth: 300f,
                        id: 301);
                }

                if (_automationEditPlacement == 0)
                {
                    ui.ForgeCheckbox(Loc.Instance["automations.settings.editor.readOnlyTools"], _automationEditReadOnly, actions.ToggleReadOnly, ForgeIcons.Check, id: "automation_editor_readonly");
                }
                else if (_automationEditPlacement == 1)
                {
                    using (ui.Column(id: "automation_editor_project_col").FillWidth().Gap(3f))
                    {
                        ui.Text(Loc.Instance["automations.settings.editor.project"]).FontSize(ForgeMetrics.FontSizeBase).TextColor(p.TextSecondary);
                        ui.ForgeDropdown(
                            _automationEditorProjectLabels,
                            AutomationSelectedProjectIndex(),
                            _openDropdownId == 302,
                            actions.ToggleDropdown(302),
                            actions.DismissDropdown,
                            actions.SelectProject,
                            ForgeIcons.ChevronDown,
                            ForgeIcons.Check,
                            minWidth: 300f,
                            id: 302);
                    }
                }
                else
                {
                    using (ui.Column(id: "automation_editor_session_col").FillWidth().Gap(3f))
                    {
                        ui.Text(Loc.Instance["automations.settings.editor.session"]).FontSize(ForgeMetrics.FontSizeBase).TextColor(p.TextSecondary);
                        ui.ForgeDropdown(
                            _automationEditorSessionLabels,
                            AutomationSelectedSessionIndex(),
                            _openDropdownId == 303,
                            actions.ToggleDropdown(303),
                            actions.DismissDropdown,
                            actions.SelectSession,
                            ForgeIcons.ChevronDown,
                            ForgeIcons.Check,
                            minWidth: 300f,
                            id: 303);
                    }
                }
            }

            ui.ForgeTextField(_automationModelEditor, string.Empty, label: Loc.Instance["automations.settings.editor.model"], onSubmit: actions.Save, id: "automation_editor_model");
            ui.ForgeTextField(_automationProviderEditor, string.Empty, label: Loc.Instance["automations.settings.editor.provider"], onSubmit: actions.Save, id: "automation_editor_provider");
        }

        ui.ForgeCheckbox(
            Loc.Instance["automations.settings.editor.catchUp"],
            _automationEditCatchUp,
            actions.ToggleCatchUp,
            ForgeIcons.Check,
            id: "automation_editor_catchup");

        if (_automationEditError.Length > 0)
        {
            ui.Text(_automationEditError).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.StatusError).Wrap();
        }
    }

    private Command TriggerKindCommand(int triggerIndex, int kind) =>
        SelectAutomationTriggerKindCommand((triggerIndex * 4) + kind);

    private AutomationEditorActions<Command> OwnerAutomationEditorActions() => new(
        Cancel: CancelAutomationEditorCommand,
        Save: SaveAutomationEditorCommand,
        ToggleEnabled: ToggleAutomationEditEnabledCommand,
        ToggleReadOnly: ToggleAutomationEditReadOnlyCommand,
        ToggleCatchUp: ToggleAutomationEditCatchUpCommand,
        AddTrigger: AddAutomationTriggerCommand,
        PreviewChanged: AutomationPreviewChangedCommand,
        DismissDropdown: DismissDropdownCommand,
        ToggleDropdown: ToggleDropdownCommand,
        RemoveTrigger: RemoveAutomationTriggerCommand,
        ToggleTriggerDay: ToggleAutomationTriggerDayCommand,
        CommitTriggerNumber: CommitAutomationTriggerNumberCommand,
        SelectAction: SelectAutomationEditActionCommand,
        SelectPlacement: SelectAutomationEditPlacementCommand,
        SelectProject: SelectAutomationEditProjectCommand,
        SelectSession: SelectAutomationEditSessionCommand,
        SelectTriggerKind: TriggerKindCommand);

    private void RenderAutomationEditorDialog(Ui<Command> ui, ForgePalette p)
    {
        if (!_automationEditing || _automationEditorWindowApp is not null)
        {
            return;
        }

        using (ui.BeginForgeDialog(
            _automationEditIsNew ? Loc.Instance["automations.settings.editor.titleNew"] : Loc.Instance["automations.settings.editor.titleEdit"],
            CancelAutomationEditorCommand,
            ForgeIcons.Close,
            width: 560f,
            id: "automation_editor_dialog"))
        {
            using (ui.BeginForgeDialogBody(maxBodyHeight: 560f))
            {
                using (ui.Column().FillWidth().Gap(12f))
                {
                    RenderAutomationEditorContent(ui, p, OwnerAutomationEditorActions());
                }
            }

            using (ui.BeginForgeDialogFooter())
            {
                ui.Spacer();
                ui.ForgeButton(Loc.Instance["automations.banner.cancel"], CancelAutomationEditorCommand, tier: ForgeButtonTier.Outlined, size: ForgeButtonSize.Large, id: "automation_editor_cancel");
                ui.ForgeButton(Loc.Instance["automations.settings.editor.save"], SaveAutomationEditorCommand, tier: ForgeButtonTier.Primary, size: ForgeButtonSize.Large, disabled: _automationSaving, id: "automation_editor_save");
            }
        }
    }

    private bool TryOpenAutomationEditorWindow()
    {
        if (_host is null)
        {
            return false;
        }

        if (_automationEditorWindow is { IsOpen: true } && _automationEditorWindowApp is not null)
        {
            _automationEditorWindow.Raise();
            _automationEditorWindowApp.Invalidate();
            return true;
        }

        var app = new ForgeAutomationEditorWindowApp(this);
        try
        {
            var window = OpenWindow(app, new WindowOptions
            {
                Title = app.Title,
                Width = 560,
                Height = 680,
                MinHeight = 400,
                Frame = WindowFrame.Custom,
                Modal = true,
            });
            _automationEditorWindowApp = app;
            _automationEditorWindow = window;
            return true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Forge.Logging.ForgeLog.Warn("automation", "opening the automation editor window failed: " + ex.Message, ex);
            app.Dispose();
            return false;
        }
    }

    private void ShowAutomationEditorWindow()
    {
        if (!TryOpenAutomationEditorWindow())
        {
            _automationEditorWindowApp = null;
            _automationEditorWindow = null;
        }

        Invalidate();
    }

    private void CloseAutomationEditorWindowOnly()
    {
        var window = _automationEditorWindow;
        var app = _automationEditorWindowApp;
        _automationEditorWindow = null;
        _automationEditorWindowApp = null;
        app?.MarkOwnerClosing();
        window?.Close();
    }

    private void NotifyAutomationEditorWindowClosed(ForgeAutomationEditorWindowApp app)
    {
        if (!ReferenceEquals(_automationEditorWindowApp, app))
        {
            return;
        }

        _automationEditorWindowApp = null;
        _automationEditorWindow = null;
        if (_automationEditing)
        {
            _automationEditing = false;
            _automationEditError = string.Empty;
            _openDropdownId = 0;
            _automationTriggerDrafts.Clear();
        }

        if (!_closed)
        {
            Invalidate();
        }
    }

    private sealed partial class ForgeAutomationEditorWindowApp : CushtyUI.App, IDisposable
    {
        private readonly ForgeSettingsWindowApp _owner;
        private bool _ownerClosing;

        public ForgeAutomationEditorWindowApp(ForgeSettingsWindowApp owner)
        {
            _owner = owner;
            Theme = owner.Theme;
        }

        public string Title => _owner._automationEditIsNew ? Loc.Instance["automations.settings.editor.titleNew"] : Loc.Instance["automations.settings.editor.titleEdit"];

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

        public void MarkOwnerClosing()
        {
            _ownerClosing = true;
        }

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
                _owner.NotifyAutomationEditorWindowClosed(this);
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
            _owner.CancelAutomationEditorCore();
            Window.Close();
        }

        [Command]
        private async void SaveEditor()
        {
            await _owner.SaveAutomationEditorAsync().ConfigureAwait(true);
            if (!_owner._automationEditing)
            {
                Window.Close();
            }
        }

        [Command]
        private void ToggleEnabled() => _owner.ToggleAutomationEditEnabled();

        [Command]
        private void ToggleReadOnly() => _owner.ToggleAutomationEditReadOnly();

        [Command]
        private void ToggleCatchUp() => _owner.ToggleAutomationEditCatchUp();

        [Command]
        private void AddTrigger() => _owner.AddAutomationTrigger();

        [Command]
        private void PreviewChanged() => _owner.RecomputeAutomationPreview();

        [Command]
        private void SelectAction(int idx) => _owner.SelectAutomationEditAction(idx);

        [Command]
        private void SelectPlacement(int idx) => _owner.SelectAutomationEditPlacement(idx);

        [Command]
        private void SelectProject(int idx) => _owner.SelectAutomationEditProject(idx);

        [Command]
        private void SelectSession(int idx) => _owner.SelectAutomationEditSession(idx);

        [Command]
        private void RemoveTrigger(int idx) => _owner.RemoveAutomationTrigger(idx);

        [Command]
        private void ToggleTriggerDay(int packed) => _owner.ToggleAutomationTriggerDay(packed);

        [Command]
        private void CommitTriggerNumber(int packed) => _owner.CommitAutomationTriggerNumber(packed);

        [Command]
        private void SelectTriggerKindPacked(int packed) => _owner.SelectAutomationTriggerKind(packed);

        private Command TriggerKindCommand(int triggerIndex, int kind) =>
            SelectTriggerKindPackedCommand((triggerIndex * 4) + kind);

        [Command]
        private void ToggleDropdown(int id) => _owner.ToggleDropdown(id);

        [Command]
        private void DismissDropdown() => _owner.DismissDropdown();

        private AutomationEditorActions<Command> Actions() => new(
            Cancel: CancelEditorCommand,
            Save: SaveEditorCommand,
            ToggleEnabled: ToggleEnabledCommand,
            ToggleReadOnly: ToggleReadOnlyCommand,
            ToggleCatchUp: ToggleCatchUpCommand,
            AddTrigger: AddTriggerCommand,
            PreviewChanged: PreviewChangedCommand,
            DismissDropdown: DismissDropdownCommand,
            ToggleDropdown: ToggleDropdownCommand,
            RemoveTrigger: RemoveTriggerCommand,
            ToggleTriggerDay: ToggleTriggerDayCommand,
            CommitTriggerNumber: CommitTriggerNumberCommand,
            SelectAction: SelectActionCommand,
            SelectPlacement: SelectPlacementCommand,
            SelectProject: SelectProjectCommand,
            SelectSession: SelectSessionCommand,
            SelectTriggerKind: TriggerKindCommand);

        protected override void Render()
        {
            var ui = CurrentUi;
            var p = ui.Palette();
            Shortcut(Keys.Escape, KeyModifiers.None, CancelEditorCommand);
            WindowTitle(Title);
            Root.Font(ForgeFonts.UiRegular);
            using (Content(Title).Fill(p.WindowBg))
            {
                using (ui.BeginForgeTitleBar())
                {
                    ui.Text(Title).FontSize(ForgeMetrics.FontSizeMd).UiBold().TextColor(p.TextPrimary);
                }

                using (ui.Column().Grow().MinHeight(0f).Fill(p.CardBg).Direction(Axis.Column))
                {
                    using (ui.Column().FillWidth().Grow().MinHeight(0f).ScrollY().Scrollbars(ForgeMetrics.ScrollBarSize, gutter: true).Pad(new Edges(16f, 16f, 6f, 16f)))
                    {
                        using (ui.Column().FillWidth().Gap(12f))
                        {
                            _owner.RenderAutomationEditorContent(ui, p, Actions());
                        }
                    }

                    using (ui.Row(id: "automation_editor_footer").FillWidth().Fill(p.CardBg).BorderTop(1f, p.Border).Pad(new Edges(16f, 12f, 16f, 12f)).Gap(8f).ItemsCenter())
                    {
                        ui.Spacer();
                        ui.ForgeButton(Loc.Instance["automations.banner.cancel"], CancelEditorCommand, tier: ForgeButtonTier.Outlined, size: ForgeButtonSize.Large, id: "automation_editor_cancel");
                        ui.ForgeButton(Loc.Instance["automations.settings.editor.save"], SaveEditorCommand, tier: ForgeButtonTier.Primary, size: ForgeButtonSize.Large, disabled: _owner._automationSaving, id: "automation_editor_save");
                    }
                }
            }
        }
    }
}
