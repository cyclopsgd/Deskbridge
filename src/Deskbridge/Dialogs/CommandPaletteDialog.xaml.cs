using System.Windows.Controls;
using System.Windows.Input;
using Deskbridge.ViewModels;
using Wpf.Ui;
using Wpf.Ui.Controls;

namespace Deskbridge.Dialogs;

/// <summary>
/// Phase 6 Plan 06-03 (CMD-01): the command palette (Ctrl+Shift+P). The keyboard stays in the search
/// field: arrows move the selection, Enter or a click picks a row, Esc closes. Picking only closes
/// the dialog; <see cref="MainWindow"/> then runs <see cref="CommandPaletteViewModel.Picked"/>.
/// </summary>
public partial class CommandPaletteDialog : ContentDialog
{
    private const int PageSize = 8;

    public CommandPaletteDialog(CommandPaletteViewModel vm, IContentDialogService dialogService)
        : base(dialogService.GetDialogHostEx())
    {
        ArgumentNullException.ThrowIfNull(vm);
        ArgumentNullException.ThrowIfNull(dialogService);

        ViewModel = vm;
        DataContext = vm;
        InitializeComponent();

        Loaded += (_, _) => SearchBox.Focus();
        PreviewKeyDown += Dialog_PreviewKeyDown;
        ResultList.SelectionChanged += (_, _) =>
        {
            if (ResultList.SelectedItem is { } row) ResultList.ScrollIntoView(row);
        };
    }

    public CommandPaletteViewModel ViewModel { get; }

    // WPF-UI Issue #1404: unhandled, Enter would press the dialog's primary button even though
    // there is no footer.
    internal void Dialog_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Enter:
                Pick();
                break;
            case Key.Escape:
                Hide();
                break;
            case Key.Up:
                ViewModel.MoveSelection(-1);
                break;
            case Key.Down:
                ViewModel.MoveSelection(1);
                break;
            case Key.PageUp:
                ViewModel.MoveSelection(-PageSize);
                break;
            case Key.PageDown:
                ViewModel.MoveSelection(PageSize);
                break;
            default:
                return;
        }
        e.Handled = true;
    }

    private void Row_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is not ListBoxItem { DataContext: CommandPaletteRowViewModel row }) return;
        ViewModel.SelectedItem = row;
        Pick();
        e.Handled = true;
    }

    private void Pick()
    {
        if (ViewModel.Pick()) Hide();
    }
}
