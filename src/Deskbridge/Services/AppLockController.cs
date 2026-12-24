using Deskbridge.Core.Events;
using Deskbridge.Core.Interfaces;
using Deskbridge.Core.Models;
using Deskbridge.ViewModels;
using Serilog;

namespace Deskbridge.Services;

/// <summary>
/// Locks and unlocks the app. Every trigger (idle timer, Windows lock, Ctrl+L, minimise, start-up)
/// arrives here as an <see cref="AppLockedEvent"/> or a direct call.
///
/// <para>The cover goes up in the same dispatcher turn as the request, before anything is awaited,
/// so nothing can be clicked or typed between "locked" and "covered". Sessions stay connected
/// behind it.</para>
/// </summary>
public sealed class AppLockController
{
    private readonly IAppLockState _lockState;
    private readonly IEventBus _bus;
    private readonly IAuditLogger _audit;
    private readonly Func<LockOverlayViewModel> _viewModelFactory;
    private readonly ILockScreen _screen;

    public AppLockController(
        IAppLockState lockState,
        IEventBus bus,
        IAuditLogger audit,
        Func<LockOverlayViewModel> viewModelFactory,
        ILockScreen screen,
        bool requireMasterPassword = true)
    {
        ArgumentNullException.ThrowIfNull(lockState);
        ArgumentNullException.ThrowIfNull(bus);
        ArgumentNullException.ThrowIfNull(audit);
        ArgumentNullException.ThrowIfNull(viewModelFactory);
        ArgumentNullException.ThrowIfNull(screen);

        _lockState = lockState;
        _bus = bus;
        _audit = audit;
        _viewModelFactory = viewModelFactory;
        _screen = screen;
        RequireMasterPassword = requireMasterPassword;

        _bus.Subscribe<AppLockedEvent>(this, e => _ = LockAsync(e.Reason));
        _bus.Subscribe<SecuritySettingsChangedEvent>(this, e => RequireMasterPassword = e.Security.RequireMasterPassword);
    }

    /// <summary>When false every lock request is ignored: there is no password to unlock with.</summary>
    public bool RequireMasterPassword { get; set; }

    /// <summary>
    /// Locks the app. When it is already locked this only makes sure the cover is really there.
    /// </summary>
    public async Task LockAsync(LockReason reason)
    {
        if (!RequireMasterPassword) return;

        var alreadyLocked = _lockState.IsLocked;
        if (!alreadyLocked) _lockState.Lock();
        if (!_screen.IsShowing) ShowScreen();
        if (alreadyLocked) return;

        await AuditAsync(AuditAction.AppLocked, reason.ToString());
    }

    /// <summary>Unlocks the app after the password was accepted. Does nothing when not locked.</summary>
    public Task UnlockAsync() => UnlockAsync(reason: null);

    /// <summary>
    /// The person turned the password off: stop accepting lock requests, and lift the cover if it
    /// is up, because nothing could unlock it any more.
    /// </summary>
    public Task ForceDisableAsync()
    {
        RequireMasterPassword = false;
        return UnlockAsync(reason: "PasswordDisabled");
    }

    /// <summary>
    /// Called once the window is on screen. The first time ever, the same cover asks the person to
    /// choose a password.
    /// </summary>
    public Task EnsureLockedOnStartupAsync() => LockAsync(LockReason.Manual);

    private void ShowScreen()
    {
        var viewModel = _viewModelFactory();
        viewModel.UnlockSucceeded += async (_, _) => await UnlockAsync();
        viewModel.PasswordDeclined += async (_, _) =>
        {
            await ForceDisableAsync();
            _bus.Publish(new PasswordDeclinedEvent());
        };
        _screen.Show(viewModel);
    }

    private async Task UnlockAsync(string? reason)
    {
        _screen.Hide();
        if (!_lockState.IsLocked) return;

        _lockState.Unlock();
        _bus.Publish(new AppUnlockedEvent());
        await AuditAsync(AuditAction.AppUnlocked, reason);
    }

    private async Task AuditAsync(AuditAction action, string? code)
    {
        try
        {
            await _audit.LogAsync(new AuditRecord(
                Ts: DateTime.UtcNow.ToString("O"),
                Type: action.ToString(),
                ConnectionId: null,
                User: Environment.UserName,
                Outcome: "success",
                ErrorCode: code));
        }
        catch (Exception ex)
        {
            // A full disk must not stop the app from locking or unlocking.
            Log.Warning(ex, "Failed to write the {Action} audit record", action);
        }
    }
}
