using System.Windows;
using System.Windows.Controls;
using Deskbridge.Core.Services;
using Wpf.Ui.Controls;

namespace Deskbridge.Dialogs;

/// <summary>
/// Asks for a computer to connect to once (Ctrl+T). Enter connects, which is what
/// <c>DefaultButton="Primary"</c> does for a single text field.
/// </summary>
public partial class QuickConnectDialog : ContentDialog
{
    public QuickConnectDialog(ContentDialogHost host) : base(host)
    {
        InitializeComponent();
        Loaded += (_, _) => TargetBox.Focus();
    }

    /// <summary>What was typed, or null while it can't be a computer name.</summary>
    public QuickConnectTarget? Target { get; private set; }

    private void TargetBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        Target = QuickConnectTarget.Parse(TargetBox.Text);
        ErrorText.Visibility = Visibility.Collapsed;
    }

    protected override void OnButtonClick(ContentDialogButton button)
    {
        // Not IsPrimaryButtonEnabled: WPF-UI hides a disabled button and makes Enter cancel.
        if (button == ContentDialogButton.Primary && Target is null)
        {
            ErrorText.Visibility = Visibility.Visible;
            return;
        }
        base.OnButtonClick(button);
    }
}
