using System.IO;
using Deskbridge.Core.Services;
using Velopack;

namespace Deskbridge;

public static class Program
{
    /// <summary>Holds this process's claim to be the only Deskbridge. Null only in tests.</summary>
    internal static SingleInstance? Instance { get; private set; }

    /// <summary>The new version when this is the first start after an update.</summary>
    internal static string? UpdatedTo { get; private set; }

    [STAThread]
    static void Main(string[] args)
    {
        var name = SingleInstance.NameForCurrentUser();
        VelopackApp.Build()
            // A downloaded update is installed at the next start, and installing ends every running
            // Deskbridge. When one is open this start only shows it, so its sessions must survive.
            .SetAutoApplyOnStartup(!SingleInstance.IsRunning(name))
            .OnBeforeUninstallFastCallback(_ => UninstallCleanup.Run(Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "Deskbridge")))
            .OnRestarted(version => UpdatedTo = version.ToString())
            .Run();
        // LOG-04 Pattern 4 — install global exception hooks BEFORE constructing App.
        // A crash inside the App ctor or InitializeComponent must still hit the logger;
        // the Dispatcher hook is added later in App.OnStartup once Application.Current
        // is valid.
        CrashHandler.Install();

        var wait = args.Contains(SingleInstance.RestartArgument) ? TimeSpan.FromSeconds(30) : TimeSpan.Zero;
        Instance = SingleInstance.TryStart(name, wait);
        if (Instance is null)
        {
            if (!SingleInstance.ShowRunning(name))
            {
                MessageBox.Show(
                    "Deskbridge is already open in another Windows session of yours. Close it there first.",
                    "Deskbridge", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            return;
        }

        using (Instance)
        {
            var app = new App();
            app.InitializeComponent();
            app.Run();
        }
    }
}
