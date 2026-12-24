using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Forms.Integration;
using System.Windows.Interop;
using System.Windows.Threading;
using AxMSTSCLib;
using Deskbridge.Core.Exceptions;
using Deskbridge.Core.Interfaces;
using Deskbridge.Core.Pipeline;
using Deskbridge.Core.Services;
using Microsoft.Extensions.Logging;
using MSTSCLib;

namespace Deskbridge.Protocols.Rdp;

/// <summary>
/// Production <see cref="IProtocolHost"/> wrapping <c>AxMsRdpClient9NotSafeForScripting</c>
/// inside a <see cref="WindowsFormsHost"/>. Owns the strict-order COM lifecycle, the
/// IMsTscNonScriptable password write, and the full disposal sequence including both
/// reflection-based WFH leak fixes.
///
/// <para>Mandatory reading before editing: RDP-ACTIVEX-PITFALLS.md §1, §3, §4, §6, §7;
/// WINFORMS-HOST-AIRSPACE.md §leaks (both reflection fixes); 04-RESEARCH.md §Example 1
/// lines 782-887 for the verbatim Dispose sequence.</para>
///
/// <para><b>Security:</b> never log <see cref="ConnectionContext.ResolvedPassword"/>, never
/// log <c>ex.Message</c> or <c>ex.ToString()</c> for COM exceptions — type + HResult only.</para>
/// </summary>
public sealed class RdpHostControl : IProtocolHost, ISessionView
{
    private readonly ILogger<RdpHostControl> _logger;
    private WindowsFormsHost? _host;
    private AxMsRdpClient9NotSafeForScripting? _rdp;
    /// <summary>The attempt that is signing in, until it has.</summary>
    private ConnectionContext? _signingIn;
    private TaskCompletionSource<bool>? _loginTcs;
    private bool _disposed;

    // Phase 16 (STAB-03): viewport pixel dimensions measured from the WPF visual tree.
    // Set by MainWindow.OnHostMounted via SetViewportDimensions BEFORE ConnectAsync.
    // Injected into ConnectionContext.Properties so RdpConnectionConfigurator reads them.
    private int _viewportPixelWidth;
    private int _viewportPixelHeight;
    private double _dpiPercent;

    // Phase 16: gates dynamic resize calls. UpdateSessionDisplaySettings throws E_FAIL
    // before the RDP session is fully established. [CITED: 16-RESEARCH Pitfall 4]
    private bool _loginComplete;

    // Phase 16: once set, skip further UpdateSessionDisplaySettings calls and rely on
    // SmartSizing fallback. Prevents repeated COMException spam for servers that don't
    // support dynamic resolution (xrdp, RDP < 8.1). [CITED: 16-RESEARCH Pitfall 5]
    private bool _dynamicResizeFailed;

    /// <summary>The connection asks for a size of its own, so the desktop does not follow the window.</summary>
    private bool _hasChosenSize;

    // Phase 5 fire-and-forget close integration: set by DisconnectAsync before
    // _rdp.Disconnect(). Consumed by OnDisconnectedAfterConnectHandler to
    // suppress DisconnectedAfterConnect when the user initiated the close —
    // ConnectionCoordinator would otherwise raise ReconnectOverlayRequested for
    // a tab that is already gone from the UI. Unexpected drops (network, server
    // reboot, session timeout) still fire the event and trigger the overlay.
    private bool _userInitiatedClose;

    public Guid ConnectionId { get; }

    /// <inheritdoc />
    public int LastExtendedDisconnectReason { get; private set; }

    /// <inheritdoc />
    public event EventHandler? ServerResponded;

    /// <summary>
    /// True iff the underlying ActiveX control reports a non-zero Connected state.
    /// Returns false defensively if the control has not been sited yet or is disposed —
    /// <c>AxMsRdpClient9.Connected</c> throws <c>InvalidActiveXStateException</c> before siting.
    /// </summary>
    public bool IsConnected
    {
        get
        {
            if (_rdp is null) return false;
            try { return _rdp.Connected != 0; }
            catch (AxHost.InvalidActiveXStateException) { return false; }
            catch (COMException) { return false; }
        }
    }

    /// <summary>The hosted <see cref="WindowsFormsHost"/>. Throws if disposed.</summary>
    public WindowsFormsHost Host => _host ?? throw new ObjectDisposedException(nameof(RdpHostControl));

