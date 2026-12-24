using System.Windows.Input;
using Deskbridge.ViewModels;
using Wpf.Ui.Controls;

namespace Deskbridge.Dialogs;

public partial class GroupEditorDialog : ContentDialog
{
    private readonly GroupEditorViewModel _viewModel;

    public GroupEditorDialog(
        ContentDialogHost dialogHost,
        GroupEditorViewModel viewModel)
        : base(dialogHost)
    {
        _viewModel = viewModel;
        DataContext = viewModel;
        InitializeComponent();
        PreviewKeyDown += Dialog_PreviewKeyDown;
    }

    // Pitfall §1: Enter inside a TextBox prematurely triggers the Primary button
    // when DefaultButton=Primary. Swallow Enter when focus is in a text input so
    // typing/multi-line entry doesn't commit the dialog by accident.
    private static void Dialog_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter &&
            Keyboard.FocusedElement is System.Windows.Controls.Primitives.TextBoxBase
                or System.Windows.Controls.PasswordBox
                or Wpf.Ui.Controls.PasswordBox)
            e.Handled = true;
    }

    /// <summary>Saves first and closes only if that worked. The reason shows below the fields.</summary>
    protected override void OnButtonClick(ContentDialogButton button)
    {
        if (button == ContentDialogButton.Primary)
        {
            _viewModel.SetPassword(GroupPasswordBox.Password);
            if (!_viewModel.Save()) return;
        }
        base.OnButtonClick(button);
    }
}
