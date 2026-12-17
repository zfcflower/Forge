using Forge.App.Localization;
using Forge.App.Notifications;
using Forge.App.Preferences;
using Forge.App.Settings;
using Forge.App.Views;

namespace Forge.App.Composition;

/// <summary>
/// Wave W1's composition module: the three sections this wave owns — <c>agents</c>, <c>idle-archive</c>
/// and <c>notification-permission</c> — plus the section views they need. Registering both here is what
/// lets the wave stay out of <c>AppComposition.cs</c> and <c>App.axaml</c>: the composition root calls
/// <see cref="FeatureComposition.RegisterAll"/> once, and each view is created by an explicit factory, which keeps the
/// template Native AOT safe (no name-based type lookup).
/// <para>The two values these sections write are read elsewhere through factories, so nothing here caches one: the sub-agent
/// dials reach a live host before every turn, and the archive settings are read once per housekeeping run.</para>
/// </summary>
internal static class RuntimeSettingsComposition
{
    public static void Register(AppComposition composition, SettingsSections settings)
    {
        ArgumentNullException.ThrowIfNull(composition);
        ArgumentNullException.ThrowIfNull(settings);

        var preferences = composition.Preferences;

        // A cap edited while children are queued must reach the running trees now; the per-turn apply only covers the next turn.
        preferences.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(AppPreferences.AgentsMaxParallelSubAgents))
            {
                composition.Runtimes.RefreshSubAgentLimits();
            }
        };

        // A saved agent default (its model or thinking step) reaches the next spawn or review of every open session now: the
        // pipeline re-reads it, so an already-built host does not keep the model it was built with. A host built later reads the
        // current value anyway, and a child already running keeps the model it started with.
        if (composition.AgentDefaultsStore is { } agentDefaults)
        {
            agentDefaults.Changed += (_, _) => composition.Runtimes.RefreshAgentModels();
            // A provider edit or a refreshed model list can make a kind's configured model disappear (forge-app-settings R11):
            // the kind definitions re-resolve the same way a saved default does, so the fallback is in force at the next
            // spawn or review without a settings save.
            composition.Providers.Changed += (_, _) => composition.Runtimes.RefreshAgentModels();
        }

        // The model defaults (context window, compaction, per-agent models) moved here from the provider page: none of the
        // three describes a provider, and the agent rows name a model of any connected one.
        var modelDefaults = new ModelDefaultsSettingsViewModel(
            composition.Providers,
            composition.AgentDefaultsStore,
            composition.PromptTemplates,
            static action => Avalonia.Threading.Dispatcher.UIThread.Post(action),
            composition.CompactionSettings,
            preferences);

        SectionViewTemplate.Register<AgentsSettingsSectionViewModel>(static () => new AgentsSettingsSectionView());
        settings.Add(new SettingsSection(
            SettingsSectionIds.Agents,
            AgentSettingsStrings.Keys.AgentsSection,
            SettingsSectionIds.AgentsOrder,
            new AgentsSettingsSectionViewModel(preferences, modelDefaults),
            SettingsGroups.Agent,
            "IconBot"));

        // The Antigravity delegation's default model: the list is the installed CLI's own, so the section reads it when it
        // opens rather than storing a copy that Antigravity's next update would stale.
        SectionViewTemplate.Register<AntigravitySettingsSectionViewModel>(static () => new AntigravitySettingsSectionView());
        settings.Add(new SettingsSection(
            SettingsSectionIds.Antigravity,
            AntigravityStrings.Keys.AntigravitySection,
            SettingsSectionIds.AntigravityOrder,
            new AntigravitySettingsSectionViewModel(preferences, composition.Antigravity),
            SettingsGroups.Agent,
            "IconSparkle"));

        SectionViewTemplate.Register<IdleArchiveSettingsSectionViewModel>(static () => new IdleArchiveSettingsSectionView());
        settings.Add(new SettingsSection(
            SettingsSectionIds.IdleArchive,
            AgentSettingsStrings.Keys.IdleArchiveSection,
            SettingsSectionIds.IdleArchiveOrder,
            new IdleArchiveSettingsSectionViewModel(preferences),
            SettingsGroups.System,
            "IconArchive"));

        // The guide owns no platform state of its own, so it builds the notifier it probes with; the notification center keeps
        // its own instance, because a cancelled toast must not reach into the guide's probe. The wizard (wave W9) reads the
        // frozen interface, the section asks for the wider INotificationPermissionSection that also offers the test
        // notification settling the state.
        var guide = new SystemNotificationPermissionGuide(new SystemNotifier());
        composition.NotificationPermissionGuide = guide;
        // The notifications page is one page for the whole surface: the switch on top, the system permission below it.
        SectionViewTemplate.Register<NotificationsSettingsViewModel>(static () => new NotificationsSettingsView());
        settings.Add(new SettingsSection(
            SettingsSectionIds.Notifications,
            NotificationsStrings.Keys.NotificationsSection,
            SettingsSectionIds.NotificationsOrder,
            new NotificationsSettingsViewModel(preferences, new NotificationPermissionSettingsViewModel(preferences, guide)),
            SettingsGroups.System,
            "IconBell"));
    }
}
