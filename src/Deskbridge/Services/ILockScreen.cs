using Deskbridge.ViewModels;

namespace Deskbridge.Services;

/// <summary>
/// The cover shown while the app is locked. Implemented by <see cref="MainWindow"/> as its own
/// layer above everything else in the window. It is deliberately not a ContentDialog: all dialogs
/// share one host, and showing any other dialog would replace the lock screen.
/// </summary>
public interface ILockScreen
{
    /// <summary>True while the cover is on screen.</summary>
    bool IsShowing { get; }

    /// <summary>
    /// Covers the window, hides every session and disables everything underneath. When already
    /// showing, only moves the keyboard back to the password field.
    /// </summary>
    void Show(LockOverlayViewModel viewModel);

    /// <summary>Removes the cover and puts sessions, dialogs and focus back as they were.</summary>
    void Hide();
}
