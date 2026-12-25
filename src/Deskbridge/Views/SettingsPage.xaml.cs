using System.Windows.Controls.Primitives;
using System.Windows.Input;

namespace Deskbridge.Views;

/// <summary>The settings page. Every option saves and applies as soon as it is changed.</summary>
public partial class SettingsPage : UserControl
{
    public SettingsPage()
    {
        InitializeComponent();
        SizeChanged += (_, e) => PageContent.Margin = HomePage.PageMargin(e.NewSize.Width);
    }

    /// <summary>The window shows the dialog, because it needs the dialog host.</summary>
    public event EventHandler? ChangePasswordRequested;

    private void ChangePassword_Click(object sender, RoutedEventArgs e) =>
        ChangePasswordRequested?.Invoke(this, EventArgs.Empty);

    private void TransferButton_Click(object sender, RoutedEventArgs e)
    {
        var menu = TransferButton.ContextMenu!;
        menu.PlacementTarget = TransferButton;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    /// <summary>The wheel scrolls the page. Over a closed drop-down it would otherwise change the setting.</summary>
    private void ComboBox_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (sender is ComboBox { IsDropDownOpen: true }) return;
        Scroller.ScrollToVerticalOffset(Scroller.VerticalOffset - e.Delta);
        e.Handled = true;
    }
}
