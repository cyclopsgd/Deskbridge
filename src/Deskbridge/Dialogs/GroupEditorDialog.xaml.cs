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
