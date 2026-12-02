using Forge.App.Agents;
using Forge.App.Localization;
using Forge.App.Preferences;
using Forge.App.ViewModels;

namespace Forge.App.Settings;

/// <summary>
/// The compaction block of the provider page, under the default context window: on/off plus the trigger and target
/// percentages. The toggle saves at once; the two numbers are validated as they are typed (inline errors) and saved on
/// commit (focus loss or Enter) only when both are valid, so a half-typed value never reaches <c>settings.json</c>.
/// </summary>
internal sealed class CompactionSettingsViewModel : NotifyingObject, IDisposable
{
    private readonly CompactionSettingsStore store;
    private readonly AppPreferences? preferences;
    private readonly int uiThread = Environment.CurrentManagedThreadId;
    private bool enabled;
    private decimal? trigger;
    private decimal? keepRecentTurns;
    private decimal? emergency;
    private string? triggerError;
    private string? keepRecentTurnsError;
    private string? emergencyError;
    private string? saveError;
    private bool loading;

    /// <summary>The three fields' bounds, as the number field takes them (<c>Minimum</c>/<c>Maximum</c> are <c>decimal</c>).
    /// Declared here rather than handed to the view as the domain's <c>int</c>: <c>x:Static</c> would otherwise leave the
    /// widening to the XAML layer. The domain record stays the one owner of the numbers.</summary>
    public const decimal MinTriggerBound = CompactionSettings.MinTriggerPercent;

    public const decimal MaxTriggerBound = CompactionSettings.MaxTriggerPercent;

    public const decimal MinKeepRecentTurnsBound = CompactionSettings.MinKeepRecentTurns;

    public const decimal MaxKeepRecentTurnsBound = CompactionSettings.MaxKeepRecentTurns;

    public const decimal MinEmergencyBound = CompactionSettings.MinEmergencyPercent;

    public const decimal MaxEmergencyBound = CompactionSettings.MaxEmergencyPercent;

    public CompactionSettingsViewModel(CompactionSettingsStore store, AppPreferences? preferences = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        this.store = store;
        this.preferences = preferences;
        Load();
        Loc.Instance.LanguageChanged += OnLanguageChanged;
    }

    public string Title => CompactionStrings.CompactionSettingsTitle;

    public string EnabledLabel => CompactionStrings.CompactionSettingsEnabled;

    public string TriggerLabel => CompactionStrings.CompactionSettingsTrigger;

    public string TriggerHint => CompactionStrings.CompactionSettingsTriggerHint;

    public string Hint => CompactionStrings.CompactionSettingsHint;

    public string KeepRecentTurnsLabel => CompactionStrings.CompactionSettingsKeepRecentTurns;

    public string KeepRecentTurnsHint => CompactionStrings.SettingsKeepRecentTurnsHint;

    public string EmergencyLabel => CompactionStrings.CompactionSettingsEmergency;

    public string EmergencyHint => CompactionStrings.CompactionSettingsEmergencyHint;

    /// <summary>The line a running turn compacts at, in percent of the usable input; empty is never valid. A number field: the
    /// box's range is the domain's, and the one rule a range cannot express - it may not sit below the trigger - is checked here.</summary>
    public decimal? Emergency
    {
        get => emergency;
        set
        {
            if (Set(ref emergency, IntegerField.Of(value)))
            {
                Validate();
            }
        }
    }

    public string? EmergencyError
    {
        get => emergencyError;
        private set => SetAndNotify(ref emergencyError, value, nameof(HasEmergencyError));
    }

    public bool HasEmergencyError => emergencyError is not null;

    /// <summary>How many of the newest finished turns a fold leaves alone; turns, not tokens, because a turn folds whole.</summary>
    public decimal? KeepRecentTurns
    {
        get => keepRecentTurns;
        set
        {
            if (Set(ref keepRecentTurns, IntegerField.Of(value)))
            {
                Validate();
            }
        }
    }

    public string? KeepRecentTurnsError
    {
        get => keepRecentTurnsError;
        private set => SetAndNotify(ref keepRecentTurnsError, value, nameof(HasKeepRecentTurnsError));
    }

    public bool HasKeepRecentTurnsError => keepRecentTurnsError is not null;

    public bool Enabled
    {
        get => enabled;
        set
        {
            if (Set(ref enabled, value) && !loading)
            {
                Save(store.Current with { Enabled = value });
            }
        }
    }

    /// <summary>The line a finished request compacts at, in percent of each model's usable window; empty is never valid.</summary>
    public decimal? Trigger
    {
        get => trigger;
        set
        {
            if (Set(ref trigger, IntegerField.Of(value)))
            {
                Validate();
            }
        }
    }

