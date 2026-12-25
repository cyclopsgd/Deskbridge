using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Forms.Integration;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

// Disambiguate between System.Drawing.Image (pulled via UseWindowsForms) and WPF's Image control.
using Image = System.Windows.Controls.Image;

namespace Deskbridge.Protocols.Rdp;

/// <summary>
/// Handles the WPF airspace problem for <see cref="WindowsFormsHost"/>-hosted RDP content.
/// Captures a bitmap snapshot via <c>PrintWindow(PW_CLIENTONLY)</c> when the user begins
/// a drag/resize (<c>WM_ENTERSIZEMOVE</c>), hides the WFH, shows the snapshot, and
/// restores on <c>WM_EXITSIZEMOVE</c>. Also provides a "hide-only" mode via
/// <see cref="HideWithoutSnapshot"/> for the Plan 04-03 reconnect overlay (D-07).
///
/// <para>Reference implementation copied from WINFORMS-HOST-AIRSPACE.md §ResizeSnapshotManager
/// (lines 196-342) with the additional multi-host registration + <c>HideWithoutSnapshot</c>
/// token API per plan D-13/D-14.</para>
///
/// <para>Thread-safety: all public members must be invoked on the STA UI thread.</para>
/// </summary>
public sealed class AirspaceSwapper : IDisposable
{
    private const int WM_ENTERSIZEMOVE = 0x0231;
    private const int WM_EXITSIZEMOVE = 0x0232;
    private const uint PW_CLIENTONLY = 0x00000001;
    private const uint PW_RENDERFULLCONTENT = 0x00000002;

    private readonly Dictionary<WindowsFormsHost, Image> _hosts = new();
    private readonly List<HwndSource> _hookedSources = new();
    private readonly ILogger<AirspaceSwapper> _logger;

    // Audit A6: the dispatcher that owns this instance, captured at construction.
    // AssertDispatcher checks against THIS dispatcher — checking
    // Dispatcher.CurrentDispatcher.CheckAccess() would be a tautology (always true).
    private readonly Dispatcher _dispatcher;
    private bool _inSizeMove;
    private bool _disposed;

    // Audit A4: dialog-scope depth counter. SnapshotAndHideAll/RestoreAll must be
    // called in balanced pairs; nesting is supported — only the OUTERMOST
    // SnapshotAndHideAll captures/hides and only the matching outermost RestoreAll
    // restores. Inner pairs are no-ops. Without this, a nested SnapshotAndHideAll
    // would overwrite _preDialogVisibility with the all-Collapsed state and the
    // outer RestoreAll's null-fallback would set EVERY host Visible (stacked live
    // RDP surfaces).
    private int _dialogDepth;

    // Dialog mode is derived from the depth counter so WndProc's dialog-mode guard
    // stays correct across nested dialog scopes.
    private bool InDialogMode => _dialogDepth > 0;

    // The visibility each host should have once nothing covers the viewport any more. Null while
    // hosts are free to show. There is one record for every reason to hide (a dialog, a window
    // drag, the lock), because those overlap: a dialog can be open when the app locks, and a
    // session can reconnect or the tab can change while either is up. Each reason keeping its own
    // copy is how a session ended up painted over the lock screen.
    private Dictionary<WindowsFormsHost, Visibility>? _wanted;

    private bool _locked;

    /// <summary>True while hosts must stay hidden, whatever their tab state.</summary>
    private bool IsSuppressed => _locked || InDialogMode || _inSizeMove;

    public AirspaceSwapper() : this(NullLogger<AirspaceSwapper>.Instance) { }

    public AirspaceSwapper(ILogger<AirspaceSwapper> logger)
    {
        _logger = logger;
        // Capture the owning dispatcher (the UI thread's) at construction so every
        // public member can assert affinity against it (audit A6). The NullLogger
        // convenience ctor chains here, so capture happens exactly once.
        _dispatcher = Dispatcher.CurrentDispatcher;
    }

