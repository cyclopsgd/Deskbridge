using System.Windows;
using Deskbridge.Core.Settings;

namespace Deskbridge.Services;

/// <summary>Works out where the window opens from where it was last time.</summary>
internal static class WindowPlacement
{
    /// <summary>
    /// Returns the saved position if the window can still be grabbed there. Otherwise (first start,
    /// a monitor that was unplugged, a size saved while minimised) centres it on the main screen.
    /// </summary>
    internal static Rect Fit(WindowStateRecord saved, Size minimum, Rect allScreens, Rect mainScreen)
    {
        var usable = double.IsFinite(saved.X) && double.IsFinite(saved.Y)
            && double.IsFinite(saved.Width) && double.IsFinite(saved.Height)
            && saved.Width >= minimum.Width && saved.Height >= minimum.Height;

        var width = usable ? Math.Min(saved.Width, allScreens.Width) : WindowStateRecord.Default.Width;
        var height = usable ? Math.Min(saved.Height, allScreens.Height) : WindowStateRecord.Default.Height;

        if (usable && saved != WindowStateRecord.Default)
        {
            // Enough of the title bar has to be on a screen to drag the window by.
            var grip = Rect.Intersect(new Rect(saved.X, saved.Y, width, 32), allScreens);
            if (!grip.IsEmpty && grip.Width >= 120 && grip.Height >= 24)
                return new Rect(saved.X, saved.Y, width, height);
        }

        width = Math.Max(minimum.Width, Math.Min(width, mainScreen.Width * 0.94));
        height = Math.Max(minimum.Height, Math.Min(height, mainScreen.Height * 0.94));
        return new Rect(
            mainScreen.X + Math.Max(0, (mainScreen.Width - width) / 2),
            mainScreen.Y + Math.Max(0, (mainScreen.Height - height) / 2),
            width,
            height);
    }
}
