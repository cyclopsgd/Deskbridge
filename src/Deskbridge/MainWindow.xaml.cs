using System.ComponentModel;
using System.Windows.Controls;
using System.Windows.Forms.Integration;
using System.Windows.Input;
using System.Windows.Threading;
using Deskbridge.Core.Events;
using Deskbridge.Core.Interfaces;
using Deskbridge.Core.Models;
using Deskbridge.Core.Services;
using Deskbridge.Core.Settings;
using Deskbridge.Dialogs;
using Deskbridge.Protocols.Rdp;
using Deskbridge.Services;
using Deskbridge.ViewModels;
using Deskbridge.Views;
using Wpf.Ui;
using Wpf.Ui.Controls;
using Wpf.Ui.Extensions;

namespace Deskbridge;

/// <summary>
/// The app's only window. Also the <see cref="ILockScreen"/>, because the lock screen is a layer in
/// this window and has to hide the sessions the window holds.
/// </summary>
public partial class MainWindow : FluentWindow, ILockScreen
{
    private readonly IConnectionCoordinator _coordinator;
    private readonly AirspaceSwapper _airspace;
    private readonly ITabHostManager _tabHostManager;
    private readonly IEventBus _eventBus;
    private readonly IWindowStateService _windowState;
    private readonly IDialogCoordinator _dialogs;

    /// <summary>Plan 06-03 Q6 gate: Ctrl+Shift+P is a no-op while the app is locked.</summary>
    private readonly IAppLockState _lockState;

    /// <summary>Plan 06-03 CMD-01: factory for a fresh palette dialog instance per open.</summary>
    private readonly Func<CommandPaletteDialog> _paletteFactory;

    /// <summary>Phase 6.1: factory for a fresh change password dialog per click.</summary>
    private readonly Func<ChangePasswordDialog>? _changePasswordFactory;

    /// <summary>Phase 6.1: master password service for toggle confirmation.</summary>
    private IMasterPasswordService? _masterPasswordService;

    /// <summary>
    /// Phase 6.1: set by App.OnStartup after AppLockController is resolved (it can't
    /// be injected via ctor because of the circular dependency). Used to update
    /// <see cref="AppLockController.RequireMasterPassword"/> at runtime when the
    /// toggle changes.
    /// </summary>
    internal AppLockController? LockController { get; set; }

    /// <summary>
    /// Phase 16 (STAB-03): debounce timer for dynamic resolution updates on window resize.
    /// T-16-03: 500ms debounce prevents flooding UpdateSessionDisplaySettings.
    /// </summary>
    private DispatcherTimer? _resizeTimer;

    /// <summary>Plan 06-03 D-05: saved WindowStyle/WindowState for fullscreen restore.</summary>
    private System.Windows.WindowStyle _savedWindowStyle;
    private System.Windows.WindowState _savedWindowState;

    /// <summary>Phase 9 (D-02): stored for card state save/load in OnSourceInitialized and TrySaveWindowState.</summary>
    private readonly Views.ConnectionTreeControl _connectionTreeControl;


    /// <summary>Holds the sessions and decides which one can be seen.</summary>
    private readonly SessionViewport _sessions;

    /// <summary>What had the keyboard when the app locked.</summary>
    private IInputElement? _focusBeforeLock;