    public void AttachToWindow(Window window)
    {
        ArgumentNullException.ThrowIfNull(window);
        ObjectDisposedException.ThrowIf(_disposed, this);
        AssertDispatcher();

        var source = (HwndSource?)PresentationSource.FromVisual(window)
            ?? HwndSource.FromHwnd(new WindowInteropHelper(window).EnsureHandle());
        if (source is null) return;

        // Idempotent: don't double-hook the same HwndSource.
        if (_hookedSources.Contains(source)) return;

        source.AddHook(WndProc);
        _hookedSources.Add(source);
    }

    public void RegisterHost(WindowsFormsHost host, Image overlay)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(overlay);
        ObjectDisposedException.ThrowIf(_disposed, this);
        AssertDispatcher();

        // Leave the picture alone if another host's snapshot is on it right now.
        if (!_hosts.ContainsValue(overlay)) overlay.Visibility = Visibility.Collapsed;
        overlay.IsHitTestVisible = false;
        overlay.Stretch = System.Windows.Media.Stretch.Fill;
        _hosts[host] = overlay;

        // A session can arrive while something covers the viewport (an automatic reconnect behind
        // a dialog or the lock screen). Remember what it wants and keep it hidden until then.
        if (_wanted is not null)
        {
            _wanted[host] = host.Visibility;
            host.Visibility = Visibility.Collapsed;
        }
    }

    /// <summary>
    /// Shows or hides a session. This is the only way the window should change a host's
    /// visibility: while a dialog, a window drag or the lock covers the viewport the request is
    /// remembered and applied when the last of them is gone.
    /// </summary>
    public void SetHostVisible(WindowsFormsHost host, bool visible)
    {
        ArgumentNullException.ThrowIfNull(host);
        ObjectDisposedException.ThrowIf(_disposed, this);
        AssertDispatcher();

        // Collapsed, never Hidden: Hidden has been observed to tear down the AxHost child HWND on
        // some servers (e.g. xrdp), which ends the live session.
        var wanted = visible ? Visibility.Visible : Visibility.Collapsed;
        if (_wanted is not null)
        {
            _wanted[host] = wanted;
            host.Visibility = Visibility.Collapsed;
            return;
        }
        host.Visibility = wanted;
    }

    /// <summary>
    /// Hides every session, including any that arrive later, until called with <c>false</c>.
    /// Takes no picture of the sessions and drops the ones a dialog or drag was holding: the
    /// point of the lock is that nothing of them can be seen.
    /// </summary>
    public void SetLocked(bool locked)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        AssertDispatcher();
        if (_locked == locked) return;

        if (locked)
        {
            BeginSuppression(takeSnapshot: false);
            _locked = true;
            ClearOverlays();
        }
        else
        {
            _locked = false;
            EndSuppressionIfClear();
        }
    }

    /// <summary>
    /// Hides every host that is showing and records what it should go back to. Hosts already
    /// hidden by an earlier reason keep the record that reason made.
    /// </summary>
    private int BeginSuppression(bool takeSnapshot)
    {
        if (_wanted is not null) return 0;
        _wanted = _hosts.Keys.ToDictionary(h => h, h => h.Visibility);

        var captured = 0;
        foreach (var (host, overlay) in _hosts)
        {
            // Skip background tabs: they are Collapsed already, and because all hosts share one
            // overlay image a background session's frame could replace the active one (audit A2).
            if (host.Visibility == Visibility.Collapsed) continue;

            if (takeSnapshot && CaptureHwnd(host) is { } snapshot)
            {
                overlay.Source = snapshot;
                overlay.Visibility = Visibility.Visible;
                captured++;
            }

            // Collapsed, not Hidden — see SetHostVisible.
            host.Visibility = Visibility.Collapsed;
        }
        return captured;
    }

    private void EndSuppressionIfClear()
    {
        if (IsSuppressed || _wanted is not { } wanted) return;
        _wanted = null;
        foreach (var host in _hosts.Keys)
        {
            if (wanted.TryGetValue(host, out var visibility)) host.Visibility = visibility;
        }
        ClearOverlays();
    }

    private void ClearOverlays()
    {
        foreach (var overlay in _hosts.Values)
        {
            overlay.Visibility = Visibility.Collapsed;
            overlay.Source = null;
        }
    }

    public void UnregisterHost(WindowsFormsHost host)
    {
        ArgumentNullException.ThrowIfNull(host);
        // Dispose-tolerant cleanup API — deliberately NOT ObjectDisposedException.ThrowIf
        // like its siblings: the audit-A3 teardown paths (OnTabClosedSync,
        // OnHostUnmounted's late fire-and-forget bookkeeping, the overlay-request
        // purge) can run during app shutdown after the DI container has disposed
        // this singleton; throwing would turn best-effort cleanup into a crash.
        // Dispose() already cleared _hosts, so returning is the correct no-op.
        if (_disposed) return;
        AssertDispatcher();
        _wanted?.Remove(host);
        // The overlay image is shared, so a picture of the session that just went away would stay
        // on screen if nothing else cleared it.
        if (_hosts.Remove(host, out var overlay) && overlay.Source is not null && !_hosts.ContainsValue(overlay))
        {
            overlay.Visibility = Visibility.Collapsed;
            overlay.Source = null;
        }
    }

    /// <summary>
    /// Dialog-scoped airspace bypass: captures a bitmap snapshot of every visible
    /// registered WFH via <see cref="CaptureHwnd"/>, shows the snapshot overlay,
    /// and collapses the WFH. Call before <c>ContentDialog.ShowAsync()</c> so the
    /// dialog renders on top of the frozen bitmap instead of behind the live HWND.
    /// Pair with <see cref="RestoreAll"/> in a <c>finally</c> block.
    ///
    /// <para>Contract (audit A4): must be called in balanced pairs with
    /// <see cref="RestoreAll"/>. Nesting is supported — only the outermost call
    /// captures the pre-dialog visibility and hides the hosts; inner calls are
    /// no-ops that merely increment the scope depth.</para>
    /// </summary>
    public void SnapshotAndHideAll()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        AssertDispatcher();

        if (++_dialogDepth > 1)
        {
            _logger.LogDebug("[airspace] Dialog: nested dialog scope (depth={Depth}) — snapshot already held", _dialogDepth);
            return;
        }

        var captured = BeginSuppression(takeSnapshot: true);

        _logger.LogDebug("[airspace] Dialog: snapshot taken, WFH visibility -> Collapsed (hosts={Count})", captured);
    }

    /// <summary>
    /// Restores every registered WFH to its pre-dialog visibility captured by
    /// <see cref="SnapshotAndHideAll"/>. Hides the snapshot overlays and clears
    /// the dialog-mode flag so <c>WM_ENTERSIZEMOVE</c> resumes normal operation.
    ///
    /// <para>Contract (audit A4): must be called in balanced pairs with
    /// <see cref="SnapshotAndHideAll"/>. Nesting is supported — only the outermost
    /// RestoreAll (depth 1→0) performs the actual restore; inner calls merely
    /// decrement the scope depth. An unbalanced call (depth already 0) logs a
    /// warning and is a no-op.</para>
    /// </summary>
    public void RestoreAll()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        AssertDispatcher();

        if (_dialogDepth == 0)
        {
            _logger.LogWarning("[airspace] Dialog: unbalanced RestoreAll — no matching SnapshotAndHideAll; ignoring");
            return;
        }

        if (--_dialogDepth > 0)
        {
            _logger.LogDebug("[airspace] Dialog: inner dialog scope closed (depth={Depth}) — restore deferred to outermost scope", _dialogDepth);
            return;
        }

        EndSuppressionIfClear();

        _logger.LogDebug("[airspace] Dialog: snapshot hidden, WFH visibility restored (hosts={Count})", _hosts.Count);
    }

    /// <summary>
    /// Tab-switch airspace bypass: captures a bitmap snapshot of a single visible WFH
    /// and shows its overlay Image. Does NOT hide the WFH itself -- the caller controls
    /// visibility. Returns <c>true</c> if the snapshot was taken successfully,
    /// <c>false</c> if the host was not registered, already collapsed, or capture failed.
    /// Call <see cref="ClearSingleHostSnapshot"/> after the incoming tab has painted.
    /// </summary>
    public bool SnapshotSingleHost(WindowsFormsHost host)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        AssertDispatcher();

        if (!_hosts.TryGetValue(host, out var overlay))
            return false;

        if (host.Visibility == Visibility.Collapsed)
            return false;

        var snapshot = CaptureHwnd(host);
        if (snapshot is null)
            return false;

        overlay.Source = snapshot;
        overlay.Visibility = Visibility.Visible;
        return true;
    }

    /// <summary>
    /// Clears the snapshot overlay set by <see cref="SnapshotSingleHost"/> for a
    /// single host after the incoming tab has painted.
    /// </summary>
    public void ClearSingleHostSnapshot(WindowsFormsHost host)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        AssertDispatcher();

        if (_hosts.TryGetValue(host, out var overlay))
        {
            overlay.Visibility = Visibility.Collapsed;
            overlay.Source = null;
        }
    }

    /// <summary>
    /// [CITED: audit A5] Invalidates in-flight drag snapshots after a DPI change.
    /// A cross-monitor drag is a size-move, so while <c>_inSizeMove</c> is true the
    /// overlay Images may hold bitmaps captured at the OLD monitor's DPI — with
    /// <c>Stretch=Fill</c> those would render visibly mis-scaled until WM_EXITSIZEMOVE.
    ///
    /// <para>The captured hosts are <see cref="Visibility.Collapsed"/> for the duration
    /// of the size-move (set in the WM_ENTERSIZEMOVE branch), so their child HWNDs are
    /// hidden and cannot be re-captured — <c>PrintWindow</c> on a hidden window returns
    /// a blank/black surface rather than a fresh frame. So rather than recapture, we
    /// clear the stale overlays (per the pre-existing "better blank than wrongly-scaled"
    /// principle): the viewport shows a plain frame for the remainder of the drag, and
    /// WM_EXITSIZEMOVE restores the live surface when the drag ends. This only affects
    /// the rare DPI-change-mid-drag window and self-corrects (review finding).
    /// No-op outside a size-move.</para>
    /// </summary>
    public void InvalidateSnapshots()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        AssertDispatcher();

        // Dialog snapshots are owned by the SnapshotAndHideAll/RestoreAll scope; a
        // DPI invalidation mid-dialog would clear the dialog snapshot.
        if (InDialogMode) return;

        if (!_inSizeMove || _wanted is null) return;

        foreach (var (host, overlay) in _hosts)
        {
            // Only hosts that were visible before the drag contributed a snapshot.
            if (!_wanted.TryGetValue(host, out var v) || v != Visibility.Visible) continue;
            overlay.Source = null;
            overlay.Visibility = Visibility.Collapsed;
        }

        _logger.LogDebug("[airspace] DPI change during size-move: stale drag snapshots cleared (hosts={Count})", _hosts.Count);
    }

    /// <summary>
    /// Hides the given WFH without capturing a bitmap snapshot. Returns an
    /// <see cref="IDisposable"/> whose <see cref="IDisposable.Dispose"/> restores
    /// <see cref="UIElement.Visibility"/> to <see cref="Visibility.Visible"/>.
    /// Used by the Plan 04-03 reconnect overlay (D-07) — session is already gone, so
    /// no snapshot is meaningful.
    /// </summary>
    public IDisposable HideWithoutSnapshot(WindowsFormsHost host)
    {
        ArgumentNullException.ThrowIfNull(host);
        ObjectDisposedException.ThrowIf(_disposed, this);
        AssertDispatcher();

        var previous = host.Visibility;
        host.Visibility = Visibility.Collapsed;
        return new RestoreVisibilityToken(host, previous);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        foreach (var src in _hookedSources)
        {
            try { src.RemoveHook(WndProc); } catch { /* best-effort */ }
        }
        _hookedSources.Clear();
        _hosts.Clear();
        _wanted = null;
        _locked = false;
        _dialogDepth = 0;
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_ENTERSIZEMOVE && !_inSizeMove)
        {
            // When a dialog or the lock already hides the sessions this records nothing new; it
            // only makes sure they stay hidden until the drag is over as well.
            var captured = BeginSuppression(takeSnapshot: true);
            _inSizeMove = true;
            _logger.LogDebug("[airspace] ENTERSIZEMOVE: snapshot taken, WFH visibility -> Collapsed (hosts={Count})", captured);
        }
        else if (msg == WM_EXITSIZEMOVE && _inSizeMove)
        {
            _inSizeMove = false;
            EndSuppressionIfClear();
            _logger.LogDebug("[airspace] EXITSIZEMOVE: WFH visibility restored (hosts={Count})", _hosts.Count);
        }
        return IntPtr.Zero;
    }

    private static BitmapSource? CaptureHwnd(WindowsFormsHost host)
    {
        var child = host.Child;
        if (child is null || !child.IsHandleCreated) return null;

        IntPtr hwnd = child.Handle;
        if (!GetClientRect(hwnd, out RECT rc) || rc.Width <= 0 || rc.Height <= 0) return null;

        IntPtr hdcWin = IntPtr.Zero, hdcMem = IntPtr.Zero, hBmp = IntPtr.Zero;
        try
        {
            hdcWin = GetDC(hwnd);
            if (hdcWin == IntPtr.Zero) return null;

            hdcMem = CreateCompatibleDC(hdcWin);
            if (hdcMem == IntPtr.Zero) return null;

            hBmp = CreateCompatibleBitmap(hdcWin, rc.Width, rc.Height);
            if (hBmp == IntPtr.Zero) return null;

            var hOld = SelectObject(hdcMem, hBmp);
            var ok = PrintWindow(hwnd, hdcMem, PW_CLIENTONLY | PW_RENDERFULLCONTENT);
            SelectObject(hdcMem, hOld);

            if (!ok) return null;

            var bmpSrc = Imaging.CreateBitmapSourceFromHBitmap(
                hBmp, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            bmpSrc.Freeze();
            return bmpSrc;
        }
        finally
        {
            if (hBmp != IntPtr.Zero) DeleteObject(hBmp);
            if (hdcMem != IntPtr.Zero) DeleteDC(hdcMem);
            if (hdcWin != IntPtr.Zero) ReleaseDC(hwnd, hdcWin);
        }
    }

    private void AssertDispatcher()
    {
        // Audit A6: assert against the dispatcher captured in the ctor, not
        // Dispatcher.CurrentDispatcher (which is created on demand for the calling
        // thread, so CheckAccess() against it is always true).
        if (!_dispatcher.CheckAccess())
        {
            throw new InvalidOperationException("AirspaceSwapper must be invoked on the UI dispatcher thread that constructed it.");
        }
    }

    private sealed class RestoreVisibilityToken : IDisposable
    {
        private readonly WindowsFormsHost _host;
        private readonly Visibility _previous;
        private bool _disposed;
        public RestoreVisibilityToken(WindowsFormsHost host, Visibility previous)
        {
            _host = host;
            _previous = previous;
        }
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            // WR-03 fix: restore to the actual captured previous value, not a forced
            // Visible. If the caller had a legitimate reason for Collapsed before
            // (e.g. a WM_ENTERSIZEMOVE drag in progress, or D-12 single-host policy),
            // flipping back to Visible would briefly expose the live RDP surface on
            // top of the snapshot overlay. Preserve the original state instead.
            _host.Visibility = _previous;
        }
    }

    // --- P/Invoke ------------------------------------------------------------

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PrintWindow(IntPtr hwnd, IntPtr hdcBlt, uint nFlags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetClientRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int w, int h);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr hdc, IntPtr hgdiobj);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(IntPtr hObject);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left, Top, Right, Bottom;
        public readonly int Width => Right - Left;
        public readonly int Height => Bottom - Top;
    }
}
