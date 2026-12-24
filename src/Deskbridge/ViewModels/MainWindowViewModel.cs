using System.Collections.ObjectModel;
using System.Reflection;
using System.Windows;
using Deskbridge.Core.Events;
using Deskbridge.Core.Interfaces;
using Deskbridge.Core.Models;
using Deskbridge.Core.Settings;
using Deskbridge.Models;
using Deskbridge.Protocols.Rdp;
using Deskbridge.Services;
using Serilog;

namespace Deskbridge.ViewModels;

/// <summary>
/// Phase 14 Plan 14-02 (UX-02): display wrapper for the TextScale enum in the
/// Appearance settings ComboBox. Same pattern as <see cref="CredentialModeOption"/>
/// in <see cref="ConnectionEditorViewModel"/>.
/// </summary>
public record TextScaleOption(TextScale Value, string DisplayName)
{
    public override string ToString() => DisplayName;
}

/// <summary>A choice on the settings page that stands for a number, like "15 minutes".</summary>
public record NumberOption(int Value, string DisplayName)
{
    public override string ToString() => DisplayName;

    /// <summary>
    /// The usual choices, plus <paramref name="current"/> when it isn't one of them. It can come
    /// from an older version or from somebody editing the settings file, and has to show as it is.
    /// </summary>
    public static IReadOnlyList<NumberOption> With(int current, IEnumerable<int> usual, Func<int, string> name) =>
        [.. usual.Append(current).Distinct().Order().Select(value => new NumberOption(value, name(value)))];
}

public partial class MainWindowViewModel : ObservableObject
{
    private readonly ITabHostManager _tabHostManager;
    private readonly IEventBus _eventBus;
    private readonly IConnectionStore _connectionStore;

    /// <summary>
    /// Plan 06-04 (SEC-03 / SEC-05): optional — settings-panel bindings persist
    /// changes here. Nullable so existing VM test call-sites don't need to
    /// construct a full settings subsystem; persistence is a no-op when null.
    /// </summary>
    private readonly IWindowStateService? _windowState;

    /// <summary>
    /// Phase 6.1: optional — used for <see cref="IsMasterPasswordConfigured"/>
    /// and <see cref="ChangePasswordLabel"/>. Nullable for backward-compatible
    /// test call-sites.
    /// </summary>
    private readonly IMasterPasswordService? _masterPassword;

    /// <summary>
    /// Phase 7 Plan 07-01 (UPD-01 / UPD-02): optional — update service for
    /// background update checks, download, and restart. Nullable so existing
    /// VM test call-sites don't need to construct the full update subsystem.
    /// </summary>
    private readonly IUpdateService? _updateService;

    /// <summary>
    /// Phase 7 Plan 07-01: callback set by <see cref="MainWindow.xaml.cs"/>
    /// after construction to show the <see cref="Dialogs.UpdateConfirmDialog"/>.
    /// Same pattern as existing dialog callbacks (palette, change-password).
    /// </summary>
    private Action? _showUpdateConfirmation;

    private readonly DataTransferActions? _dataTransfer;

    private readonly UiThread _ui = new();

