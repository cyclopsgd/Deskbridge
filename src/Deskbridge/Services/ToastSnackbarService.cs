using Deskbridge.ViewModels;
using Wpf.Ui;
using Wpf.Ui.Controls;

namespace Deskbridge.Services;

/// <summary>
/// Sends snackbar messages to the toast stack. Two separate places for messages would cover each
/// other in the same corner of the window.
/// </summary>
public sealed class ToastSnackbarService(ToastStackViewModel toasts) : ISnackbarService
{
    public TimeSpan DefaultTimeOut { get; set; } = TimeSpan.FromSeconds(5);

    public void Show(string title, string message, ControlAppearance appearance, IconElement? icon, TimeSpan timeout) =>
        toasts.Push(title, message, appearance, (icon as SymbolIcon)?.Symbol ?? IconFor(appearance), timeout);

    public void SetSnackbarPresenter(SnackbarPresenter contentPresenter) =>
        throw new NotSupportedException("Messages are shown in the toast stack.");

    public SnackbarPresenter? GetSnackbarPresenter() => null;

    private static SymbolRegular IconFor(ControlAppearance appearance) => appearance switch
    {
        ControlAppearance.Danger => SymbolRegular.ErrorCircle24,
        ControlAppearance.Caution => SymbolRegular.Warning24,
        ControlAppearance.Success => SymbolRegular.CheckmarkCircle24,
        _ => SymbolRegular.Info24,
    };
}
