using System.Windows.Input;
using Wpf.Ui.Controls;

namespace Deskbridge.Dialogs;

/// <summary>
/// Credential prompt dialog for <c>CredentialMode.Prompt</c> connections. Shows
/// hostname (read-only), username, domain, and password fields. Credentials
/// entered here are one-time and are NOT persisted to Windows Credential Manager.
///
/// <para><b>Pitfall 1</b>: BasedOn style in XAML Resources for custom ContentDialog subclass.</para>
/// <para><b>Pitfall 8</b>: PreviewKeyDown intercepts Enter in TextBox fields to prevent
/// premature Primary button activation (WPF-UI Discussion #1404).</para>
/// </summary>
public partial class CredentialPromptDialog : ContentDialog
{
    /// <summary>Username entered by the user (read after dialog closes).</summary>
    public string EnteredUsername => UsernameBox.Text;

    /// <summary>Domain entered by the user (read after dialog closes).</summary>
    public string EnteredDomain => DomainBox.Text;

    private bool _isPinMode;

    /// <summary>Password or PIN entered by the user (read after dialog closes).</summary>
    public string EnteredPassword => _isPinMode ? PinField.Pin : PasswordBox.Password;

    /// <summary>Save the password for next time.</summary>
    public bool Remember => RememberBox.IsChecked == true;

    public CredentialPromptDialog(
        ContentDialogHost dialogHost,
        string hostname,
        string? prefillUsername = null,
        string? prefillDomain = null,
        bool canRemember = false)
        : base(dialogHost)
    {
        InitializeComponent();

        HostnameText.Text = hostname;

        if (!string.IsNullOrEmpty(prefillUsername))
            UsernameBox.Text = prefillUsername;

        if (!string.IsNullOrEmpty(prefillDomain))
            DomainBox.Text = prefillDomain;

        if (canRemember) RememberBox.Visibility = System.Windows.Visibility.Visible;

        PreviewKeyDown += Dialog_PreviewKeyDown;

        // Focus the appropriate field on load: if username is pre-filled, focus
        // password; otherwise focus username.
        Loaded += (_, _) =>
        {
            if (!string.IsNullOrEmpty(prefillUsername))
                PasswordBox.Focus();
            else
                UsernameBox.Focus();
        };
    }

    /// <summary>
    /// Switches the dialog to PIN mode — hides the PasswordBox and shows the
    /// 6-cell PinInputControl instead.
    /// </summary>
    public void UsePinMode()
    {
        _isPinMode = true;
        PasswordBox.Visibility = System.Windows.Visibility.Collapsed;
        PasswordLabel.Visibility = System.Windows.Visibility.Collapsed;
        PinField.Visibility = System.Windows.Visibility.Visible;
        Loaded += (_, _) => PinField.FocusFirst();
    }

    /// <summary>
    /// Hides the username and domain fields — used when repurposing this dialog
    /// as a password/PIN verification prompt (e.g. disable password confirmation).
    /// </summary>
    public void HideUsernameAndDomain()
    {
        UsernameBox.Visibility = System.Windows.Visibility.Collapsed;
        DomainBox.Visibility = System.Windows.Visibility.Collapsed;
        // Also hide the labels above them
        foreach (var child in Fields.Children)
        {
            if (child is System.Windows.Controls.TextBlock tb &&
                (tb.Text == "Username" || tb.Text == "Domain"))
                tb.Visibility = System.Windows.Visibility.Collapsed;
        }

        Loaded += (_, _) => PasswordBox.Focus();
    }

    /// <summary>Enter in the user name goes on to the password. In the password it signs in.</summary>
    private void Dialog_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || !UsernameBox.IsKeyboardFocusWithin) return;
        PasswordBox.Focus();
        e.Handled = true;
    }
}