    /// <summary>
    /// Reads the current live session resolution from the RDP ActiveX control. Returns
    /// (0, 0) if the control has not yet sited, is disposed, or <c>OnLoginComplete</c>
    /// has not yet fired (DesktopWidth/Height are 0 during the initial negotiation).
    ///
    /// <para>Phase 5 D-15 status bar fallback: callers should fall back to
    /// <c>ConnectionModel.DisplaySettings</c> when this returns (0, 0).</para>
    /// </summary>
    public (int Width, int Height) GetSessionResolution()
    {
        if (_disposed || _rdp is null) return (0, 0);
        try
        {
            return (_rdp.DesktopWidth, _rdp.DesktopHeight);
        }
        catch (AxHost.InvalidActiveXStateException) { return (0, 0); }
        catch (COMException) { return (0, 0); }
    }

    /// <summary>Sanitized error stream — type + HResult only, never credential material.</summary>
    public event EventHandler<string>? ErrorOccurred;

    /// <summary>
    /// Post-login disconnect notification. Plan 04-03's reconnect coordinator subscribes here
    /// to classify discReason and drive the auto-retry loop per D-03/D-04.
    /// </summary>
    public event EventHandler<int>? DisconnectedAfterConnect;

    public RdpHostControl(ILogger<RdpHostControl> logger, Guid connectionId)
    {
        // [CITED: RDP-ACTIVEX-PITFALLS §6] STA assertion — defensive guard (D-11).
        if (Thread.CurrentThread.GetApartmentState() != ApartmentState.STA)
        {
            throw new InvalidOperationException(
                "RdpHostControl must be created on the STA UI thread. See RDP-ACTIVEX-PITFALLS §6.");
        }

        _logger = logger;
        ConnectionId = connectionId;
        // STAB-04: explicit Stretch alignment + zero margin ensures the WFH fills its
        // layout slot completely. Without this, DPI rounding can produce a 1-pixel gap
        // revealing the parent's background as a grey border.
        _host = new WindowsFormsHost
        {
            Background = System.Windows.Media.Brushes.Black,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Stretch,
            VerticalAlignment = System.Windows.VerticalAlignment.Stretch,
            Margin = new System.Windows.Thickness(0),
        };
        _rdp = new AxMsRdpClient9NotSafeForScripting();
        // [CITED: RDP-ACTIVEX-PITFALLS §1] Pre-wire AxHost as WFH.Child so that when the
        // caller (MainWindow.OnHostMounted) adds _host to the visual tree, the AxHost's
        // Win32 Handle realizes. Without this step the AxHost is orphaned — adding the WFH
        // to the visual tree is insufficient on its own, and ConnectStage would throw
        // "not sited" despite the WFH being parented. Matches the canonical sequence used
        // by Plan 04-01's RdpSmokeHost via AxSiting.SiteAndConfigure (step 1).
        _host.Child = _rdp;
        // Note: AxHost.Dock intentionally NOT set — DockStyle.Fill caused WindowsFormsHost.MeasureOverride to receive GetPreferredSize=0×0, collapsing the host to 0x0 (debug session rdp-black-screen-v2).
    }

    public Task ConnectAsync(ConnectionContext context)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        // [CITED: RDP-ACTIVEX-PITFALLS §1] Site BEFORE configure. Runtime Handle guard — if
        // the caller (MainWindow) has not yet added _host to the visual tree, Handle stays 0.
        if (_rdp!.Handle == IntPtr.Zero)
        {
            throw new InvalidOperationException(
                "RdpHostControl.ConnectAsync called before host was added to the visual tree. " +
                "The control has not been sited. See RDP-ACTIVEX-PITFALLS §1.");
        }

        _loginTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        // Wire events BEFORE configuring — OnDisconnected must fire even if Connect() throws.
        _rdp.OnLoginComplete += OnLoginComplete;
        _rdp.OnDisconnected += OnDisconnectedDuringConnect;
        _rdp.OnLogonError += OnLogonError;
        // [CITED: RDP-ACTIVEX-PITFALLS §7] OnConnected fires once the server has answered, before
        // anybody has signed in; the certificate warning comes even earlier. Both mean the rest of
        // the wait is up to the person, not the network.
        _rdp.OnConnected += OnServerResponded;
        _rdp.OnAuthenticationWarningDisplayed += OnServerResponded;