    public MainWindowViewModel(
        ConnectionTreeViewModel connectionTree,
        ITabHostManager tabHostManager,
        IEventBus eventBus,
        IConnectionStore connectionStore,
        ToastStackViewModel toastStack,
        IWindowStateService? windowState = null,
        IMasterPasswordService? masterPassword = null,
        IUpdateService? updateService = null,
        DataTransferActions? dataTransfer = null)
    {
        ConnectionTree = connectionTree;
        _tabHostManager = tabHostManager;
        _eventBus = eventBus;
        _connectionStore = connectionStore;
        ToastStack = toastStack;
        _windowState = windowState;
        _masterPassword = masterPassword;
        _updateService = updateService;
        _dataTransfer = dataTransfer;
        Home = new HomeViewModel(connectionStore, tabHostManager, eventBus);

        // The list is rebuilt after every change to the connections, wherever it was made.
        connectionTree.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ConnectionTreeViewModel.RootItems)) Home.Refresh();
        };

        // Phase 5: subscribe to TabHostManager lifecycle events so the ObservableCollection
        // and the pages stay in sync. All handlers go through UiThread, because the bus runs
        // them on the publisher's thread and the update check publishes from the thread pool.
        _eventBus.Subscribe<TabOpenedEvent>(this, OnTabOpened);
        _eventBus.Subscribe<TabClosedEvent>(this, OnTabClosed);
        _eventBus.Subscribe<TabSwitchedEvent>(this, OnTabSwitched);
        _eventBus.Subscribe<TabStateChangedEvent>(this, OnTabStateChanged);

        _eventBus.Subscribe<ReconnectingEvent>(this, OnReconnecting);

        // The lock screen is also where a password is first chosen, or declined.
        _eventBus.Subscribe<AppUnlockedEvent>(this, _ => _ui.Run(RefreshPasswordState));
        _eventBus.Subscribe<PasswordDeclinedEvent>(this, _ => _ui.Run(() =>
        {
            ApplyWithoutSaving(() => RequireMasterPassword = false);
            ConfirmPasswordRequirement();
        }));

        // Phase 7 Plan 07-01 (UPD-03): the update button next to the tabs.
        _eventBus.Subscribe<UpdateAvailableEvent>(this, e => _ui.Run(() =>
        {
            UpdateAvailable = true;
            UpdateVersion = e.Version;
        }));
    }

    /// <summary>
    /// Phase 7 Plan 07-01: exposes the update service so MainWindow.xaml.cs can
    /// call <see cref="IUpdateService.ApplyUpdatesAndRestart"/> after the
    /// confirmation dialog. Read-only — the VM owns the lifecycle.
    /// </summary>
    public IUpdateService? UpdateService => _updateService;

    // ----------------------------------------------------------- Phase 14 Plan 14-02 (UX-02): text scaling

    /// <summary>
    /// Phase 14 Plan 14-02 (UX-02): display options for the Appearance settings
    /// Text size ComboBox. Same wrapper-record pattern as CredentialModeOption.
    /// </summary>
    public IReadOnlyList<TextScaleOption> TextScaleOptions { get; } = new[]
    {
        new TextScaleOption(TextScale.Tiny, "Tiny"),
        new TextScaleOption(TextScale.Small, "Small"),
        new TextScaleOption(TextScale.Default, "Default"),
        new TextScaleOption(TextScale.Large, "Large"),
    };

    /// <summary>What "Warn about many open sessions" offers. 0 turns the warning off.</summary>
    [ObservableProperty]
    public partial IReadOnlyList<NumberOption> SessionLimitOptions { get; private set; } = SessionLimits(15);

    private static IReadOnlyList<NumberOption> SessionLimits(int current) =>
        NumberOption.With(current, [0, 15, 20, 25, 30], n => n <= 0 ? "Off" : n == 1 ? "1 session" : $"{n} sessions");

    /// <summary>What "Lock when idle" offers.</summary>
    [ObservableProperty]
    public partial IReadOnlyList<NumberOption> IdleTimeOptions { get; private set; } = IdleTimes(15);

    private static IReadOnlyList<NumberOption> IdleTimes(int current) =>
        NumberOption.With(current, [1, 5, 10, 15, 30, 60, 120, 240], DescribeMinutes);

    private static string DescribeMinutes(int minutes) => minutes switch
    {
        1 => "1 minute",
        60 => "1 hour",
        > 60 when minutes % 60 == 0 => $"{minutes / 60} hours",
        _ => $"{minutes} minutes",
    };

    /// <summary>At the bottom of the settings page, for when somebody asks which version it is.</summary>
    public string VersionText { get; } = "Deskbridge " + (typeof(MainWindowViewModel).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "");

    /// <summary>
    /// Phase 14 Plan 14-02 (UX-02): current text scale preference. Two-way bound
    /// to the Appearance ComboBox on the settings page. Changes trigger
    /// <see cref="OnTextScaleChanged"/> which invokes the callback and persists.
    /// </summary>
    [ObservableProperty]
    public partial TextScale TextScale { get; set; } = TextScale.Default;

    /// <summary>
    /// Phase 14 Plan 14-02 (UX-02): callback registered by MainWindow.xaml.cs to
    /// apply font-size resource updates when the user changes the text scale.
    /// </summary>
    private Action<TextScale>? _applyTextScale;

    /// <summary>
    /// Phase 14 Plan 14-02 (UX-02): registers the MainWindow's ApplyTextScale
    /// method so runtime text-scale changes propagate to Application.Current.Resources.
    /// Called AFTER <see cref="ApplyAppearanceSettings"/> in OnSourceInitialized.
    /// </summary>
    public void SetTextScaleCallback(Action<TextScale> callback) => _applyTextScale = callback;

    partial void OnTextScaleChanged(TextScale value)
    {
        _applyTextScale?.Invoke(value);
        Persist("appearance", s => s with { Appearance = new AppearanceRecord(TextScale: value) });
    }

    /// <summary>
    /// Saves one part of the settings in the background. The change is worked out from the values
    /// at the time of the call, and <see cref="IWindowStateService.UpdateAsync"/> keeps two quick
    /// changes from overwriting each other.
    /// </summary>
    private async void Persist(string what, Func<AppSettings, AppSettings> change)
    {
        if (IsApplyingSettings || _windowState is null) return;
        try
        {
            await _windowState.UpdateAsync(change);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to save the {What} settings", what);
            ToastStack.Push(
                "Setting not saved",
                "The settings file could not be written. The change lasts until you close Deskbridge.",
                Wpf.Ui.Controls.ControlAppearance.Danger,
                Wpf.Ui.Controls.SymbolRegular.ErrorCircle24,
                TimeSpan.FromSeconds(8));
        }
    }

    /// <summary>True while values are being put into the settings controls by the app, not by a person.</summary>
    public bool IsApplyingSettings { get; private set; }

    private void ApplyWithoutSaving(Action apply)
    {
        IsApplyingSettings = true;
        try
        {
            apply();
        }
        finally
        {
            IsApplyingSettings = false;
        }
    }

    /// <summary>
    /// Phase 14 Plan 14-02 (UX-02): applies loaded appearance settings to the VM
    /// without triggering persistence (same suppress pattern as
    /// <see cref="ApplySecuritySettings"/>). Called from MainWindow.OnSourceInitialized.
    /// </summary>
    public void ApplyAppearanceSettings(AppearanceRecord appearance)
    {
        ArgumentNullException.ThrowIfNull(appearance);
        ApplyWithoutSaving(() => TextScale = appearance.TextScale);
    }

    /// <summary>
    /// Phase 7 Plan 07-01: sets the callback that <see cref="ApplyUpdateAsync"/>
    /// invokes after download completes to show the restart confirmation dialog.
    /// Called by <see cref="MainWindow.xaml.cs"/> after construction.
    /// </summary>
    public void SetUpdateConfirmation(Action callback) => _showUpdateConfirmation = callback;

    // Expose ConnectionTreeViewModel for Ctrl+N binding in MainWindow
    [ObservableProperty]
    public partial ConnectionTreeViewModel ConnectionTree { get; set; }

    /// <summary>
    /// Phase 6 Plan 06-02 (NOTF-01): toast stack VM bound by <c>MainWindow.xaml</c>
    /// to the new <c>ToastStackControl</c>. Shared singleton — same instance
    /// populated by <see cref="Services.ToastSubscriptionService"/>.
    /// </summary>
    public ToastStackViewModel ToastStack { get; }

    [ObservableProperty]
    public partial string Title { get; set; } = "Deskbridge";

    // ----------------------------------------------------------- pages

    /// <summary>The home page.</summary>
    public HomeViewModel Home { get; }

    /// <summary>What fills the window next to the list. A session only while <see cref="ActiveTab"/> is set.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsHomeShown))]
    [NotifyPropertyChangedFor(nameof(IsSettingsShown))]
    [NotifyPropertyChangedFor(nameof(IsSessionShown))]
    public partial AppPage Page { get; private set; } = AppPage.Home;

    public bool IsHomeShown => Page == AppPage.Home;
    public bool IsSettingsShown => Page == AppPage.Settings;
    public bool IsSessionShown => Page == AppPage.Session;

    /// <summary>Settings has a tab for as long as it is open.</summary>
    [ObservableProperty]
    public partial bool IsSettingsOpen { get; private set; }

    /// <summary>Where the person was when they opened Settings. Closing it goes back there.</summary>
    private Guid _beforeSettings;

    [RelayCommand]
    private void ShowHome()
    {
        // The page first: without a session on screen the window would otherwise pick one itself.
        Page = AppPage.Home;
        _tabHostManager.ShowNone();
        Home.Refresh();
        HomeBoxRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void ShowSettings()
    {
        if (Page != AppPage.Settings) _beforeSettings = ActiveTab?.ConnectionId ?? Guid.Empty;
        IsSettingsOpen = true;
        Page = AppPage.Settings;
        _tabHostManager.ShowNone();
    }

    [RelayCommand]
    private void CloseSettings()
    {
        IsSettingsOpen = false;
        if (Page != AppPage.Settings) return;
        if (Tabs.Any(t => t.ConnectionId == _beforeSettings)) _tabHostManager.SwitchTo(_beforeSettings);
        else ShowHome();
    }

    // ----------------------------------------------------------- side panel

    /// <summary>The list of connections is open.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPanelShown))]
    public partial bool IsPanelVisible { get; set; } = true;

    /// <summary>The side panel is open and not hidden by full screen.</summary>
    public bool IsPanelShown => IsPanelVisible && !IsFullscreen;

    public const double MinSidebarWidth = 220;
    private const double MaxSidebarWidth = 480;

    /// <summary>Width of the side panel. Changed by dragging its edge.</summary>
    public double SidebarWidth
    {
        get;
        set => SetProperty(ref field, double.IsFinite(value) ? Math.Clamp(value, MinSidebarWidth, MaxSidebarWidth) : field);
    } = WindowStateRecord.Default.SidebarWidth;

    /// <summary>Puts the side panel back as it was when the app was last closed.</summary>
    public void ApplySidebar(bool open, double width)
    {
        SidebarWidth = width;
        IsPanelVisible = open;
    }

    // Tab state
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNoTabs))]
    public partial ObservableCollection<TabItemViewModel> Tabs { get; set; } = [];

    [ObservableProperty]
    public partial TabItemViewModel? ActiveTab { get; set; }

    public bool HasNoTabs => Tabs.Count == 0;

    /// <summary>The window is closing and waits for the sessions to end.</summary>
    [ObservableProperty]
    public partial bool IsClosing { get; set; }

    // ----------------------------------------------------------- Phase 7 Plan 07-01 update badge

    /// <summary>
    /// Phase 7 Plan 07-01 (UPD-02): true when an update has been discovered.
    /// Shows the update button next to the tabs until the update is installed.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowUpdateButton))]
    public partial bool UpdateAvailable { get; set; }

    public bool ShowUpdateButton => UpdateAvailable && !IsDownloading;

    /// <summary>
    /// Phase 7 Plan 07-01 (UPD-02): version string of the available update
    /// (e.g. "2.1.0"). Shown on the update button's tooltip.
    /// </summary>
    [ObservableProperty]
    public partial string UpdateVersion { get; set; } = string.Empty;

    /// <summary>
    /// Phase 7 Plan 07-01 (UPD-02): 0-100 progress during update download.
    /// Shown in place of the update button.
    /// </summary>
    [ObservableProperty]
    public partial int DownloadProgress { get; set; }

    /// <summary>
    /// Phase 7 Plan 07-01 (UPD-02): true while the update package is being
    /// downloaded. The progress takes the place of the update button.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowUpdateButton))]
    public partial bool IsDownloading { get; set; }

    /// <summary>
    /// Phase 7 Plan 07-01 (UPD-01): kicks off a background update check.
    /// Called from App.OnStartup after window is shown.
    /// </summary>
    [RelayCommand]
    private async Task CheckForUpdatesAsync()
    {
        if (_updateService is null) return;
        await _updateService.CheckForUpdatesAsync();
    }

    /// <summary>
    /// Phase 7 Plan 07-01 (UPD-02): triggered by clicking the update button
    /// next to the tabs. Downloads the update with progress reporting, then
    /// invokes the confirmation dialog callback.
    /// </summary>
    [RelayCommand]
    private async Task ApplyUpdateAsync()
    {
        if (_updateService is null || !UpdateAvailable || IsDownloading) return;
        DownloadProgress = 0;
        IsDownloading = true;
        try
        {
            var progress = new Progress<int>(p => _ui.Run(() => DownloadProgress = p));
            await _updateService.DownloadUpdatesAsync(progress);
            // Show confirmation dialog via the callback wired by MainWindow.xaml.cs
            _showUpdateConfirmation?.Invoke();
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to download update");
            ToastStack.Push(
                "Update not downloaded",
                "Check your internet connection and try again.",
                Wpf.Ui.Controls.ControlAppearance.Danger,
                Wpf.Ui.Controls.SymbolRegular.ErrorCircle24,
                TimeSpan.FromSeconds(8));
        }
        finally
        {
            IsDownloading = false;
        }
    }

    /// <summary>
    /// Phase 7 Plan 07-01 (UPD-02): dismisses the update badge without
    /// applying. The update will apply on next manual restart.
    /// </summary>
    [RelayCommand]
    private void DismissUpdate() => UpdateAvailable = false;

    /// <summary>
    /// Phase 6 Plan 06-03 D-05 (CMD-04): APP-level fullscreen flag. The
    /// MainWindow code-behind subscribes to <see cref="PropertyChanged"/> and
    /// applies <c>WindowStyle.None</c> + <c>WindowState.Maximized</c> when true;
    /// restores the saved style/state on false. Distinct from RDP session
    /// fullscreen which is owned by <c>AxHost</c> in Phase 4.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPanelShown))]
    public partial bool IsFullscreen { get; set; }

    // Commands
    [RelayCommand]
    private void TogglePanel() => IsPanelVisible = !IsPanelVisible;

    [RelayCommand]
    private Task ExportJson() => _dataTransfer?.ExportJsonAsync() ?? Task.CompletedTask;

    [RelayCommand]
    private Task ExportCsv() => _dataTransfer?.ExportCsvAsync() ?? Task.CompletedTask;

    /// <summary>
    /// D-06: close a tab via the disconnect pipeline. The Phase 4 body that mutated
    /// <see cref="Tabs"/> directly is replaced with delegation — TabHostManager runs
    /// the pipeline and publishes <see cref="TabClosedEvent"/>, which
    /// <see cref="OnTabClosed"/> picks up to remove the VM from the collection.
    /// </summary>
    [RelayCommand]
    private async Task CloseTab(TabItemViewModel? tab)
    {
        if (tab is null) return;
        await _tabHostManager.CloseTabAsync(tab.ConnectionId);
    }

    /// <summary>
    /// TAB-03: switch-to-tab. Delegates to TabHostManager.SwitchTo which publishes
    /// <see cref="TabSwitchedEvent"/>; <see cref="OnTabSwitched"/> then updates
    /// <see cref="ActiveTab"/> and <see cref="Page"/>.
    /// </summary>
    [RelayCommand]
    private void SwitchTab(TabItemViewModel? tab)
    {
        if (tab is null) return;
        _tabHostManager.SwitchTo(tab.ConnectionId);
    }

    /// <summary>D-07 context menu: close every other tab. Batched via TabHostManager.</summary>
    [RelayCommand]
    private async Task CloseOtherTabs(TabItemViewModel? tab)
    {
        if (tab is null) return;
        await _tabHostManager.CloseOthersAsync(tab.ConnectionId);
    }

    /// <summary>D-07 context menu: close all tabs. Same sequential path as D-08 app shutdown.</summary>
    [RelayCommand]
    private async Task CloseAllTabs()
    {
        await _tabHostManager.CloseAllAsync();
    }

    /// <summary>
    /// D-16 Ctrl+Shift+T: pop the most-recently-closed ConnectionId from the LRU and
    /// publish <see cref="ConnectionRequestedEvent"/> so the usual connect pipeline
    /// runs. Silent no-op when the LRU is empty OR when the connection has been
    /// deleted from the store since it was closed (per UI-SPEC §Copywriting line 345).
    /// </summary>
    [RelayCommand]
    private void ReopenLastClosed()
    {
        var id = _tabHostManager.PopLastClosed();
        if (id is not Guid connId) return;
        var model = _connectionStore.GetById(connId);
        if (model is null) return;  // Silent per UI-SPEC — no toast, no beep
        _eventBus.Publish(new ConnectionRequestedEvent(model));
    }

    // ----------------------------------------------------------- Phase 6 Plan 06-03

    /// <summary>
    /// Plan 06-03 CMD-01: no-op placeholder so <see cref="KeyboardShortcutRouter"/>
    /// has a consistent <c>ICommand</c> surface for Ctrl+Shift+P. The real dialog
    /// open lives in <see cref="MainWindow.OnPreviewKeyDown"/> because it needs
    /// <c>IContentDialogService</c> + <c>IAppLockState</c> — dependencies the VM
    /// shouldn't carry. Kept here so VM-only tests can verify the command exists
    /// and routes are consistent.
    /// </summary>
    [RelayCommand]
    private Task OpenCommandPalette() => Task.CompletedTask;

    /// <summary>
    /// Plan 06-03 CMD-04 Ctrl+T: the home page with the keyboard in its box, which takes any address.
    /// </summary>
    [RelayCommand]
    private void QuickConnect() => ShowHome();

    /// <summary>The person asked for the home page, so its box should get the keyboard.</summary>
    public event EventHandler? HomeBoxRequested;

    /// <summary>
    /// Plan 06-03 palette "Disconnect all" command: delegates to
    /// <see cref="ITabHostManager.CloseAllAsync"/> (same sequential path as
    /// Phase 5 D-08 app shutdown).
    /// </summary>
    [RelayCommand]
    private async Task DisconnectAll()
    {
        await _tabHostManager.CloseAllAsync();
    }

    /// <summary>
    /// Plan 06-03 D-05 / CMD-04 F11: flip <see cref="IsFullscreen"/>. MainWindow
    /// code-behind observes the change and applies WindowStyle+WindowState.
    /// </summary>
    [RelayCommand]
    private void ToggleFullscreen() => IsFullscreen = !IsFullscreen;

    /// <summary>
    /// Plan 06-03 D-05 / CMD-04 Esc-in-fullscreen: exit fullscreen. Idempotent
    /// when already non-fullscreen so a spurious Esc doesn't toggle.
    /// </summary>
    [RelayCommand]
    private void ExitFullscreen()
    {
        if (IsFullscreen) IsFullscreen = false;
    }

    // ----------------------------------------------------------- Phase 6.1

    /// <summary>True when a master password/PIN is currently configured. Controls Change Password button visibility.</summary>
    [ObservableProperty]
    public partial bool IsMasterPasswordConfigured { get; set; }

    /// <summary>Label for the change button: "Change password" or "Change PIN".</summary>
    public string ChangePasswordLabel => _masterPassword?.GetAuthMode() == "pin" ? "Change PIN" : "Change password";

    /// <summary>Call after the password was set, changed or removed.</summary>
    public void RefreshPasswordState()
    {
        IsMasterPasswordConfigured = _masterPassword?.IsMasterPasswordSet() ?? false;
        OnPropertyChanged(nameof(ChangePasswordLabel));
    }

    // ----------------------------------------------------------- Phase 6 Plan 06-04

    /// <summary>
    /// Phase 6.1: two-way bound to the "Require Password/PIN" toggle in Settings.
    /// When toggled OFF, the MainWindow code-behind triggers confirmation flow.
    /// When toggled ON and no password is set, triggers first-run setup.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLockControlsEnabled))]
    [NotifyPropertyChangedFor(nameof(ChangePasswordLabel))]
    public partial bool RequireMasterPassword { get; set; } = true;

    /// <summary>Controls whether auto-lock controls are enabled in the Settings panel.</summary>
    public bool IsLockControlsEnabled => RequireMasterPassword;

    /// <summary>
    /// The value in force. The switch can differ from it for as long as the question for the
    /// current password is open, and must not be saved or acted on until that was answered.
    /// </summary>
    private bool _requirePasswordInForce = true;

    /// <summary>The switch was moved and that is final: save it and apply it.</summary>
    public void ConfirmPasswordRequirement()
    {
        _requirePasswordInForce = RequireMasterPassword;
        RefreshPasswordState();
        SecurityChanged();
    }

    /// <summary>The password was not given: put the switch back.</summary>
    public void RevertPasswordRequirement() =>
        ApplyWithoutSaving(() => RequireMasterPassword = _requirePasswordInForce);

    /// <summary>
    /// Plan 06-04 SEC-03: auto-lock idle timeout in minutes. Two-way bound to
    /// "Lock when idle" on the settings page.
    /// </summary>
    [ObservableProperty]
    public partial int AutoLockTimeoutMinutes { get; set; } = 15;

    /// <summary>
    /// Plan 06-04 SEC-05: when true, <c>WindowState == Minimized</c> triggers
    /// an immediate lock (MainWindow OnStateChanged observes this flag).
    /// </summary>
    [ObservableProperty]
    public partial bool LockOnMinimise { get; set; }

    /// <summary>When true, working inside a remote session also keeps the app unlocked.</summary>
    [ObservableProperty]
    public partial bool CountSessionActivity { get; set; }

    /// <summary>
    /// Plan 06-04 SEC-04 / D-18 Ctrl+L. Publishes <see cref="AppLockedEvent"/>
    /// on the bus — <see cref="AppLockController"/> subscribes and fans in all
    /// lock triggers (timer + session-switch + Ctrl+L) here. Bus-indirect is
    /// used instead of a direct controller reference to avoid a
    /// MainWindowViewModel → AppLockController → MainWindow (IHostContainerProvider)
    /// → MainWindowViewModel DI cycle.
    /// </summary>
    [RelayCommand]
    private void LockApp()
    {
        _eventBus.Publish(new AppLockedEvent(LockReason.Manual));
    }

    /// <summary>
    /// Called from <c>MainWindow.OnSourceInitialized</c> after <see cref="IWindowStateService.LoadAsync"/>
    /// so the Settings-panel bindings start populated with the persisted values.
    /// Does NOT trigger a save (we're applying disk state, not user input).
    /// </summary>
    public void ApplySecuritySettings(SecuritySettingsRecord security)
    {
        ArgumentNullException.ThrowIfNull(security);
        ApplyWithoutSaving(() =>
        {
            // IdleLockService treats anything below a minute as one minute.
            var idle = Math.Max(1, security.AutoLockTimeoutMinutes);
            // The choices first: a drop-down can't show a value it doesn't have.
            IdleTimeOptions = IdleTimes(idle);
            AutoLockTimeoutMinutes = idle;
            LockOnMinimise = security.LockOnMinimise;
            CountSessionActivity = security.CountSessionActivity;
            RequireMasterPassword = security.RequireMasterPassword;
            _requirePasswordInForce = security.RequireMasterPassword;
            RefreshPasswordState();
        });
    }

    /// <summary>The security settings in force.</summary>
    public SecuritySettingsRecord CurrentSecuritySettings => new(
        AutoLockTimeoutMinutes: AutoLockTimeoutMinutes,
        LockOnMinimise: LockOnMinimise,
        RequireMasterPassword: _requirePasswordInForce,
        CountSessionActivity: CountSessionActivity);

    partial void OnAutoLockTimeoutMinutesChanged(int value) => SecurityChanged();
    partial void OnLockOnMinimiseChanged(bool value) => SecurityChanged();
    partial void OnCountSessionActivityChanged(bool value) => SecurityChanged();

    /// <summary>Saves the security settings and tells the lock services, which apply them at once.</summary>
    private void SecurityChanged()
    {
        if (IsApplyingSettings) return;
        var security = CurrentSecuritySettings;
        Persist("security", s => s with { Security = security });
        _eventBus.Publish(new SecuritySettingsChangedEvent(security));
    }

    // ----------------------------------------------------------- Phase 18 Plan 18-03: Bulk Operations settings

    /// <summary>
    /// Phase 18 (D-04): confirm before bulk operations. Two-way bound to the
    /// Settings panel ToggleSwitch. Default on.
    /// </summary>
    [ObservableProperty]
    public partial bool ConfirmBeforeBulkOperations { get; set; } = true;

    /// <summary>
    /// Phase 18 (D-05): GDI handle warning threshold. Two-way bound to
    /// "Warn about many open sessions" on the settings page. Default 15, 0 is off.
    /// </summary>
    [ObservableProperty]
    public partial int GdiWarningThreshold { get; set; } = 15;

    /// <summary>
    /// Phase 18 (D-08): clean up application data on uninstall. Two-way bound
    /// to the Settings panel ToggleSwitch. Default off (preserve data).
    /// </summary>
    [ObservableProperty]
    public partial bool CleanUpOnUninstall { get; set; }

    partial void OnConfirmBeforeBulkOperationsChanged(bool value) => BulkOperationsChanged();
    partial void OnGdiWarningThresholdChanged(int value) => BulkOperationsChanged();
    partial void OnCleanUpOnUninstallChanged(bool value) =>
        Persist("uninstall", s => s with { Uninstall = new UninstallRecord(CleanUpOnUninstall: value) });

    private void BulkOperationsChanged()
    {
        if (IsApplyingSettings) return;
        var bulk = new BulkOperationsRecord(
            ConfirmBeforeBulkOperations: ConfirmBeforeBulkOperations,
            GdiWarningThreshold: GdiWarningThreshold);
        Persist("session", s => s with { BulkOperations = bulk });
        _eventBus.Publish(new BulkOperationsSettingsChangedEvent(bulk));
    }

    /// <summary>Phase 18: puts loaded bulk operation settings into the controls, without saving.</summary>
    public void ApplyBulkOperationsSettings(BulkOperationsRecord bulk)
    {
        ArgumentNullException.ThrowIfNull(bulk);
        ApplyWithoutSaving(() =>
        {
            ConfirmBeforeBulkOperations = bulk.ConfirmBeforeBulkOperations;
            SessionLimitOptions = SessionLimits(bulk.GdiWarningThreshold);
            GdiWarningThreshold = bulk.GdiWarningThreshold;
        });
    }

    /// <summary>Phase 18: puts the loaded uninstall setting into its control, without saving.</summary>
    public void ApplyUninstallSettings(UninstallRecord uninstall)
    {
        ArgumentNullException.ThrowIfNull(uninstall);
        ApplyWithoutSaving(() => CleanUpOnUninstall = uninstall.CleanUpOnUninstall);
    }

    // ---------------------------------------------------------------- event handlers

    private void OnTabOpened(TabOpenedEvent evt)
    {
        _ui.Run(() =>
        {
            // Hotfix (2026-04-14): read the ConnectionModel off the event payload
            // directly (carried from TabHostManager._connections, guaranteed non-null
            // at publish time). The prior store-lookup path produced "(unknown)"
            // titles when the JsonConnectionStore race/load state returned null.
            var model = evt.Connection;
            var tab = new TabItemViewModel
            {
                Title = model.Name is { Length: > 0 } name ? name
                    : model.Hostname is { Length: > 0 } host ? host
                    : "(unknown)",
                ConnectionId = evt.ConnectionId,
                State = TabState.Connecting,
                // Plan 05-03 Task 1: populate Hostname so TabItemViewModel.TooltipText
                // renders the UI-SPEC copy exactly. Never includes credential fields (T-05-01).
                Hostname = model.Hostname,
            };
            Tabs.Add(tab);
            OnPropertyChanged(nameof(HasNoTabs));
            Home.Text = "";
        });
    }

    private void OnTabClosed(TabClosedEvent evt)
    {
        _ui.Run(() =>
        {
            // Hotfix (2026-04-14): remove ALL tabs with matching ConnectionId, not just
            // the first one. Defense-in-depth against phantom duplicates that can
            // accumulate if reconnect-cycle TabOpenedEvent suppression ever slips
            // through. Iterate backwards so index math survives mid-loop removal.
            var removed = 0;
            for (var i = Tabs.Count - 1; i >= 0; i--)
            {
                if (Tabs[i].ConnectionId != evt.ConnectionId) continue;
                var tab = Tabs[i];
                Tabs.RemoveAt(i);
                if (ActiveTab == tab) ActiveTab = null;
                removed++;
            }
            if (removed == 0) return;
            OnPropertyChanged(nameof(HasNoTabs));
            Home.Refresh();
        });
    }

    private void OnTabSwitched(TabSwitchedEvent evt)
    {
        _ui.Run(() =>
        {
            if (ActiveTab is not null) ActiveTab.IsActive = false;
            ActiveTab = evt.ActiveId == Guid.Empty
                ? null
                : Tabs.FirstOrDefault(t => t.ConnectionId == evt.ActiveId);
            if (ActiveTab is not null)
            {
                ActiveTab.IsActive = true;
                // Plan 05-03 Task 1: refresh Resolution on the now-active tab so
                // TabItemViewModel.TooltipText renders {Hostname} · {W}×{H} when known.
                // Live DesktopWidth/Height are 0 before OnLoginComplete; fall back to
                // DisplaySettings or leave null (em-dash in TooltipText).
                UpdateActiveTabResolution();
                Page = AppPage.Session;
            }
            else if (Page == AppPage.Session)
            {
                Page = AppPage.Home;
                Home.Refresh();
            }
        });
    }

    /// <summary>
    /// Plan 05-03 Task 1: populate <see cref="TabItemViewModel.Resolution"/> for the
    /// active tab, for its tooltip. Prefers the live
    /// <c>IMsRdpClient.DesktopWidth</c>/<c>DesktopHeight</c>; falls back to
    /// <c>ConnectionModel.DisplaySettings</c> during Connecting; null when both missing.
    /// </summary>
    private void UpdateActiveTabResolution()
    {
        if (ActiveTab is null) return;
        var (w, h) = ResolutionOf(ActiveTab.ConnectionId);
        ActiveTab.Resolution = (w > 0 && h > 0) ? (w, h) : null;
    }

    /// <summary>The size of the remote desktop: of the live session, else as set on the connection, else (0, 0).</summary>
    private (int Width, int Height) ResolutionOf(Guid connectionId)
    {
        if (_tabHostManager.GetHost(connectionId) is ISessionView view)
        {
            try
            {
                if (view.GetSessionResolution() is { Width: > 0, Height: > 0 } live) return live;
            }
            catch (Exception ex)
            {
                // Expected while a session is closing (type + HResult only, T-04-EXC).
                Serilog.Log.Debug("Session size unknown: {ExceptionType} HResult={HResult:X8}", ex.GetType().Name, ex.HResult);
            }
        }
        var display = _connectionStore.GetById(connectionId)?.DisplaySettings;
        return (display?.Width ?? 0, display?.Height ?? 0);
    }

    private void OnTabStateChanged(TabStateChangedEvent evt)
    {
        _ui.Run(() =>
        {
            var tab = Tabs.FirstOrDefault(t => t.ConnectionId == evt.ConnectionId);
            if (tab is null) return;
            tab.State = evt.State;
            if (ActiveTab == tab) UpdateActiveTabResolution();
        });
    }

    private void OnReconnecting(ReconnectingEvent evt)
    {
        _ui.Run(() =>
        {
            var tab = Tabs.FirstOrDefault(t => t.ConnectionId == evt.Connection.Id);
            if (tab is null) return;
            tab.ReconnectAttempt = evt.Attempt;
        });
    }
}
