using System.Windows;
using System.Windows.Controls;
using System.Windows.Forms.Integration;
using System.Windows.Threading;
using Deskbridge.Core.Interfaces;
using Deskbridge.Protocols.Rdp;

namespace Deskbridge.Services;

/// <summary>
/// The part of the window that holds the sessions, and the only code that decides which one can be
/// seen. A session's view shows when its tab is the active one and no reconnect overlay is open for
/// it. <see cref="AirspaceSwapper"/> adds one more condition, that no dialog, window drag or lock
/// screen covers the window, and remembers the answer until it is gone.
///
/// <para>A view is added once and never moved: re-parenting a WindowsFormsHost destroys its window
/// handle and ends the session (WINFORMS-HOST-AIRSPACE §Option 3).</para>
/// </summary>
public sealed class SessionViewport
{
    private readonly Panel _container;
    private readonly Image _snapshot;
    private readonly AirspaceSwapper _airspace;

    // Keyed by host, not by connection: while an old session is still ending, the same connection
    // can already be open again.
    private readonly Dictionary<IProtocolHost, (Guid Id, WindowsFormsHost View)> _views =
        new(ReferenceEqualityComparer.Instance);

    private readonly Dictionary<Guid, FrameworkElement> _overlays = new();
    private Guid _activeId;

    public SessionViewport(Panel container, Image snapshot, AirspaceSwapper airspace)
    {
        _container = container;
        _snapshot = snapshot;
        _airspace = airspace;
    }

    /// <summary>
    /// Adds a new session's view. On return its window handle exists, which the RDP control needs
    /// before it can connect, but it only shows if it is this session's turn to.
    /// </summary>
    public void Mount(Guid connectionId, IProtocolHost host, WindowsFormsHost view)
    {
        RemoveViews(connectionId);

        _views[host] = (connectionId, view);
        _container.Children.Add(view);
        _container.UpdateLayout();  // creates the window handle; a collapsed view would not get one
        _airspace.RegisterHost(view, _snapshot);
        Apply();
    }

    /// <summary>Removes one session's view. Safe after the host was disposed.</summary>
    public void Remove(IProtocolHost host)
    {
        if (!_views.Remove(host, out var entry)) return;
        _airspace.UnregisterHost(entry.View);
        _container.Children.Remove(entry.View);
    }

    /// <summary>The tab is gone: removes its view and its overlay.</summary>
    public void RemoveConnection(Guid connectionId)
    {
        RemoveViews(connectionId);
        CloseOverlay(connectionId);
    }

    /// <summary>
    /// Covers a session that dropped. Its dead view is removed, not hidden; a successful reconnect
    /// mounts a new one, which stays hidden until <see cref="CloseOverlay"/>.
    /// </summary>
    public void ShowOverlay(Guid connectionId, FrameworkElement overlay)
    {
        RemoveViews(connectionId);
        CloseOverlay(connectionId);
        _overlays[connectionId] = overlay;
        _container.Children.Add(overlay);
        Panel.SetZIndex(overlay, 1000);
        Apply();
    }

    public void CloseOverlay(Guid connectionId)
    {
        if (!_overlays.Remove(connectionId, out var overlay)) return;
        _container.Children.Remove(overlay);
        Apply();
    }

    /// <summary>Shows the given tab. <see cref="Guid.Empty"/> when no tab is open.</summary>
    public void Activate(Guid connectionId)
    {
        var outgoing = _views.Values.FirstOrDefault(v => v.Id == _activeId).View;
        var switching = _activeId != connectionId;
        _activeId = connectionId;

        // STAB-02: a picture of the old session covers the moment between hiding it and the new
        // one having painted.
        var covered = switching
            && outgoing is { Visibility: Visibility.Visible }
            && _views.Values.Any(v => v.Id == connectionId)
            && _airspace.SnapshotSingleHost(outgoing);

        Apply();

        if (covered)
        {
            _container.Dispatcher.InvokeAsync(
                () => _airspace.ClearSingleHostSnapshot(outgoing!), DispatcherPriority.Loaded);
        }
    }

    private void Apply()
    {
        foreach (var (id, view) in _views.Values)
        {
            var show = id == _activeId && !_overlays.ContainsKey(id);
            _airspace.SetHostVisible(view, show);
            // A hidden view that stays enabled can still receive keystrokes meant for another
            // session (WINFORMS-HOST-AIRSPACE).
            view.IsEnabled = show;
        }

        foreach (var (id, overlay) in _overlays)
        {
            overlay.Visibility = id == _activeId ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private void RemoveViews(Guid connectionId)
    {
        foreach (var host in _views.Where(v => v.Value.Id == connectionId).Select(v => v.Key).ToList())
        {
            Remove(host);
        }
    }
}