        // Phase 16 (STAB-03): inject viewport pixel dimensions into the context so
        // RdpConnectionConfigurator can set DesktopWidth/Height to match the viewport
        // instead of using the hardcoded 1920x1080 fallback. SetViewportDimensions
        // is called by MainWindow.OnHostMounted after measuring ViewportGrid.
        if (_viewportPixelWidth > 0 && _viewportPixelHeight > 0)
        {
            context.Properties["ViewportPixelWidth"] = _viewportPixelWidth;
            context.Properties["ViewportPixelHeight"] = _viewportPixelHeight;
            context.Properties["DpiPercent"] = _dpiPercent;
        }

        _hasChosenSize = context.Connection.DisplaySettings is { Width: > 0, Height: > 0 };
        RdpConnectionConfigurator.Apply(_rdp, context);

        _logger.LogInformation(
            "[diag] RDP settings applied: EnableCredSspSupport={CredSsp} AuthenticationLevel={AuthLevel} " +
            "SmartSizing={SmartSizing} ColorDepth={ColorDepth} DesktopWidth={DW} DesktopHeight={DH}",
            _rdp.AdvancedSettings9.EnableCredSspSupport,
            _rdp.AdvancedSettings9.AuthenticationLevel,
            _rdp.AdvancedSettings9.SmartSizing,
            _rdp.ColorDepth,
            _rdp.DesktopWidth,
            _rdp.DesktopHeight);

        // [CITED: RDP-ACTIVEX-PITFALLS §4] IMsTscNonScriptable password — sited + not-connected.
        // GetOcxForPasswordSet is an internal virtual seam for ErrorIsolationTests to stub the cast.
        if (!string.IsNullOrEmpty(context.ResolvedPassword))
        {
            try
            {
                var ocx = GetOcxForPasswordSet(_rdp) as IMsTscNonScriptable
                    ?? throw new InvalidOperationException("GetOcx() did not return IMsTscNonScriptable.");
                ocx.ClearTextPassword = context.ResolvedPassword;
            }
            // [CITED: audit C4] InvalidOperationException included so the cast-failure IOE
            // above (doc §4 failure modes) hits the sanitized log + ErrorOccurred before
            // rethrowing, instead of bypassing both.
            catch (Exception ex) when (ex is COMException or InvalidCastException
                                        or NullReferenceException or InvalidOperationException)
            {
                ErrorOccurred?.Invoke(this, $"Password set failed: {ex.GetType().Name}");
                _logger.LogWarning(
                    "Password set failed during connect to {Hostname}: {ExceptionType} HResult={HResult:X8}",
                    context.Connection.Hostname, ex.GetType().Name, ex.HResult);
                throw;
            }
            finally
            {
                // Defense in depth (T-04-CRED, audit C4): clear from context on EVERY exit
                // path — success and throw alike — so the password never outlives this block.
                context.ResolvedPassword = null;
            }
        }

        if (context.PasswordToRemember is not null && !StopWindowsFromAsking())
        {
            // Then the password that works may not be the one to remember.
            context.PasswordToRemember = null;
        }
        _signingIn = context;

        _logger.LogInformation(
            "Connecting to {Hostname}:{Port} as {Username}",
            context.Connection.Hostname, context.Connection.Port, context.Connection.Username);

        try
        {
            _rdp.Connect();
        }
        catch (Exception ex) when (ex is COMException or AxHost.InvalidActiveXStateException)
        {
            ErrorOccurred?.Invoke(this, $"Connect threw: {ex.GetType().Name} HResult=0x{ex.HResult:X8}");
            _logger.LogWarning(
                "Connect threw for {Hostname}: {ExceptionType} HResult={HResult:X8}",
                context.Connection.Hostname, ex.GetType().Name, ex.HResult);
            _loginTcs.TrySetException(ex);
        }

