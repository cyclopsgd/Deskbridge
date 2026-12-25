using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Deskbridge.ViewModels;

namespace Deskbridge.Views;

/// <summary>
/// The lock screen: unlocking, and choosing a password or PIN the first time. <see cref="MainWindow"/>
/// keeps one of these above everything else in the window and gives it a new
/// <see cref="LockOverlayViewModel"/> each time the app locks.
/// </summary>
public partial class LockScreenView : UserControl
{
    private LockOverlayViewModel? _viewModel;

    public LockScreenView()
    {
        InitializeComponent();
        PreviewKeyDown += OnPreviewKeyDown;
        PinField.PinComplete += (_, _) =>
        {
            // The sixth digit unlocks. While choosing a PIN it moves on to the repeat instead.
            if (_viewModel is null) return;
            if (_viewModel.IsFirstRun) ConfirmPinField.FocusFirst();
            else Submit();
        };
    }

    /// <summary>Starts a new lock with empty fields.</summary>
    public void Attach(LockOverlayViewModel viewModel)
    {
        Detach();
        _viewModel = viewModel;
        DataContext = viewModel;
        viewModel.PropertyChanged += OnViewModelPropertyChanged;
        viewModel.RequestFocusPassword += OnRequestFocusPassword;
        ResetFields();
    }

    /// <summary>Forgets the view model and everything that was typed.</summary>
    public void Detach()
    {
        if (_viewModel is not { } old) return;
        old.PropertyChanged -= OnViewModelPropertyChanged;
        old.RequestFocusPassword -= OnRequestFocusPassword;
        ClearFields();
        _viewModel = null;
        DataContext = null;
    }

    /// <summary>Puts the keyboard in the password or PIN field, once it is on screen.</summary>
    public void FocusInput() => Dispatcher.InvokeAsync(() =>
    {
        if (_viewModel is null || !IsVisible) return;
        if (_viewModel.IsPinMode) PinField.FocusFirst();
        else PasswordField.Focus();
    }, DispatcherPriority.Input);

    private void OnRequestFocusPassword(object? sender, EventArgs e)
    {
        ClearFields();
        FocusInput();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(LockOverlayViewModel.IsPinMode):
                _viewModel!.ErrorMessage = null;
                ResetFields();
                FocusInput();
                break;
            case nameof(LockOverlayViewModel.CanEnter) when _viewModel!.CanEnter:
                // Fields lose the keyboard while they are switched off after wrong guesses.
                FocusInput();
                break;
        }
    }

    private void ResetFields()
    {
        ClearFields();
        var pin = _viewModel!.IsPinMode;
        var choosing = _viewModel.IsFirstRun;
        PasswordField.Visibility = Show(!pin);
        ConfirmField.Visibility = Show(!pin && choosing);
        PinField.Visibility = Show(pin);
        ConfirmPinLabel.Visibility = Show(pin && choosing);
        ConfirmPinField.Visibility = Show(pin && choosing);

        static Visibility Show(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ClearFields()
    {
        PasswordField.Password = "";
        ConfirmField.Password = "";
        PinField.Clear();
        ConfirmPinField.Clear();
        if (_viewModel is null) return;
        _viewModel.Password = "";
        _viewModel.ConfirmPassword = "";
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || Keyboard.FocusedElement is Button) return;
        Submit();
        e.Handled = true;
    }

    private void Submit()
    {
        if (_viewModel?.UnlockCommand.CanExecute(null) == true) _viewModel.UnlockCommand.Execute(null);
    }

    private void PasswordField_PasswordChanged(object sender, RoutedEventArgs e)
    {
        if (_viewModel is not null) _viewModel.Password = PasswordField.Password;
    }

    private void ConfirmField_PasswordChanged(object sender, RoutedEventArgs e)
    {
        if (_viewModel is not null) _viewModel.ConfirmPassword = ConfirmField.Password;
    }
}
