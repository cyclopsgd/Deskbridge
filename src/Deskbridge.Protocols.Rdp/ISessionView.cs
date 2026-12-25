using System.Windows.Forms.Integration;

namespace Deskbridge.Protocols.Rdp;

/// <summary>
/// What the window needs from a session it shows. An interface so the UI tests can put another
/// control in place of the ActiveX one.
/// </summary>
public interface ISessionView
{
    /// <summary>The element that goes into the window. Throws once the session was disposed.</summary>
    WindowsFormsHost Host { get; }

    /// <summary>The size of the viewport in screen pixels, given before the session connects.</summary>
    void SetViewportDimensions(int pixelWidth, int pixelHeight, double dpiPercent);

    /// <summary>The viewport changed size while the session is open.</summary>
    void UpdateResolution(int pixelWidth, int pixelHeight, double dpiPercent);

    /// <summary>The size of the remote desktop, or (0, 0) while unknown.</summary>
    (int Width, int Height) GetSessionResolution();
}
