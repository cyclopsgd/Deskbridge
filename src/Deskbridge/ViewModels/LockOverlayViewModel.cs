using System.Windows.Threading;
using CommunityToolkit.Mvvm.Input;
using Deskbridge.Core.Interfaces;

namespace Deskbridge.ViewModels;

/// <summary>
/// Phase 6 Plan 06-04 (SEC-01 / SEC-02) ViewModel for
/// <see cref="Deskbridge.Views.LockScreenView"/>. Handles two modes:
///
/// <list type="bullet">
/// <item><b>First-run setup</b> (<see cref="IsFirstRun"/> true) — two password fields,
/// validates minimum length (8) + match, then writes the hash via
/// <see cref="IMasterPasswordService.SetMasterPassword"/> and raises <see cref="UnlockSucceeded"/>.</item>
/// <item><b>Unlock</b> (<see cref="IsFirstRun"/> false) — single password field,
/// calls <see cref="IMasterPasswordService.VerifyMasterPassword"/>. On failure shows the
/// UI-SPEC copy, clears the password, and raises <see cref="RequestFocusPassword"/> so
/// the dialog re-focuses the input.</item>
/// </list>
///
/// <para><b>T-06-05:</b> passwords are stored in a plain <see cref="string"/> (SecureString
/// is banned by CLAUDE.md — DE0001). The best available mitigation is tight lifetime scope:
/// <see cref="Unlock"/> clears <see cref="Password"/> and <see cref="ConfirmPassword"/>
/// immediately after the KDF call returns so the GC can reclaim the backing chars.</para>
///
/// <para>Copy strings are pulled verbatim from UI-SPEC §Lock Overlay Copywriting (lines 398-420)
/// — any change should update the UI-SPEC and the test assertions together.</para>
/// </summary>
public partial class LockOverlayViewModel : ObservableObject
{
    private readonly IMasterPasswordService _masterPassword;

    /// <summary>Raised when the user's credentials are accepted. The dialog hides itself on this signal.</summary>
    public event EventHandler? UnlockSucceeded;

    /// <summary>Raised on the first run when the person chose not to have a password.</summary>
    public event EventHandler? PasswordDeclined;

    /// <summary>Raised after a failed unlock so the code-behind can re-focus the password field.</summary>
    public event EventHandler? RequestFocusPassword;

    public LockOverlayViewModel(IMasterPasswordService masterPassword)
    {
        ArgumentNullException.ThrowIfNull(masterPassword);
        _masterPassword = masterPassword;
        IsFirstRun = !masterPassword.IsMasterPasswordSet();

        // In unlock mode, read the stored authMode so the UI adapts (PIN vs password input).
        // In first-run mode, default to password — user can switch via radio buttons.
        if (!IsFirstRun)
        {
            IsPinMode = masterPassword.GetAuthMode() == "pin";
            IsPasswordMode = !IsPinMode;

            if (masterPassword.IsPasswordFileDamaged())
            {
                CanEnter = false;
                ErrorMessage = "The saved password can't be read, so nothing can unlock Deskbridge. "
                    + "To choose a new one, close the app and delete auth.json in %AppData%\\Deskbridge. "
                    + "Your connections are kept.";
            }
            else
            {
                WaitIfNeeded();
            }
        }
    }