    public MainWindow(
        ViewModels.MainWindowViewModel viewModel,
        IContentDialogService contentDialogService,
        Views.ConnectionTreeControl connectionTreeControl,
        IConnectionCoordinator coordinator,
        AirspaceSwapper airspace,
        ITabHostManager tabHostManager,
        IEventBus eventBus,
        IWindowStateService windowState,
        IAppLockState lockState,
        Func<CommandPaletteDialog> paletteFactory,
        IDialogCoordinator dialogs,
        Func<ChangePasswordDialog>? changePasswordFactory = null,
        IMasterPasswordService? masterPasswordService = null)
    {
        DataContext = viewModel;
        InitializeComponent();

        contentDialogService.SetDialogHost(RootContentDialog);

        // Audit A1: overlay popup lifecycle + window tracking. A Popup's HWND does
        // not follow its placement target automatically, so we nudge the offset on
        // every window move/resize (standard WPF trick — the offset change forces a
        // reposition pass). Activation tracking hides the popup when the app is
        // minimized or in the background: WPF popup HWNDs are topmost, so a
        // permanently-open popup would otherwise float above OTHER applications.
        Loaded += (_, _) =>
        {
            // -=/+= pair keeps the subscription idempotent if Loaded fires more
            // than once (same pattern as RestartResolutionDebounce).
            ViewportGrid.SizeChanged -= OnViewportSizeChangedSyncOverlay;
            ViewportGrid.SizeChanged += OnViewportSizeChangedSyncOverlay;
            SyncOverlayPopupToViewport();
            UpdateOverlayPopupVisibility();
        };
        LocationChanged += (_, _) => NudgeOverlayPopup();
        SizeChanged += (_, _) => NudgeOverlayPopup();
        Activated += (_, _) =>
        {
            UpdateOverlayPopupVisibility();
            if (LockLayer.IsVisible) LockLayer.FocusInput();
        };
        Deactivated += (_, _) => UpdateOverlayPopupVisibility();

        AppTitleBar.WndProcInvoked += OnTitleBarMessage;
        SizeChanged += (_, e) => LimitSidePanel(e.NewSize.Width);

        // Ready to type an address as soon as the app is open. When it opens locked, the lock
        // screen takes the keyboard and gives it back to the box afterwards.
        Loaded += (_, _) => FocusHomeBox();
        viewModel.HomeBoxRequested += (_, _) => FocusHomeBox();

        // Place the connection tree control into the side panel
        ConnectionsContent.Content = connectionTreeControl;
        _connectionTreeControl = connectionTreeControl;

        _coordinator = coordinator;
        _airspace = airspace;
        _sessions = new SessionViewport(HostContainer, ViewportSnapshot, airspace);
        _tabHostManager = tabHostManager;
        _eventBus = eventBus;
        _windowState = windowState;
        _lockState = lockState;
        _paletteFactory = paletteFactory;
        _dialogs = dialogs;
        _changePasswordFactory = changePasswordFactory;
        _masterPasswordService = masterPasswordService;

        _coordinator.HostMounted += OnHostMounted;
        _coordinator.HostUnmounted += OnHostGone;
        _coordinator.HostDiscarded += OnHostGone;
        _coordinator.ReconnectOverlayRequested += OnReconnectOverlayRequested;

        // Toasts live in a popup window of their own, which paints above the lock screen and can
        // show server names. Closed first thing when the app locks; pending toasts come back after.
        _lockState.LockStateChanged += (_, _) =>
        {
            if (Dispatcher.CheckAccess()) UpdateOverlayPopupVisibility();
            else Dispatcher.InvokeAsync(UpdateOverlayPopupVisibility);
        };

        // Phase 6 Plan 06-03 (D-05): observe IsFullscreen changes so we can apply
        // WindowStyle.None + WindowState.Maximized (and restore) without moving the
        // actual window control into the VM.
        viewModel.PropertyChanged += OnViewModelPropertyChanged;

        // Both are published on this thread, synchronously. A closed tab's view has to go right
        // away: ending its session can take seconds, and until then it would cover the empty state
        // or the next tab.
        _eventBus.Subscribe<TabSwitchedEvent>(this, e => Dispatcher.Invoke(() => _sessions.Activate(e.ActiveId)));
        _eventBus.Subscribe<TabClosedEvent>(this, e => Dispatcher.Invoke(() => _sessions.RemoveConnection(e.ConnectionId)));

        // Phase 7 Plan 07-01 (UPD-02 / T-07-04): wire the update confirmation
        // dialog callback. After download completes, the VM invokes this to show
        // the "Restart Now? / Later" dialog. If user confirms, apply + restart.
        viewModel.SetUpdateConfirmation(() =>
        {
            _ = ShowUpdateConfirmDialogAsync();
        });
    }

