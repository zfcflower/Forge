using CushtyUI;
using CushtyUI.Platform;
using Forge.App.Models;

using Forge.App.Localization;
using Forge.App.UI.Theme;

namespace Forge.App.UI.Controls;

internal sealed partial class ForgeSettingsWindowApp
{
    private AppWindow? _skillsAddWindow;
    private ForgeSkillsAddWindowApp? _skillsAddWindowApp;

    private void TryOpenSkillsAddWindow()
    {
        if (_host is null)
        {
            return;
        }

        if (_skillsAddWindow is { IsOpen: true } && _skillsAddWindowApp is not null)
        {
            _skillsAddWindow.Raise();
            _skillsAddWindowApp.Invalidate();
            return;
        }

        var app = new ForgeSkillsAddWindowApp(this);
        try
        {
            var window = OpenWindow(app, new WindowOptions
            {
                Title = ForgeSkillsAddWindowApp.Title,
                Width = 560,
                SizeToContent = SizeToContent.Height,
                Resizable = false,
                MaxHeight = 720,
                Frame = WindowFrame.Custom,
                Modal = true,
            });
            _skillsAddWindowApp = app;
            _skillsAddWindow = window;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Forge.Logging.ForgeLog.Warn("settings", "opening the skills add dialog failed: " + ex.Message, ex);
            app.Dispose();
            _skillsAddWindowApp = null;
            _skillsAddWindow = null;
        }
    }

    private void CloseSkillsAddWindowOnly()
    {
        var window = _skillsAddWindow;
        var app = _skillsAddWindowApp;
        _skillsAddWindow = null;
        _skillsAddWindowApp = null;
        app?.MarkOwnerClosing();
        window?.Close();
    }

    private void NotifySkillsAddWindowClosed(ForgeSkillsAddWindowApp app)
    {
        if (!ReferenceEquals(_skillsAddWindowApp, app))
        {
            return;
        }

        _skillsAddWindowApp = null;
        _skillsAddWindow = null;
        if (_skillAddOpen)
        {
            ResetSkillAddState();
        }

        if (!_closed)
        {
            Invalidate();
        }
    }

    private sealed partial class ForgeSkillsAddWindowApp : CushtyUI.App, IDisposable
    {
        private readonly ForgeSettingsWindowApp _owner;
        private bool _ownerClosing;

        public ForgeSkillsAddWindowApp(ForgeSettingsWindowApp owner)
        {
            _owner = owner;
            Theme = owner.Theme;
        }

        public static string Title => Loc.Instance["skills.add.heading"];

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
                _owner.NotifySkillsAddWindowClosed(this);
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
        private void CancelAdd()
        {
            _owner.ResetSkillAddState();
            Window.Close();
        }

        [Command]
        private void ConfirmAdd()
        {
            _owner.ConfirmAddSkillFolder();
            if (!_owner._skillAddOpen)
            {
                Window.Close();
            }
        }

        [Command]
        private void ToggleCandidate(int idx) => _owner.ToggleSkillCandidate(idx);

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

                using (ui.Column().Grow().MinHeight(0f).Fill(p.CardBg).Direction(Axis.Column))
                {
                    using (ui.Column().FillWidth().Grow().MinHeight(0f).ScrollY().Scrollbars(ForgeMetrics.ScrollBarSize, gutter: true).Pad(new Edges(16f, 16f, 6f, 16f)))
                    {
                        using (ui.Column().FillWidth().Gap(8f))
                        {
                            ui.Text(_owner._skillAddFolder).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted).Wrap();
                            ui.Text(Loc.Instance["skills.add.hint"]).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted).Wrap();
                            if (_owner._skillCandidates.Count == 0)
                            {
                                ui.Text(Loc.Instance["skills.add.none"]).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted).Wrap();
                            }
                            else
                            {
                                for (var i = 0; i < _owner._skillCandidates.Count; i++)
                                {
                                    var c = _owner._skillCandidates[i];
                                    var addable = string.Equals(c.State, "addable", StringComparison.Ordinal);
                                    var isChecked = i < _owner._skillCandidateChecked.Count && _owner._skillCandidateChecked[i];
                                    using (ui.Grid(id: 72000 + i).FillWidth().Margin(new Edges(0f, 4f, 0f, 4f)).Columns(Track.Auto, Track.Fr(1f), Track.Auto).Gap(10f).ItemsStart())
                                    {
                                        using (ui.Column().Cell(0, 0, 1, 1).Margin(new Edges(0f, 2f, 0f, 0f)))
                                        {
                                            ui.ForgeCheckbox(
                                                string.Empty,
                                                isChecked && addable,
                                                ToggleCandidateCommand(i),
                                                ForgeIcons.Check,
                                                disabled: !addable,
                                                id: 73000 + i,
                                                accessibleName: c.Name);
                                        }

                                        using (ui.Column(id: 74000 + i).Cell(1, 0, 1, 1).FillWidth().MinWidth(0f).Gap(1f))
                                        {
                                            ui.Text(c.Name).Id(75000 + i).FontSize(ForgeMetrics.FontSizeMd).UiBold().TextColor(p.TextPrimary).Ellipsis();
                                            if (c.Description.Length > 0)
                                            {
                                                ui.Text(c.Description).Id(76000 + i).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted).Wrap();
                                            }

                                            ui.Text(c.Entry).Id(77000 + i).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted).Ellipsis();
                                        }

                                        var stateText = addable
                                            ? Loc.Instance["skills.add.addable"]
                                            : string.Equals(c.State, "added", StringComparison.Ordinal)
                                                ? Loc.Instance["skills.add.added"]
                                                : c.Problem;
                                        ui.Text(stateText).Id(78000 + i).Cell(2, 0, 1, 1).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted).Wrap();
                                    }
                                }
                            }
                        }
                    }

                    using (ui.Row(id: "skills_add_footer").FillWidth().Fill(p.CardBg).BorderTop(1f, p.Border).Pad(new Edges(16f, 12f, 16f, 12f)).Gap(8f).ItemsCenter())
                    {
                        ui.Spacer();
                        ui.ForgeButton(Loc.Instance["skills.add.cancel"], CancelAddCommand, tier: ForgeButtonTier.Outlined, size: ForgeButtonSize.Large, id: "skills_add_cancel");
                        var selected = _owner.SkillAddSelectedCount();
                        ui.ForgeButton(_owner._skillAddConfirmText, ConfirmAddCommand, tier: ForgeButtonTier.Primary, size: ForgeButtonSize.Large, disabled: selected == 0, id: "skills_add_confirm");
                    }
                }
            }
        }
    }
}
