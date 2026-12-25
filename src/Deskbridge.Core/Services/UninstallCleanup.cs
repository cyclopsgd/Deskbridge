using System.IO;
using System.Text.Json;

namespace Deskbridge.Core.Services;

/// <summary>
/// Deletes the person's connections, settings and logs during an uninstall, but only when they
/// switched that on in Settings. Runs in a bare process: no logging, no services, little time.
/// </summary>
public static class UninstallCleanup
{
    /// <summary>
    /// Deletes <paramref name="dataDirectory"/> when its own settings file says so. Anything in
    /// doubt, such as a settings file that is missing or unreadable, keeps the data. Never throws,
    /// because that would stop the uninstall.
    /// </summary>
    /// <returns>Whether the data was deleted.</returns>
    public static bool Run(string dataDirectory)
    {
        try
        {
            if (!IsWanted(Path.Combine(dataDirectory, "settings.json"))) return false;
            Directory.Delete(dataDirectory, recursive: true);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static bool IsWanted(string settingsFile)
    {
        if (!File.Exists(settingsFile)) return false;
        using var stream = File.OpenRead(settingsFile);
        using var settings = JsonDocument.Parse(stream);
        return settings.RootElement.ValueKind == JsonValueKind.Object
            && settings.RootElement.TryGetProperty("uninstall", out var uninstall)
            && uninstall.ValueKind == JsonValueKind.Object
            && uninstall.TryGetProperty("cleanUpOnUninstall", out var wanted)
            && wanted.ValueKind == JsonValueKind.True;
    }
}