    /// <summary>False while guesses are being slowed down, or when no password could work.</summary>
    [ObservableProperty]
    public partial bool CanEnter { get; set; } = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BodyCopy))]
    [NotifyPropertyChangedFor(nameof(ButtonCopy))]
    [NotifyPropertyChangedFor(nameof(PasswordPlaceholder))]
    public partial bool IsFirstRun { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BodyCopy))]
    [NotifyPropertyChangedFor(nameof(ButtonCopy))]
    [NotifyPropertyChangedFor(nameof(PasswordPlaceholder))]
    public partial bool IsPinMode { get; set; }

    [ObservableProperty]
    public partial bool IsPasswordMode { get; set; } = true;

    partial void OnIsPinModeChanged(bool value)
    {
        IsPasswordMode = !value;
    }

    [ObservableProperty]
    public partial string Password { get; set; } = "";

    [ObservableProperty]
    public partial string ConfirmPassword { get; set; } = "";

    [ObservableProperty]
    public partial string? ErrorMessage { get; set; }

    /// <summary>After several wrong guesses, switches the fields off and counts down.</summary>
    private void WaitIfNeeded()
    {
        if (!ShowWait()) return;
        CanEnter = false;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        timer.Tick += (_, _) =>
        {
            if (ShowWait()) return;
            timer.Stop();
            ErrorMessage = null;
            CanEnter = true;
        };
        timer.Start();

        bool ShowWait()
        {
            if (WaitMessage(_masterPassword) is not { } message) return false;
            ErrorMessage = message;
            return true;
        }
    }

    /// <summary>Says how long no password is accepted after several wrong ones, or null.</summary>
    internal static string? WaitMessage(IMasterPasswordService passwords)
    {
        var left = passwords.RemainingWait;
        if (left <= TimeSpan.Zero) return null;
        var text = left >= TimeSpan.FromMinutes(1)
            ? $"{(int)left.TotalMinutes}:{left.Seconds:00} minutes"
            : $"{Math.Ceiling(left.TotalSeconds)} seconds";
        return $"Too many wrong tries. Try again in {text}.";
    }

    // -------------- copy (UI-SPEC §Lock Overlay Copywriting lines 398-420) --------------

    public string BodyCopy => IsFirstRun
        ? (IsPinMode
            ? "Set a 6-digit PIN to protect your connections. This PIN cannot be recovered — choose something memorable."
            : "Set a master password to protect your connections. This password cannot be recovered — choose something memorable.")
        : (IsPinMode
            ? "Locked. Enter your PIN to continue."
            : "Locked. Enter your master password to continue.");

    public string ButtonCopy => IsFirstRun
        ? (IsPinMode ? "Set PIN" : "Set Password")
        : "Unlock";

    public string PasswordPlaceholder => IsFirstRun
        ? (IsPinMode ? "6-digit PIN" : "New master password")
        : (IsPinMode ? "PIN" : "Master password");

    // -------------- command --------------

    /// <summary>
    /// Only while choosing a password. Nobody should be stuck on this screen, and Settings can
    /// turn the password on later.
    /// </summary>
    [RelayCommand]
    private void ContinueWithoutPassword()
    {
        if (!IsFirstRun) return;
        Password = ConfirmPassword = "";
        PasswordDeclined?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// First-run path: validates length ≥8 + match, writes hash, raises UnlockSucceeded.
    /// Unlock path: verifies against stored hash, raises UnlockSucceeded on match.
    /// On validation failure sets <see cref="ErrorMessage"/> to UI-SPEC copy and leaves
    /// the state untouched so the user can retry.
    /// </summary>
    [RelayCommand]
    public void Unlock()
    {
        ErrorMessage = null;

        if (IsFirstRun)
        {
            if (IsPinMode)
            {
                // PIN: exactly 6 digits
                if (Password.Length != 6 || !Password.All(char.IsDigit))
                {
                    ErrorMessage = "PIN must be exactly 6 digits.";
                    return;
                }
                if (!string.Equals(Password, ConfirmPassword, StringComparison.Ordinal))
                {
                    ErrorMessage = "PINs do not match.";
                    return;
                }
                _masterPassword.SetMasterPassword(Password, "pin");
            }
            else
            {
                // Password: 8+ chars
                if (Password.Length < 8)
                {
                    ErrorMessage = "Password must be at least 8 characters.";
                    return;
                }
                if (!string.Equals(Password, ConfirmPassword, StringComparison.Ordinal))
                {
                    ErrorMessage = "Passwords do not match.";
                    return;
                }
                _masterPassword.SetMasterPassword(Password, "password");
            }

            // T-06-05: scrub in-memory password ASAP — best-effort since SecureString is banned.
            Password = "";
            ConfirmPassword = "";
            UnlockSucceeded?.Invoke(this, EventArgs.Empty);
            return;
        }

        if (!CanEnter) return;
        if (!_masterPassword.VerifyMasterPassword(Password))
        {
            ErrorMessage = IsPinMode ? "Incorrect PIN. Try again." : "Incorrect password. Try again.";
            Password = "";
            WaitIfNeeded();
            RequestFocusPassword?.Invoke(this, EventArgs.Empty);
            return;
        }

        Password = "";
        UnlockSucceeded?.Invoke(this, EventArgs.Empty);
    }
}
