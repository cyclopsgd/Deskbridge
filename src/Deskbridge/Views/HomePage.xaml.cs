using System.Windows.Input;
using Deskbridge.ViewModels;

namespace Deskbridge.Views;

/// <summary>The home page. What it shows and does is in <see cref="HomeViewModel"/>.</summary>
public partial class HomePage : UserControl
{
    private const double NarrowPage = 560;
    private const double ThreeColumns = 880;

    public static readonly DependencyProperty CardColumnsProperty = DependencyProperty.Register(
        nameof(CardColumns), typeof(int), typeof(HomePage), new PropertyMetadata(3));

    public HomePage()
    {
        InitializeComponent();
        SizeChanged += (_, e) =>
        {
            CardColumns = e.NewSize.Width < NarrowPage ? 1 : e.NewSize.Width < ThreeColumns ? 2 : 3;
            PageContent.Margin = PageMargin(e.NewSize.Width);
        };
    }

    /// <summary>How many recent computers fit next to each other.</summary>
    public int CardColumns
    {
        get => (int)GetValue(CardColumnsProperty);
        set => SetValue(CardColumnsProperty, value);
    }

    /// <summary>The space around a page. A small window has none to spare.</summary>
    internal static Thickness PageMargin(double width) =>
        width < NarrowPage ? new Thickness(20, 20, 20, 16) : new Thickness(40, 32, 40, 28);

    /// <summary>Puts the keyboard in the box, with what is in it selected.</summary>
    public void FocusBox()
    {
        AddressBox.Focus();
        AddressBox.SelectAll();
    }

    private void AddressBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (DataContext is not HomeViewModel home) return;
        switch (e.Key)
        {
            case Key.Down:
                home.MoveSelection(1);
                break;
            case Key.Up:
                home.MoveSelection(-1);
                break;
            case Key.Enter:
                home.ConnectCommand.Execute(null);
                break;
            case Key.Escape when home.Text.Length > 0:
                home.Text = "";
                break;
            default:
                return;
        }
        e.Handled = true;
    }

    private void Match_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is HomeViewModel home && sender is FrameworkElement { DataContext: HomeItem item })
            home.OpenCommand.Execute(item);
    }
}
