namespace Deskbridge.Core.Models;

public enum ImportNodeType { Connection, Container }

public record ImportedNode(
    string Name,
    ImportNodeType Type,
    string? Hostname,
    int Port,
    string? Username,
    string? Domain,
    Protocol Protocol,
    string? Description,
    IReadOnlyList<ImportedNode> Children,
    string? ProtocolName = null,
    uint AuthenticationLevel = 2,
    bool EnableCredSspSupport = true);

public record ImportResult(
    IReadOnlyList<ImportedNode> RootNodes,
    int TotalConnections,
    int TotalFolders);

public class ImportException : Exception
{
    public ImportException(string message) : base(message) { }
    public ImportException(string message, Exception inner) : base(message, inner) { }
}

// ---------------------------------------------------------------------------
// Phase 22 Plan 22-01 (D-01..D-04, D-13..D-15): import-execution surface.
//
// Per PATTERNS.md correction #1, these records co-locate inside ImportModels.cs
// alongside the existing ImportNodeType/ImportedNode/ImportResult/ImportException —
// the project convention is one file per domain area, not one file per type.
// ---------------------------------------------------------------------------

/// <summary>
/// Per-row import failure category. UI displays only <see cref="FailedImport.Detail"/>;
/// <see cref="FailedImport.Type"/> is for Serilog structuring and future filtering (D-14).
/// Open enum extension expected — append new members; do not reorder existing ones.
/// </summary>
public enum ImportFailureType { Duplicate, MalformedXml, ValidationError, Unknown }

/// <summary>
/// One row that did not import cleanly. The executor collects failures rather than
/// aborting the whole import (D-07 continue-and-collect). Surfaced in Step 4 of the
/// import wizard (Phase 22 Plan 22-02).
/// </summary>
public record FailedImport(
    string ConnectionName,
    ImportFailureType Type,
    string Detail);

/// <summary>
/// What to do with a connection that is already in the list (same hostname and port): leave the
/// one in the list alone, replace its details, or add a second one with "(imported)" in its name.
/// </summary>
public enum DuplicateAction { Skip, Overwrite, Rename }

/// <summary>
/// Inputs for <c>IImportExecutor.PrepareAsync</c>. Carries the already-parsed
/// node tree, the existing store snapshot, and what to do with duplicates.
/// </summary>
public record ImportRequest(
    IReadOnlyList<ImportedNode> CheckedNodes,
    IReadOnlyList<ConnectionModel> ExistingConnections,
    IReadOnlyList<ConnectionGroup> ExistingGroups,
    DuplicateAction Duplicates);

/// <summary>
/// Output of the prepare loop — ready for the VM to hand to
/// <c>IConnectionStore.SaveBatch</c> (D-02). The executor never persists.
/// </summary>
public record ImportPrepareResult(
    IReadOnlyList<ConnectionModel> ConnectionsToSave,
    IReadOnlyList<ConnectionGroup> GroupsToSave,
    IReadOnlyList<FailedImport> Failures,
    int ImportedCount,
    int SkippedCount,
    int RenamedCount);