    public string? TriggerError
    {
        get => triggerError;
        private set => SetAndNotify(ref triggerError, value, nameof(HasTriggerError));
    }

    public bool HasTriggerError => triggerError is not null;

    public string? SaveError
    {
        get => saveError;
        private set => SetAndNotify(ref saveError, value, nameof(HasSaveError));
    }

    public bool HasSaveError => saveError is not null;

    /// <summary>Saves the percentages and the kept-turn count when all are valid; false when a value is invalid or the write failed.</summary>
    public bool Commit()
    {
        if (!Validate(out var triggerPercent, out var keepTurns, out var emergencyPercent))
        {
            return false;
        }

        var current = store.Current;
        if (current.TriggerPercent == triggerPercent && current.KeepRecentTurns == keepTurns
            && current.EmergencyPercent == emergencyPercent)
        {
            return true;
        }

        return Save(current with
        {
            TriggerPercent = triggerPercent,
            KeepRecentTurns = keepTurns,
            EmergencyPercent = emergencyPercent,
        });
    }

    /// <summary>Re-reads the settings file (the page's refresh) and shows what it holds.</summary>
    public void Reload()
    {
        store.Reload();
        Load();
    }

    /// <summary>Shows the store's current values.</summary>
    public void Load()
    {
        var current = store.Current;
        loading = true;
        try
        {
            Enabled = current.Enabled;
            Trigger = current.TriggerPercent;
            KeepRecentTurns = current.KeepRecentTurns;
            Emergency = current.EmergencyPercent;
            }
        finally
        {
            loading = false;
        }

        Validate();
    }

    public void Dispose() => Loc.Instance.LanguageChanged -= OnLanguageChanged;

    private bool Save(CompactionSettings value)
    {
        try
        {
            store.Save(value);
            SaveError = null;
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            SaveError = CompactionStrings.CompactionSettingsSaveFailed(exception.Message);
            return false;
        }
    }

    private void Validate() => Validate(out _, out _, out _);

    private bool Validate(out int triggerPercent, out int keepTurns, out int emergencyPercent)
    {
        var triggerOk = InDomain(trigger, CompactionSettings.IsValidTrigger, out triggerPercent);
        TriggerError = triggerOk ? null : CompactionStrings.SettingsTriggerInvalid;
        // The emergency line is checked against the typed trigger when that is valid, else against the saved one.
        var against = triggerOk ? triggerPercent : store.Current.TriggerPercent;
        var keepTurnsOk = InDomain(keepRecentTurns, CompactionSettings.IsValidKeepRecentTurns, out keepTurns);
        KeepRecentTurnsError = keepTurnsOk ? null : CompactionStrings.SettingsKeepRecentTurnsInvalid;
        // The in-turn line may not sit below the trigger: the one rule the field's own bounds cannot express.
        var emergencyOk = InDomain(emergency, percent => CompactionSettings.IsValidEmergency(percent, against), out emergencyPercent);
        EmergencyError = emergencyOk ? null : CompactionStrings.CompactionSettingsEmergencyInvalid;
        return triggerOk && keepTurnsOk && emergencyOk;
    }

    /// <summary>A number field's value as the domain's integer. The box already refuses a value outside its
    /// <c>Minimum</c>/<c>Maximum</c>; this is the half that keeps the settings file honest when the box is empty or when a page
    /// was built without those two bounds.</summary>
    private static bool InDomain(decimal? box, Func<int, bool> isValid, out int value)
    {
        value = 0;
        if (box is not { } number)
        {
            return false;
        }

        value = (int)number;
        return isValid(value);
    }

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        // A switch raised on another thread belongs to a window that is gone: the labels and the inline
        // errors are bound on the thread that built the block.
        if (Environment.CurrentManagedThreadId != uiThread)
        {
            return;
        }

        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(EnabledLabel));
        OnPropertyChanged(nameof(TriggerLabel));
        OnPropertyChanged(nameof(TriggerHint));
        OnPropertyChanged(nameof(Hint));
        OnPropertyChanged(nameof(KeepRecentTurnsLabel));
        OnPropertyChanged(nameof(KeepRecentTurnsHint));
        OnPropertyChanged(nameof(EmergencyLabel));
        OnPropertyChanged(nameof(EmergencyHint));
        Validate();
        if (TriggerError is not null)
        {
            OnPropertyChanged(nameof(TriggerError));
        }

        if (KeepRecentTurnsError is not null)
        {
            OnPropertyChanged(nameof(KeepRecentTurnsError));
        }

        if (EmergencyError is not null)
        {
            OnPropertyChanged(nameof(EmergencyError));
        }
    }
}
