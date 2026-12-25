using System.IO;
using System.Text;
using Deskbridge.Core.Interfaces;
using Deskbridge.Core.Models;
using Deskbridge.Core.Services;
using Deskbridge.Dialogs;
using Deskbridge.ViewModels;
using Microsoft.Win32;
using Serilog;
using Wpf.Ui.Controls;

namespace Deskbridge.Services;

/// <summary>
/// Import and export of the connection list. Used by the buttons in Settings and by the command
/// palette, so both behave the same.
/// </summary>
public sealed class DataTransferActions(
    IConnectionStore store,
    IDialogCoordinator dialogs,
    Func<ImportWizardDialog> importWizard,
    ToastStackViewModel toasts,
    AuditTrail audit,
    IAppLockState lockState)
{
    public async Task ImportAsync()
    {
        try
        {
            await dialogs.TryShowAsync(_ => importWizard());
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Import failed");
            Failed("Import failed", "The details are in the log.");
        }
    }

    public Task ExportJsonAsync() => ExportAsync(
        "JSON files (*.json)|*.json", "deskbridge-connections.json", new UTF8Encoding(false),
        ConnectionExporter.ExportJson);

    // Excel takes a CSV file for the old Windows encoding unless it starts with a byte order mark.
    public Task ExportCsvAsync() => ExportAsync(
        "CSV files (*.csv)|*.csv", "deskbridge-connections.csv", new UTF8Encoding(true),
        ConnectionExporter.ExportCsv);

    private async Task ExportAsync(
        string filter, string fileName, Encoding encoding,
        Func<IReadOnlyList<ConnectionModel>, IReadOnlyList<ConnectionGroup>, string> export)
    {
        try
        {
            var dialog = new SaveFileDialog { Filter = filter, FileName = fileName };
            if (dialog.ShowDialog() != true) return;
            await WriteAsync(dialog.FileName, encoding, export);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Export failed");
            Failed("Export failed", "The file could not be written. Is it open in another program?");
        }
    }

    internal async Task WriteAsync(
        string path, Encoding encoding,
        Func<IReadOnlyList<ConnectionModel>, IReadOnlyList<ConnectionGroup>, string> export)
    {
        // Windows' own "Save as" window stays usable when the app locks while it is open.
        if (lockState.IsLocked)
        {
            Failed("Not exported", "Deskbridge was locked in the meantime.");
            return;
        }

        var connections = store.GetAll();
        await File.WriteAllTextAsync(path, export(connections, store.GetGroups()), encoding);
        audit.Record(AuditAction.ConnectionsExported);
        var count = connections.Count == 1 ? "1 connection" : $"{connections.Count} connections";
        toasts.Push("Exported", $"{count} saved to {Path.GetFileName(path)}. Passwords are not included.",
            ControlAppearance.Success, SymbolRegular.CheckmarkCircle24, TimeSpan.FromSeconds(5));
    }

    private void Failed(string title, string message) =>
        toasts.Push(title, message, ControlAppearance.Danger, SymbolRegular.ErrorCircle24, TimeSpan.FromSeconds(8));
}