    /// <summary>
    /// Attaches the AirspaceSwapper to the window once the HwndSource is realized
    /// (04-RESEARCH Pattern 5 usage). Safe after InitializeComponent + Show.
    ///
    /// <para>Phase 6 Plan 06-02 (NOTF-04): hydrate persisted window state from
    /// <c>settings.json</c> BEFORE <see cref="_airspace"/>.AttachToWindow so the
    /// window is sized/positioned correctly the first time it renders. Load is
    /// synchronous (<c>.GetAwaiter().GetResult()</c>) — the file is small (&lt;1 KB)
    /// and an async load would let the window flicker at default dimensions before
    /// the async continuation applied the saved bounds.</para>
    /// </summary>
    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        // NOTF-04: hydrate window state from settings.json before the window renders.
        try
        {
            var settings = _windowState.LoadAsync().GetAwaiter().GetResult();
            var bounds = WindowPlacement.Fit(
                settings.Window,
                new Size(MinWidth, MinHeight),
                new Rect(SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop,
                    SystemParameters.VirtualScreenWidth, SystemParameters.VirtualScreenHeight),
                SystemParameters.WorkArea);
            Left = bounds.X;
            Top = bounds.Y;
            Width = bounds.Width;
            Height = bounds.Height;
            if (settings.Window.IsMaximized) WindowState = System.Windows.WindowState.Maximized;

            // Applying does not save: these values just came from the file.
            ViewModel.ApplySecuritySettings(settings.Security);
            var appearance = settings.Appearance ?? AppearanceRecord.Default;
            ViewModel.ApplyAppearanceSettings(appearance);
            ViewModel.SetTextScaleCallback(ApplyTextScale);
            ApplyTextScale(appearance.TextScale);
            ViewModel.ApplyBulkOperationsSettings(settings.BulkOperations ?? BulkOperationsRecord.Default);
            ViewModel.ApplyUninstallSettings(settings.Uninstall ?? UninstallRecord.Default);
            ViewModel.ApplySidebar(settings.Window.SidebarOpen, settings.Window.SidebarWidth);

            // Phase 9 (D-02): apply persisted card expand/collapse state
            (_connectionTreeControl?.DataContext as ViewModels.ConnectionTreeViewModel)?.ApplyPropertiesPanelSettings(
                settings.PropertiesPanel ?? PropertiesPanelRecord.Default);
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "Failed to apply loaded window state — falling back to XAML defaults");
        }

        _airspace.AttachToWindow(this);

        // Phase 16 (STAB-03): subscribe to ViewportGrid.SizeChanged for debounced
        // dynamic resolution updates. Must be AFTER OnSourceInitialized completes
        // so PresentationSource is available for DPI measurement.
        ViewportGrid.SizeChanged += OnViewportSizeChanged;
    }

    // ----------------------------------------------------------- tabs, pages and the side panel

    private const int WM_NCHITTEST = 0x0084;
    private const nint HTCLIENT = 1;

    /// <summary>
    /// The tabs lie over the title bar. Windows asks for every point there whether it is title bar,
    /// which moves the window, or something to click on. WPF-UI answers "title bar" for all of it
    /// except its own buttons, so say otherwise where there is a tab or a button of ours.
    /// </summary>
    private void OnTitleBarMessage(object? sender, HwndProcEventArgs e)
    {
        if (e.Message != WM_NCHITTEST || !TabStrip.IsVisible) return;
        var screen = new Point((short)(e.LParam & 0xFFFF), (short)((e.LParam >> 16) & 0xFFFF));
        if (TabStrip.InputHitTest(TabStrip.PointFromScreen(screen)) is null) return;
        e.ReturnValue = HTCLIENT;
        e.Handled = true;
    }

    /// <summary>What a page or a session keeps of the window, however wide the list was made.</summary>
    private const double MinPageWidth = 360;

    private void LimitSidePanel(double windowWidth) =>
        SidePanel.MaxWidth = Math.Max(MainWindowViewModel.MinSidebarWidth, windowWidth - MinPageWidth);

    /// <summary>After the layout, because a page that was just shown can't take the keyboard yet.</summary>
    private void FocusHomeBox() => Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
    {
        if (ViewModel.IsHomeShown && !_lockState.IsLocked && !_dialogs.IsBusy) HomePage.FocusBox();
    });

    // ----------------------------------------------------------- lock screen

    bool ILockScreen.IsShowing => LockLayer.Visibility == Visibility.Visible;

    void ILockScreen.Show(LockOverlayViewModel viewModel)
    {
        // Sessions first: they paint above everything in the window.
        _airspace.SetLocked(true);
        LockLayer.Attach(viewModel);
        LockLayer.Visibility = Visibility.Visible;

        // An open menu or drop-down is a window of its own, above the lock screen. Taking the
        // mouse away closes it.
        Mouse.Capture(null);

        // Switching the shell off, rather than only covering it, also keeps Tab and Enter from
        // reaching the buttons underneath. A dialog that was open stays open, and is still there
        // with everything typed in it after unlocking.
        _focusBeforeLock = Keyboard.FocusedElement;
        ShellRoot.IsEnabled = false;
        // The tabs have the names of servers on them, and the lock screen starts below the title
        // bar. Hidden and not Collapsed, so that nothing underneath changes size.
        TabStrip.Visibility = Visibility.Hidden;
        RootContentDialog.Visibility = Visibility.Hidden;
        LockLayer.FocusInput();
    }

    void ILockScreen.Hide()
    {
        if (LockLayer.Visibility != Visibility.Visible) return;
        LockLayer.Visibility = Visibility.Collapsed;
        LockLayer.Detach();
        ShellRoot.IsEnabled = true;
        TabStrip.Visibility = Visibility.Visible;
        RootContentDialog.Visibility = Visibility.Visible;
        _airspace.SetLocked(false);
        if (_focusBeforeLock is UIElement { IsVisible: true } previous && previous != this) previous.Focus();
        else FocusHomeBox();  // locked since the start: ready to type in, like without a password
        _focusBeforeLock = null;
    }

    /// <summary>
    /// Plan 06-04 (SEC-05 / D-19): minimise-to-lock. Fires when <see cref="Window.WindowState"/>
    /// changes. When LockOnMinimise is enabled and the window is minimised, publishes
    /// <see cref="AppLockedEvent"/>(<see cref="LockReason.Minimise"/>) on the bus —
    /// <see cref="AppLockController"/> subscribes and drives the lock flow. Bus-indirect
    /// is used instead of a direct controller reference because the VM-hosted LockApp
    /// command uses the same pattern (DI cycle avoidance).
    /// </summary>
    protected override void OnStateChanged(EventArgs e)
    {
        base.OnStateChanged(e);

        // Audit A1: hide the overlay popup while minimized, restore it otherwise
        // (Activated/Deactivated handle the background-app case).
        UpdateOverlayPopupVisibility();

        if (WindowState != System.Windows.WindowState.Minimized)
        {
            _stateBeforeMinimise = WindowState;
            return;
        }
        if (!ViewModel.LockOnMinimise) return;

        _eventBus.Publish(new AppLockedEvent(LockReason.Minimise));
    }

    // ----------------------------------------------------------- Audit A1: overlay popup tracking

    /// <summary>
    /// Audit A1 + WINFORMS-HOST-AIRSPACE §Popups: sizes the popup's root panel to
    /// the viewport so the toast stack's bottom-right alignment anchors to the
    /// viewport corner, then nudges the popup so its HWND follows the new layout.
    /// Subscribed to <c>ViewportGrid.SizeChanged</c> (fires on window resize AND
    /// side-panel toggle, both of which move the viewport's on-screen rectangle).
    /// </summary>
    private void OnViewportSizeChangedSyncOverlay(object sender, SizeChangedEventArgs e)
    {
        SyncOverlayPopupToViewport();
        NudgeOverlayPopup();
    }

    /// <summary>
    /// Audit A1: OverlayPopupRoot must match ViewportGrid's dimensions — the popup
    /// is placed Relative at the viewport's top-left, and the toast stack /
    /// snackbar anchor themselves via alignment inside this viewport-sized panel.
    /// </summary>
    private void SyncOverlayPopupToViewport()
    {
        OverlayPopupRoot.Width = ViewportGrid.ActualWidth;
        OverlayPopupRoot.Height = ViewportGrid.ActualHeight;
    }

    /// <summary>
    /// Audit A1: standard WPF reposition trick — a Popup's top-level HWND does not
    /// track its placement target, but any offset change forces a placement pass.
    /// The +1/-1 pair is net-zero so the visual position stays anchored.
    /// </summary>
    private void NudgeOverlayPopup()
    {
        if (!OverlayPopup.IsOpen) return;
        OverlayPopup.HorizontalOffset += 1;
        OverlayPopup.HorizontalOffset -= 1;
    }

    /// <summary>
    /// Audit A1: single authority for the popup's open state. Open only while the
    /// window is loaded, non-minimized, unlocked, and the foreground application —
    /// WPF popup HWNDs are topmost, so leaving it open while another app has focus
    /// would float toast cards above that application. Toast state is unaffected by
    /// visibility (the VM owns timers/eviction), so sticky failure toasts are
    /// still there when the popup re-opens on activation/restore/unlock.
    ///
    /// <para>Lock gate (A1 follow-up): the popup's top-level HWND renders above the
    /// ContentDialog lock overlay's scrim (the documented A1 trade-off), so without
    /// this check toast text — connection hostnames — would leak through the lock
    /// screen. Driven by <see cref="IAppLockState.LockStateChanged"/> (ctor wiring).</para>
    /// </summary>
    private void UpdateOverlayPopupVisibility()
    {
        OverlayPopup.IsOpen = IsLoaded
            && IsActive
            && !_lockState.IsLocked
            && WindowState != System.Windows.WindowState.Minimized;
    }

    /// <summary>
    /// Audit A1: a StaysOpen popup is not force-closed with its owner window in
    /// every teardown order — close it explicitly so no orphaned topmost HWND
    /// outlives the main window.
    /// </summary>
    protected override void OnClosed(EventArgs e)
    {
        OverlayPopup.IsOpen = false;
        base.OnClosed(e);
    }

    private System.Windows.WindowState _stateBeforeMinimise;

    private bool _shutdownInProgress;

    /// <summary>Longest the window stays open waiting for sessions to end when the app is closed.</summary>
    private static readonly TimeSpan CloseLimit = TimeSpan.FromSeconds(20);

    /// <summary>
    /// D-08 (Phase 5): sequential app-shutdown disconnect via <see cref="ITabHostManager.CloseAllAsync"/>.
    /// Hotfix (2026-04-14): run async rather than block the UI thread with
    /// <c>.GetAwaiter().GetResult()</c>. The previous approach deadlocked when
    /// <c>DisconnectAsync</c> awaited <c>OnDisconnected</c> events that needed the
    /// dispatcher to pump — but the dispatcher was blocked by <c>GetResult</c>,
    /// producing a 30-second frozen window per live tab. New flow: cancel the
    /// close, kick off <c>CloseAllAsync</c>, then invoke <c>Close()</c> from the
    /// continuation which re-enters <c>OnClosing</c> with <c>_shutdownInProgress</c>
    /// set so we skip straight to base. Parallel disconnects still explicitly
    /// rejected — CloseAllAsync preserves its sequential-await shape internally.
    /// </summary>
    protected override void OnClosing(CancelEventArgs e)
    {
        if (_shutdownInProgress)
        {
            // Second invocation (after our async continuation calls Close()). Let it close.
            // NOTF-04: save again here so the window state captured reflects any
            // size/position changes made between the first OnClosing and the async
            // shutdown completing (e.g. user dragged the window while disconnects ran).
            TrySaveWindowState();
            try { _eventBus.Unsubscribe<TabSwitchedEvent>(this); } catch { /* best-effort */ }
            try { _eventBus.Unsubscribe<TabClosedEvent>(this); } catch { /* best-effort */ }
            base.OnClosing(e);
            return;
        }

        // NOTF-04: first invocation — save window state synchronously BEFORE kicking off
        // the async shutdown path. Protects against a crash during CloseAllAsync leaving
        // settings.json unchanged from the previous session. Redundant write on the second
        // invocation above is cheap (atomic tmp-rename); same-shape updates no-op visibly.
        TrySaveWindowState();

        ViewModel.IsClosing = true;
        _shutdownInProgress = true;
        e.Cancel = true;  // cancel THIS close; we'll re-invoke Close() when disconnects finish

        // Kick off async shutdown. Dispatcher stays free to pump messages so
        // OnDisconnected events and other continuations can complete.
        _ = Dispatcher.InvokeAsync(async () =>
        {
            try
            {
                // Each session gets up to 30 seconds to end by itself. One dead server must not
                // hold the whole app open, so the wait as a whole is limited as well.
                await Task.WhenAny(_tabHostManager.CloseAllAsync(), Task.Delay(CloseLimit));
            }
            catch
            {
                // Non-fatal — Serilog sink may already be gone; best-effort.
            }
            Close();  // re-enters OnClosing; _shutdownInProgress routes to base
        });
    }

    /// <summary>
    /// Phase 6 Plan 06-02 (NOTF-04): capture the current window geometry + sidebar
    /// state and persist to <c>settings.json</c>. Uses <see cref="System.Windows.Window.RestoreBounds"/>
    /// when maximised so the un-maximised position survives the session. Security
    /// preferences from Plan 06-04 pass through the <c>_loadedSettings with</c>
    /// expression untouched.
    ///
    /// <para>Swallows every exception — a failure to persist UI preferences must
    /// never prevent the app from closing. The Serilog warning records the failure
    /// for diagnosis.</para>
    /// </summary>
    private void TrySaveWindowState()
    {
        try
        {
            // Minimised and full screen both report a size that is not the window's own.
            var state = ViewModel.IsFullscreen ? _savedWindowState
                : WindowState == System.Windows.WindowState.Minimized ? _stateBeforeMinimise
                : WindowState;
            var bounds = WindowState == System.Windows.WindowState.Normal && !RestoreBounds.IsEmpty
                ? new Rect(Left, Top, Width, Height)
                : RestoreBounds;
            if (bounds.IsEmpty) return;

            var window = new WindowStateRecord(
                bounds.X, bounds.Y, bounds.Width, bounds.Height,
                IsMaximized: state == System.Windows.WindowState.Maximized,
                SidebarOpen: ViewModel.IsPanelVisible,
                SidebarWidth: ViewModel.SidebarWidth);
            var cards = (_connectionTreeControl?.DataContext as ViewModels.ConnectionTreeViewModel)
                ?.GetPropertiesPanelSettings();

            // Everything else was saved when it was changed. Reading the file again here, rather
            // than writing back what was loaded at start-up, keeps those changes.
            _windowState.UpdateAsync(current => current with
            {
                Window = window,
                PropertiesPanel = cards ?? current.PropertiesPanel,
            }).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "Failed to save window state on close");
        }
    }

    /// <summary>
    /// Phase 14 Plan 14-02 (UX-02): overwrites the DynamicResource font-size keys in
    /// <see cref="Application.Current.Resources"/> so all typography styles update
    /// immediately. Called on startup with the persisted scale and at runtime via the
    /// <see cref="ViewModels.MainWindowViewModel.SetTextScaleCallback"/> callback.
    /// </summary>
    internal static void ApplyTextScale(TextScale scale)
    {
        // Scale offsets: Small = -2px, Default = 0, Large = +2px
        var offset = scale switch
        {
            TextScale.Tiny => -4.0,
            TextScale.Small => -2.0,
            TextScale.Large => 2.0,
            _ => 0.0
        };

        // Base sizes match TypographyStyles.xaml defaults
        Application.Current.Resources["DeskbridgeSectionFontSize"] = 11.0 + offset;
        Application.Current.Resources["DeskbridgeCaptionFontSize"] = 12.0 + offset;
        Application.Current.Resources["DeskbridgeBodyFontSize"] = 14.0 + offset;
        Application.Current.Resources["DeskbridgeCardTitleFontSize"] = 16.0 + offset;
        Application.Current.Resources["DeskbridgeSubtitleFontSize"] = 20.0 + offset;
        Application.Current.Resources["DeskbridgeHintFontSize"] = 12.0 + offset;
        Application.Current.Resources["DeskbridgePageTitleFontSize"] = 26.0 + offset;
    }

    /// <summary>
    /// Phase 16 (STAB-03 / T-16-03): debounced resize handler. Resets the 500ms timer
    /// on every SizeChanged event. Only fires <see cref="OnResizeSettled"/> when the
    /// user stops dragging, preventing flooding of <c>UpdateSessionDisplaySettings</c>.
    /// </summary>
    private void OnViewportSizeChanged(object sender, SizeChangedEventArgs e)
    {
        RestartResolutionDebounce();
    }

    /// <summary>
    /// Shared debounce restart for the two dynamic-resolution triggers: viewport
    /// SizeChanged (Phase 16 STAB-03) and window DPI change (audit A5). Both route
    /// through <see cref="OnResizeSettled"/>, which re-measures the viewport's
    /// physical pixels and DPI at fire time — so a DPI change needs no dedicated
    /// measurement path.
    /// </summary>
    private void RestartResolutionDebounce()
    {
        _resizeTimer?.Stop();
        _resizeTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _resizeTimer.Tick -= OnResizeSettled;
        _resizeTimer.Tick += OnResizeSettled;
        _resizeTimer.Start();
    }

    /// <summary>
    /// [CITED: audit A5 + WINFORMS-HOST-AIRSPACE §PerMonitorV2] Manual DPI-change
    /// handler. The app manifest declares PerMonitorV2, so WPF re-lays-out on a
    /// cross-monitor drag keeping the LOGICAL size roughly constant — meaning
    /// <c>ViewportGrid.SizeChanged</c> does not reliably fire and the remote session
    /// kept the old monitor's resolution with SmartSizing off (viewport-matched
    /// connects set SmartSizing=false, so there was no bitmap-scaling fallback).
    ///
    /// <para>Route through the SAME debounce as the resize path: when the timer
    /// settles, <see cref="OnResizeSettled"/> re-measures physical pixels + dpiPercent
    /// from the CURRENT <c>TransformToDevice</c> (already updated for the new monitor)
    /// and calls <c>UpdateResolution</c> on the active host, which itself falls back
    /// to SmartSizing when the server rejects dynamic resize. Future connects need no
    /// stored-state update — <c>SetViewportDimensions</c> is measured fresh in
    /// <see cref="OnHostMounted"/> at each mount.</para>
    ///
    /// <para>Also invalidate any in-flight drag snapshot: a cross-monitor drag IS a
    /// size-move, so the AirspaceSwapper may be showing a frozen bitmap captured at
    /// the old DPI, which would render stretched until WM_EXITSIZEMOVE.</para>
    /// </summary>
    protected override void OnDpiChanged(System.Windows.DpiScale oldDpi, System.Windows.DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);

        try
        {
            _airspace.InvalidateSnapshots();
        }
        catch (Exception ex)
        {
            // T-04-EXC: the invalidation path runs GDI/imaging interop
            // (CaptureHwnd → CreateBitmapSourceFromHBitmap) that surfaces COM-family
            // exceptions — log type + HResult only, never ex.Message, matching every
            // other COM-adjacent catch in this codebase (review finding).
            Serilog.Log.Warning(
                "Failed to invalidate drag snapshots on DPI change: {ExceptionType} HResult={HResult:X8}",
                ex.GetType().Name, ex.HResult);
        }

        RestartResolutionDebounce();
    }

    /// <summary>
    /// Phase 16 (STAB-03): fires 500ms after the last resize event. Measures the
    /// viewport's physical pixel dimensions and calls <see cref="RdpHostControl.UpdateResolution"/>
    /// on the active host to dynamically adjust the remote session resolution.
    /// </summary>
    private void OnResizeSettled(object? sender, EventArgs e)
    {
        _resizeTimer?.Stop();

        // Only update if the active host is an RDP session
        var activeId = _tabHostManager.ActiveId;
        if (activeId is null) return;
        var host = _tabHostManager.GetHost(activeId.Value);
        if (host is not ISessionView view) return;

        var (w, h) = ViewportMeasurement.GetPhysicalPixelSize(ViewportGrid);
        var source = System.Windows.PresentationSource.FromVisual(ViewportGrid);
        var dpiPercent = source?.CompositionTarget is { } ct
            ? ViewportMeasurement.GetDpiPercent(ct.TransformToDevice.M11)
            : 100.0;
        view.UpdateResolution(w, h, dpiPercent);
    }

    private void OnHostMounted(object? sender, IProtocolHost host)
    {
        if (host is not ISessionView view) return;
        Dispatcher.Invoke(() =>
        {
            _sessions.Mount(host.ConnectionId, host, view.Host);

            // STAB-03: the session opens at the size of the viewport. Measured after Mount, which
            // finished the layout, and before ConnectStage connects.
            var (vpWidth, vpHeight) = ViewportMeasurement.GetPhysicalPixelSize(ViewportGrid);
            var source = System.Windows.PresentationSource.FromVisual(ViewportGrid);
            var dpiPercent = source?.CompositionTarget is { } ct
                ? ViewportMeasurement.GetDpiPercent(ct.TransformToDevice.M11)
                : 100.0;
            view.SetViewportDimensions(vpWidth, vpHeight, dpiPercent);
        });
    }

    /// <summary>A session ended, or a reconnect attempt failed: its view has to go before it is disposed.</summary>
    private void OnHostGone(object? sender, IProtocolHost host) =>
        Dispatcher.Invoke(() => _sessions.Remove(host));

    /// <summary>
    /// Phase 5 D-14: each tab has its own reconnect overlay. One raised for a tab in the background
    /// waits there until the person switches to it.
    /// </summary>
    private void OnReconnectOverlayRequested(object? sender, ReconnectUiRequest req)
    {
        Dispatcher.Invoke(() =>
        {
            var id = req.Connection.Id;
            var vm = new ReconnectOverlayViewModel
            {
                ConnectionName = string.IsNullOrWhiteSpace(req.Connection.Name)
                    ? req.Connection.Hostname
                    : req.Connection.Name,
            };
            var overlay = new ReconnectOverlay { DataContext = vm };

            req.Handle.UpdateAttempt = (attempt, delay) => Dispatcher.Invoke(() => vm.Update(attempt, delay));
            req.Handle.SwitchToManual = () => Dispatcher.Invoke(() => vm.SwitchToManual(req.Handle.ManualReason));
            req.Handle.SwitchToConnecting = () => Dispatcher.Invoke(vm.SwitchToConnecting);
            req.Handle.Close = () => Dispatcher.Invoke(() => _sessions.CloseOverlay(id));

            vm.Cancelled += (_, _) => req.Handle.RaiseCancel();
            vm.ReconnectRequested += (_, _) => req.Handle.RaiseManualReconnect();
            vm.CloseRequested += (_, _) => req.Handle.RaiseManualClose();

            _sessions.ShowOverlay(id, overlay);
        });
    }

    private void PanelResizer_DragStarted(object sender, System.Windows.Controls.Primitives.DragStartedEventArgs e) =>
        _airspace.SnapshotAndHideAll();

    private void PanelResizer_DragDelta(object sender, System.Windows.Controls.Primitives.DragDeltaEventArgs e) =>
        ViewModel.SidebarWidth = Math.Min(SidePanel.ActualWidth + e.HorizontalChange, SidePanel.MaxWidth);

    private void PanelResizer_DragCompleted(object sender, System.Windows.Controls.Primitives.DragCompletedEventArgs e) =>
        _airspace.RestoreAll();

    /// <summary>The wheel scrolls the tabs sideways when there are more than fit.</summary>
    private void TabScroller_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        TabScroller.ScrollToHorizontalOffset(TabScroller.HorizontalOffset - e.Delta);
        e.Handled = true;
    }

    /// <summary>
    /// Typed accessor for the VM so <see cref="OnPreviewKeyDown"/> can invoke the
    /// Phase 5 tab commands without casting every time. DataContext is set in the
    /// ctor and never replaced.
    /// </summary>
    private MainWindowViewModel ViewModel => (MainWindowViewModel)DataContext;

    /// <summary>
    /// D-16: Phase 5 keyboard shortcut routing. Ctrl+Tab and Ctrl+Shift+Tab cannot
    /// be XAML <c>KeyBinding</c>s (WPF intercepts them for focus navigation — see
    /// MainWindow.xaml line 17-19 comment). Ctrl+W is already bound in XAML at
    /// window level; we do NOT re-handle it here.
    ///
    /// <para>Shortcuts handled here:</para>
    /// <list type="bullet">
    /// <item><c>Ctrl+Tab</c> / <c>Ctrl+Shift+Tab</c> — cycle forward/backward (TAB-03).</item>
    /// <item><c>Ctrl+F4</c> — close active tab (D-16 alias for Ctrl+W).</item>
    /// <item><c>Ctrl+Shift+T</c> — reopen last closed tab from LRU.</item>
    /// <item><c>Ctrl+1..Ctrl+8</c> — jump to the N-th tab.</item>
    /// <item><c>Ctrl+9</c> — jump to the LAST tab (Chrome / VS Code convention).</item>
    /// </list>
    ///
    /// <para>All recognized shortcuts set <c>e.Handled = true</c> so the key event
    /// does not bubble into the focused AxHost and get sent to the remote session.
    /// Assumption A1 (RESEARCH §Pitfall 2): <c>KeyboardHookMode=0</c> on the RDP
    /// ActiveX control causes the AxHost to forgo the low-level keyboard hook,
    /// so <c>PreviewKeyDown</c> fires on the WPF window BEFORE the AxHost sees the
    /// keystroke. UAT Task 3 validates this against a live session.</para>
    /// </summary>
    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        // While locked, no shortcut runs at all; the password field still gets its keys. With a
        // dialog open only locking works: the others would act on the window behind the dialog,
        // or try to open a second one.
        if (_lockState.IsLocked)
        {
            base.OnPreviewKeyDown(e);
            return;
        }
        if (_dialogs.IsBusy && !(e.Key == Key.L && e.KeyboardDevice.Modifiers == ModifierKeys.Control))
        {
            base.OnPreviewKeyDown(e);
            return;
        }

        // Handled here rather than in the router, which cannot show dialogs.
        if (e.Key == Key.P && e.KeyboardDevice.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift))
        {
            _ = OpenCommandPaletteAsync();
            e.Handled = true;
            return;
        }

        // Delegate to the pure-data router so the routing logic is unit-testable
        // without a real Window + Dispatcher + routed-event plumbing.
        if (KeyboardShortcutRouter.TryRoute(ViewModel, e.Key, e.KeyboardDevice.Modifiers))
        {
            // Handled = true prevents the keystroke from bubbling into the focused
            // AxHost and being sent to the remote session. Assumption A1 (RESEARCH
            // §Pitfall 2): KeyboardHookMode=0 lets PreviewKeyDown fire BEFORE the
            // AxHost receives input. UAT Task 3 validates this against a live session.
            e.Handled = true;
            return;
        }

        base.OnPreviewKeyDown(e);
    }

    /// <summary>Somebody started Deskbridge again while it was already open.</summary>
    internal void BringToFront()
    {
        if (WindowState == System.Windows.WindowState.Minimized) SystemCommands.RestoreWindow(this);
        Activate();
    }

    /// <summary>Plan 06-03 CMD-01: opens the command palette and runs what was picked in it.</summary>
    private async Task OpenCommandPaletteAsync()
    {
        try
        {
            CommandPaletteDialog? palette = null;
            await _dialogs.TryShowAsync(_ => palette = _paletteFactory());
            // After the palette has closed, because the command may want to show a dialog itself.
            if (palette?.ViewModel.Picked is not { } picked) return;
            if (picked.ConnectionId is { } id && _tabHostManager.TryGetExistingTab(id, out _)) _tabHostManager.SwitchTo(id);
            else await picked.ExecuteAsync();
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "Failed to open command palette");
        }
    }

    /// <summary>Phase 6.1: "Change password" or "Change PIN" on the settings page.</summary>
    private async void SettingsPage_ChangePasswordRequested(object? sender, EventArgs e)
    {
        if (_changePasswordFactory is null) return;
        try
        {
            await _dialogs.TryShowAsync(_ => _changePasswordFactory());
            ViewModel.RefreshPasswordState();
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "Failed to open change password dialog");
        }
    }

    /// <summary>
    /// Phase 7 Plan 07-01 (UPD-02 / T-07-04): shows the update confirmation dialog
    /// after download completes. If the user clicks "Restart now", applies the update
    /// and restarts. If "Later", the update applies on next manual restart.
    /// </summary>
    private async Task ShowUpdateConfirmDialogAsync()
    {
        try
        {
            var result = await _dialogs.ShowWhenFreeAsync(host => new UpdateConfirmDialog(host));
            if (result != ContentDialogResult.Primary) return;

            // T-07-04: restarting ends the process straight away, so close the sessions properly
            // and save the window's place first, as when closing the app.
            TrySaveWindowState();
            await Task.WhenAny(_tabHostManager.CloseAllAsync(), Task.Delay(CloseLimit));
            ViewModel.UpdateService?.ApplyUpdatesAndRestart();
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "Failed to show update confirmation dialog");
        }
    }

    /// <summary>
    /// Plan 06-03 D-05 / CMD-04: observe <see cref="MainWindowViewModel.IsFullscreen"/>
    /// and apply WindowStyle+WindowState. Entering fullscreen saves the current
    /// style/state so the restore is exact (including Maximized-before-F11).
    ///
    /// Phase 6.1: also handles <see cref="MainWindowViewModel.RequireMasterPassword"/>
    /// toggle changes — triggers confirmation flow when disabling, setup flow when
    /// re-enabling without an existing password.
    /// </summary>
    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ViewModels.MainWindowViewModel.IsFullscreen))
        {
            if (ViewModel.IsFullscreen)
            {
                _savedWindowStyle = WindowStyle;
                _savedWindowState = WindowState;
                // Through Normal, because a window that is already maximised keeps leaving room
                // for the taskbar when its style changes.
                WindowState = System.Windows.WindowState.Normal;
                WindowStyle = System.Windows.WindowStyle.None;
                WindowState = System.Windows.WindowState.Maximized;
            }
            else
            {
                WindowState = System.Windows.WindowState.Normal;
                WindowStyle = _savedWindowStyle;
                WindowState = _savedWindowState;
            }
            return;
        }

        if (e.PropertyName == nameof(ViewModels.MainWindowViewModel.ActiveTab))
        {
            // After the layout, because a new tab has no place in the bar yet.
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
                (TabItems.ItemContainerGenerator.ContainerFromItem(ViewModel.ActiveTab) as FrameworkElement)?.BringIntoView());
            return;
        }

        if (e.PropertyName == nameof(ViewModels.MainWindowViewModel.Page))
        {
            if (ViewModel.IsSettingsShown) _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => SettingsTab.BringIntoView());
            // The last session was closed. Leave the keyboard alone when the person is in the list.
            else if (!SidePanel.IsKeyboardFocusWithin) FocusHomeBox();
            return;
        }

        if (e.PropertyName == nameof(ViewModels.MainWindowViewModel.RequireMasterPassword))
        {
            _ = HandleRequireMasterPasswordToggleAsync();
        }
    }

    /// <summary>
    /// The "Password or PIN" switch. Turning it off asks for the current password first,
    /// and nothing is saved until it was right. Turning it on without a password opens the lock
    /// screen, which asks for one.
    /// </summary>
    private async Task HandleRequireMasterPasswordToggleAsync()
    {
        var vm = ViewModel;
        if (_masterPasswordService is null || vm.IsApplyingSettings) return;

        if (vm.RequireMasterPassword)
        {
            vm.ConfirmPasswordRequirement();
            if (!_masterPasswordService.IsMasterPasswordSet())
                _eventBus.Publish(new AppLockedEvent(LockReason.Manual));
            return;
        }

        try
        {
            if (_masterPasswordService.IsMasterPasswordSet() && !await AskToDisablePasswordAsync(_masterPasswordService))
            {
                vm.RevertPasswordRequirement();
                return;
            }

            _masterPasswordService.DeleteAuthFile();
            vm.ConfirmPasswordRequirement();
            if (LockController is not null) await LockController.ForceDisableAsync();
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "Failed to turn password protection off");
            vm.RevertPasswordRequirement();
        }
    }

    private async Task<bool> AskToDisablePasswordAsync(IMasterPasswordService passwords)
    {
        var isPin = passwords.GetAuthMode() == "pin";
        CredentialPromptDialog? prompt = null;
        var result = await _dialogs.TryShowAsync(host =>
        {
            prompt = new CredentialPromptDialog(host, "Disable Protection", prefillUsername: null, prefillDomain: null)
            {
                Title = isPin ? "Enter your PIN to turn protection off" : "Enter your password to turn protection off",
                PrimaryButtonText = "Turn off",
            };
            prompt.HideUsernameAndDomain();
            if (isPin) prompt.UsePinMode();
            return prompt;
        });
        if (result != ContentDialogResult.Primary || prompt is null) return false;
        var wait = LockOverlayViewModel.WaitMessage(passwords);
        if (passwords.VerifyMasterPassword(prompt.EnteredPassword)) return true;

        ViewModel.ToastStack.Push(
            isPin ? "Wrong PIN" : "Wrong password",
            wait ?? "Protection is still on.",
            ControlAppearance.Danger,
            SymbolRegular.ErrorCircle24,
            TimeSpan.FromSeconds(5));
        return false;
    }
}
