using System.IO;
using System.Text;

namespace Deskbridge.Core.Services;

/// <summary>Writes a file so that it always holds either the old text or the new one, never half of it.</summary>
internal static class AtomicFile
{
    private const int Tries = 10;
    private static readonly TimeSpan Wait = TimeSpan.FromMilliseconds(100);

    /// <param name="wait">Called between two tries. Tests use it instead of the clock.</param>
    public static void Write(string path, string text, Encoding encoding, Action? wait = null)
    {
        var temporary = path + ".tmp";
        using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            using (var writer = new StreamWriter(stream, encoding, leaveOpen: true)) writer.Write(text);
            // On the disk before the rename, or a power cut can leave an empty file under the real name.
            stream.Flush(flushToDisk: true);
        }

        // Windows refuses the rename while a virus scanner or a backup program is reading either
        // file. They need only a moment.
        for (var left = Tries - 1; ; left--)
        {
            try
            {
                File.Move(temporary, path, overwrite: true);
                return;
            }
            catch (Exception ex) when (left > 0 && ex is IOException or UnauthorizedAccessException)
            {
                if (wait is null) Thread.Sleep(Wait);
                else wait();
            }
        }
    }
}