        return _loginTcs.Task;
    }

    /// <summary>
    /// Internal seam for COM-exception simulation in <c>ErrorIsolationTests</c>. The class is
    /// <c>sealed</c> (per plan acceptance criterion "public sealed class RdpHostControl"), so
    /// this is a non-virtual internal method; tests exercise the catch-COM-exception flow via
    /// the ConnectStage mocked-host path rather than by subclassing. Deviation logged in SUMMARY.
    /// </summary>
    internal object? GetOcxForPasswordSet(AxMsRdpClient9NotSafeForScripting rdp) => rdp.GetOcx();

    public async Task DisconnectAsync()
    {
        if (_disposed || _rdp is null) return;
        AssertSta();

        // Flag the close as user-initiated so OnDisconnectedAfterConnectHandler
        // suppresses the DisconnectedAfterConnect event. Without this,
        // ConnectionCoordinator would raise ReconnectOverlayRequested for a tab
        // that TabHostManager.DoVisualClose has already removed from the UI.
        _userInitiatedClose = true;

        // [CITED: audit C3] Snapshot the field — Dispose() can null _rdp while the polling
        // loop below is awaiting, and the abandoned continuation would NRE on the field.
        var rdp = _rdp;

        if (ReadConnectedSafely(rdp))
        {
            try { rdp.Disconnect(); }
            catch (Exception ex) when (ex is COMException)
            {
                _logger.LogDebug(
                    "Disconnect threw mid-teardown: {ExceptionType} HResult={HResult:X8}",
                    ex.GetType().Name, ex.HResult);
            }

            var deadline = DateTime.UtcNow.AddSeconds(30);
            // [CITED: audit C3] Exit when _disposed flips — Dispose() has taken over
            // teardown and the control may be mid-release.
            while (!_disposed && ReadConnectedSafely(rdp) && DateTime.UtcNow < deadline)
            {
                // Plain await — stays on STA per D-11
                await Task.Delay(100);
            }

            if (!_disposed && ReadConnectedSafely(rdp))
            {
                _logger.LogWarning("RDP disconnect timed out after 30s — force disposing");
            }
        }
    }

    /// <summary>
    /// [CITED: audit C3] Guarded Connected read matching the <see cref="IsConnected"/>
    /// defensive pattern — a disposing/unsited control throws instead of reporting state;
    /// treat that as disconnected so polling loops exit instead of faulting.
    /// </summary>
    private static bool ReadConnectedSafely(AxMsRdpClient9NotSafeForScripting rdp)
    {
        try { return rdp.Connected != 0; }
        catch (AxHost.InvalidActiveXStateException) { return false; }
        catch (COMException) { return false; }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        // A connect that is still waiting can never finish now; without this its pipeline would
        // stay in memory for the rest of the run.
        _loginTcs?.TrySetCanceled();

        // Only assert STA if we have resources to clean up — idempotent dispose must not throw.
        if (_rdp is null && _host is null) return;

        AssertSta();

        // Ownership model (audit C1): disconnect is owned by the pipeline
        // (DisconnectStage / coordinator cleanup helpers) — never by Dispose. Dispose
        // expects Connected==0; reaching this fallback means a caller skipped disconnect.
        // A blocking GetResult() wait is forbidden here — it would starve the dispatcher
        // queue and deadlock the Task.Delay polling continuations. Instead, pump messages
        // for a bounded window so COM events keep flowing and OnDisconnected can fire
        // (RDP-ACTIVEX-PITFALLS §3: "must pump messages").
        if (IsConnected)
        {
            _logger.LogError(
                "Dispose called while still connected for {ConnectionId} — callers must disconnect first. " +
                "Entering bounded message-pumping fallback.", ConnectionId);
            // The whole fallback is wrapped so Dispose can NEVER throw from the disconnect
            // step (review finding): _disposed is already latched true above, so if
            // _rdp.Disconnect() throws a non-COM exception (e.g. NRE mid-teardown) or
            // PushFrame throws InvalidOperationException once the dispatcher is shutting
            // down, an escape here would skip event-unsubscribe + AxHost dispose + COM
            // release below and leak the OCX with no way to re-run teardown.
            try
            {
                _userInitiatedClose = true;
                try { _rdp!.Disconnect(); }
                catch (Exception ex) when (ex is COMException or AxHost.InvalidActiveXStateException)
                {
                    _logger.LogDebug("Fallback Disconnect threw: {ExceptionType} HResult={HResult:X8}",
                        ex.GetType().Name, ex.HResult);
                }
                // PushFrame throws once dispatcher shutdown has begun; pumping is also
                // pointless then (no more COM events will be delivered) — skip straight
                // to force-teardown.
                if (!Dispatcher.CurrentDispatcher.HasShutdownStarted)
                {
                    PumpUntilDisconnected(TimeSpan.FromSeconds(10));
                }
                if (IsConnected)
                {
                    _logger.LogWarning(
                        "Pumped-wait fallback timed out after 10s — force disposing {ConnectionId}", ConnectionId);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    "Dispose-while-connected fallback threw — continuing teardown: {ExceptionType} HResult={HResult:X8}",
                    ex.GetType().Name, ex.HResult);
            }
        }

        // --- Event unsubscribe ---
        if (_rdp is not null)
        {
            try
            {
                _rdp.OnLoginComplete -= OnLoginComplete;
                _rdp.OnDisconnected -= OnDisconnectedDuringConnect;
                _rdp.OnDisconnected -= OnDisconnectedAfterConnectHandler;
                _rdp.OnLogonError -= OnLogonError;
                _rdp.OnConnected -= OnServerResponded;
                _rdp.OnAuthenticationWarningDisplayed -= OnServerResponded;
            }
            catch (Exception ex)
            {
                _logger.LogDebug("Event unsubscribe threw (non-fatal): {ExceptionType}", ex.GetType().Name);
            }
        }

        // --- WFH leak fix #1: HwndSourceKeyboardInputSite._sinkElement + _sink null-out ---
        // Without this, the WFH keyboard input site retains a UIElement reference that never
        // releases. dotnet/winforms #13499 status uncertain in .NET 10 GA — reflection fix mandatory.
        if (_host is not null)
        {
            try
            {
                var site = ((IKeyboardInputSink)_host).KeyboardInputSite;
                if (site is not null)
                {
                    site.Unregister();
                    var siteType = site.GetType();
                    siteType.GetField("_sinkElement", BindingFlags.NonPublic | BindingFlags.Instance)
                        ?.SetValue(site, null);
                    siteType.GetField("_sink", BindingFlags.NonPublic | BindingFlags.Instance)
                        ?.SetValue(site, null);
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug("KeyboardInputSite leak-fix failed (non-fatal): {ExceptionType}", ex.GetType().Name);
            }
        }

        // --- WFH leak fix #2: WinFormsAdapter via HostContainerInternal dispose ---
        // Without this, the static InputManager event list retains the host, leaking the
        // whole WFH/AxHost/form tree and its GDI handles.
        if (_host is not null)
        {
            try
            {
                var adapterProp = typeof(WindowsFormsHost).GetProperty(
                    "HostContainerInternal", BindingFlags.NonPublic | BindingFlags.Instance);
                (adapterProp?.GetValue(_host) as IDisposable)?.Dispose();
            }
            catch (Exception ex)
            {
                _logger.LogDebug("WinFormsAdapter leak-fix failed (non-fatal): {ExceptionType}", ex.GetType().Name);
            }
        }

        // --- Release COM + dispose AxHost ---
        if (_rdp is not null)
        {
            try
            {
                if (_host is not null) _host.Child = null;
                try
                {
                    var ocx = _rdp.GetOcx();
                    if (ocx is not null) Marshal.FinalReleaseComObject(ocx);
                }
                catch (Exception ex)
                {
                    _logger.LogDebug("FinalReleaseComObject threw (non-fatal): {ExceptionType}", ex.GetType().Name);
                }
                _rdp.Dispose();
            }
            // [CITED: audit C5] No AccessViolationException arm — corrupted-state exceptions
            // are uncatchable on .NET Core+; an AV here crashes the process by design.
            catch (Exception ex) when (ex is InvalidComObjectException or COMException)
            {
                _logger.LogError(
                    "AxHost dispose threw — continuing teardown: {ExceptionType} HResult={HResult:X8}",
                    ex.GetType().Name, ex.HResult);
            }
            _rdp = null;
        }

        // --- Dispose WFH ---
        try { _host?.Dispose(); }
        catch (Exception ex)
        {
            _logger.LogDebug("WindowsFormsHost dispose threw (non-fatal): {ExceptionType}", ex.GetType().Name);
        }
        _host = null;
    }

    // --- Event handlers ------------------------------------------------------

    private void OnLoginComplete(object? sender, EventArgs e)
    {
        // Phase 16: gate dynamic resize calls — UpdateSessionDisplaySettings throws
        // E_FAIL before the session is fully established. [CITED: 16-RESEARCH Pitfall 4]
        _loginComplete = true;
        _signingIn = null;

        // Swap OnDisconnected from "during connect" (fails _loginTcs) to "after connect"
        // (raises DisconnectedAfterConnect for Plan 04-03 reconnect coordinator).
        if (_rdp is not null)
        {
            try { _rdp.OnDisconnected -= OnDisconnectedDuringConnect; } catch { }
            try { _rdp.OnDisconnected += OnDisconnectedAfterConnectHandler; } catch { }
        }
        _loginTcs?.TrySetResult(true);
    }

    private void OnDisconnectedDuringConnect(object? sender, IMsTscAxEvents_OnDisconnectedEvent e)
    {
        // [CITED: audit C6] Close the UpdateResolution gate — no session, no dynamic resize.
        _loginComplete = false;
        if (_userInitiatedClose)
        {
            // The tab was closed while it was still connecting: cancelled, not failed.
            _loginTcs?.TrySetCanceled();
            return;
        }
        var extended = ReadExtendedDisconnectReason();
        Func<uint, uint, string>? describe = null;
        if (_rdp is not null)
        {
            try { describe = _rdp.GetErrorDescription; } catch { }
        }
        var human = DisconnectReasonClassifier.Describe(e.discReason, extended, describe);
        _logger.LogWarning(
            "Connect failed during handshake: discReason={DiscReason} extended={Extended} reason={Reason}",
            e.discReason, extended, human);
        _loginTcs?.TrySetException(new RdpConnectFailedException(e.discReason, human, extended));
    }

    private void OnDisconnectedAfterConnectHandler(object? sender, IMsTscAxEvents_OnDisconnectedEvent e)
    {
        // [CITED: audit C6] Close the UpdateResolution gate after disconnect — the session
        // is gone, so dynamic resize must stop until a future OnLoginComplete re-opens it.
        // Set BEFORE the user-initiated suppression below: the gate must close either way.
        _loginComplete = false;
        // Plan 04-03 subscribes here for reconnect logic. Phase 5 hotfix
        // (2026-04-14): suppress for user-initiated closes so the reconnect
        // overlay doesn't fire for a tab the user just dismissed. Network
        // drops, server reboots, session timeouts, and auth failures still
        // propagate normally.
        if (_userInitiatedClose) return;
        LastExtendedDisconnectReason = ReadExtendedDisconnectReason();
        DisconnectedAfterConnect?.Invoke(this, e.discReason);
    }

    /// <summary>
    /// Why the server ended the session (RDP-ACTIVEX-PITFALLS §7), or 0 when the control cannot
    /// say. Only meaningful inside an OnDisconnected handler.
    /// </summary>
    private int ReadExtendedDisconnectReason()
    {
        if (_rdp is null) return 0;
        try { return (int)_rdp.ExtendedDisconnectReason; }
        catch (Exception ex) when (ex is COMException or AxHost.InvalidActiveXStateException) { return 0; }
    }

    private void OnServerResponded(object? sender, EventArgs e) => ServerResponded?.Invoke(this, EventArgs.Empty);

    private void OnLogonError(object? sender, IMsTscAxEvents_OnLogonErrorEvent e)
    {
        ErrorOccurred?.Invoke(this, $"LogonError: {e.lError}");
        _logger.LogWarning("OnLogonError: lError={LError}", e.lError);

        // The server's own sign-in screen goes on asking, and what is typed there never gets here.
        if (_signingIn is { } context && DisconnectReasonClassifier.IsLoginRefused(e.lError)) context.PasswordToRemember = null;
    }

    /// <summary>
    /// Makes a refused password end the attempt. Otherwise Windows shows a password box of its own,
    /// and the session starts with a password nobody can read back.
    /// </summary>
    private bool StopWindowsFromAsking()
    {
        try
        {
            if (_rdp!.GetOcx() is not IMsRdpClientNonScriptable5 control) return false;
            control.AllowPromptingForCredentials = false;
            return true;
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException)
        {
            _logger.LogWarning(
                "Could not switch off Windows' own password prompt: {ExceptionType} HResult={HResult:X8}",
                ex.GetType().Name, ex.HResult);
            return false;
        }
    }

    // --- Phase 16: viewport dimension injection + dynamic resize -------------

    /// <summary>
    /// Sets the viewport pixel dimensions measured from the WPF visual tree.
    /// Must be called AFTER the host is added to the visual tree and BEFORE ConnectAsync.
    /// <see cref="ConnectAsync"/> injects these values into
    /// <see cref="ConnectionContext.Properties"/> so <see cref="RdpConnectionConfigurator"/>
    /// sets DesktopWidth/Height to match the viewport instead of 1920x1080.
    /// </summary>
    public void SetViewportDimensions(int pixelWidth, int pixelHeight, double dpiPercent)
    {
        _viewportPixelWidth = pixelWidth;
        _viewportPixelHeight = pixelHeight;
        _dpiPercent = dpiPercent;
    }

    /// <summary>
    /// Dynamically updates the remote session resolution without reconnecting.
    /// Only callable after <c>OnLoginComplete</c> fires. Falls back to
    /// <c>SmartSizing=true</c> if the server does not support dynamic resolution
    /// (xrdp, RDP &lt; 8.1).
    /// [CITED: 16-RESEARCH.md Pattern 4, Pitfall 4, Pitfall 5]
    /// </summary>
    public void UpdateResolution(int pixelWidth, int pixelHeight, double dpiPercent)
    {
        if (_disposed || _rdp is null || !_loginComplete || _dynamicResizeFailed || _hasChosenSize) return;

        pixelWidth = ViewportMeasurement.ClampDesktopDimension(pixelWidth);
        pixelHeight = ViewportMeasurement.ClampDesktopDimension(pixelHeight);
        var (desktopScale, deviceScale) = ViewportMeasurement.GetScaleFactors(dpiPercent);

        try
        {
            // UpdateSessionDisplaySettings is on IMsRdpClient9 which the AxHost wraps.
            // Access via the generated wrapper — AxMsRdpClient9NotSafeForScripting
            // exposes this method directly from the interop assembly.
            _rdp.UpdateSessionDisplaySettings(
                (uint)pixelWidth, (uint)pixelHeight,
                (uint)pixelWidth, (uint)pixelHeight,
                0,  // orientation: landscape
                desktopScale, deviceScale);
        }
        catch (COMException ex)
        {
            // Server does not support dynamic resolution — fall back to SmartSizing.
            // T-16-03: _dynamicResizeFailed prevents repeated COMException spam.
            _dynamicResizeFailed = true;
            _logger.LogWarning(
                "UpdateSessionDisplaySettings not supported for {ConnectionId}: {ExceptionType} HResult=0x{HResult:X8} -- falling back to SmartSizing",
                ConnectionId, ex.GetType().Name, ex.HResult);
            // [CITED: audit C6] The fallback is itself an unguarded COM call inside a catch
            // block — sibling catch arms do NOT apply here, so a throw would escape to
            // OnResizeSettled (no try/catch) and hit the CrashDialog. Guard it in the same
            // defensive style as IsConnected.
            try { _rdp.AdvancedSettings9.SmartSizing = true; }
            catch (Exception fallbackEx) when (fallbackEx is COMException
                                                or AxHost.InvalidActiveXStateException
                                                or NullReferenceException)
            {
                _logger.LogWarning(
                    "SmartSizing fallback failed for {ConnectionId}: {ExceptionType} HResult={HResult:X8}",
                    ConnectionId, fallbackEx.GetType().Name, fallbackEx.HResult);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
        {
            // Unexpected error — log and disable dynamic resize for this session.
            _dynamicResizeFailed = true;
            _logger.LogWarning(
                "UpdateResolution unexpected error for {ConnectionId}: {ExceptionType} -- disabling dynamic resize",
                ConnectionId, ex.GetType().Name);
        }
    }

    // --- Helpers -------------------------------------------------------------

    /// <summary>
    /// Audit C1 fallback: bounded message-pumping wait for OnDisconnected during a
    /// dispose-while-connected. Pushes a nested dispatcher frame so COM events keep
    /// flowing (RDP-ACTIVEX-PITFALLS §3 — OnDisconnected only arrives while the STA
    /// pumps); a 100 ms <see cref="DispatcherTimer"/> ends the frame when the control
    /// reports disconnected or the deadline passes. Teardown proceeds regardless.
    /// </summary>
    private void PumpUntilDisconnected(TimeSpan timeout)
    {
        var frame = new DispatcherFrame();
        var deadline = DateTime.UtcNow + timeout;
        var timer = new DispatcherTimer(
            TimeSpan.FromMilliseconds(100),
            DispatcherPriority.Normal,
            (_, _) =>
            {
                if (!IsConnected || DateTime.UtcNow >= deadline)
                {
                    frame.Continue = false;
                }
            },
            Dispatcher.CurrentDispatcher);
        // Note: this DispatcherTimer ctor overload auto-starts — no explicit Start() needed.
        try { Dispatcher.PushFrame(frame); }
        finally { timer.Stop(); }
    }

    private static void AssertSta()
    {
        if (Thread.CurrentThread.GetApartmentState() != ApartmentState.STA)
        {
            throw new InvalidOperationException("RdpHostControl operation must run on STA thread.");
        }
    }
}
