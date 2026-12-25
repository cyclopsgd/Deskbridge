using System.IO;
using System.Text;
using Deskbridge.Core.Events;
using Deskbridge.Core.Interfaces;
using Deskbridge.Core.Models;
using Deskbridge.ViewModels;
using FluentAssertions;
using NSubstitute;

namespace Deskbridge.Tests.Import;

/// <summary>
/// Phase 7 Plan 07-04 Task 2 (MIG-02/MIG-03/MIG-05): Unit tests for ImportWizardViewModel.
/// 14 tests covering 4-step flow, parse triggering, checkbox cascade, credential mode,
/// event publication, audit logging, and duplicate detection.
///
/// No real file system or WPF dispatcher is used — parse tests inject MemoryStream
/// via ParseFromStreamAsync; store mock captures Save calls for assertion.
/// </summary>
public class ImportWizardViewModelTests
{
    // ---------------------------------------------------------------- fixtures

    /// <summary>
    /// Standard ImportResult: 2 containers, 3 RDP connections total.
    /// Hierarchy: Container A -> ConnA1, ConnA2; Container B -> ConnB1.
    /// </summary>
    private static ImportResult BuildStandardImportResult()
    {
        var containerA = new ImportedNode(
            Name: "Container A",
            Type: ImportNodeType.Container,
            Hostname: null,
            Port: 0,
            Username: null,
            Domain: null,
            Protocol: Protocol.Rdp,
            Description: null,
            Children: [
                new ImportedNode("Server A1", ImportNodeType.Connection, "a1.local", 3389, "admin", "DOM", Protocol.Rdp, null, []),
                new ImportedNode("Server A2", ImportNodeType.Connection, "a2.local", 3389, "admin", "DOM", Protocol.Rdp, null, [])
            ]);

        var containerB = new ImportedNode(
            Name: "Container B",
            Type: ImportNodeType.Container,
            Hostname: null,
            Port: 0,
            Username: null,
            Domain: null,
            Protocol: Protocol.Rdp,
            Description: null,
            Children: [
                new ImportedNode("Server B1", ImportNodeType.Connection, "b1.local", 3389, "user", null, Protocol.Rdp, null, [])
            ]);

        return new ImportResult(
            RootNodes: [containerA, containerB],
            TotalConnections: 3,
            TotalFolders: 2);
    }

    private static IConnectionImporter BuildMockImporter(ImportResult result)
    {
        var importer = Substitute.For<IConnectionImporter>();
        importer.SourceName.Returns("mRemoteNG");
        importer.FileFilter.Returns("mRemoteNG Config (*.xml)|*.xml");
        importer.ParseAsync(Arg.Any<Stream>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(result));
        return importer;
    }

    private static IConnectionImporter BuildFailingImporter(string errorMessage)
    {
        var importer = Substitute.For<IConnectionImporter>();
        importer.SourceName.Returns("mRemoteNG");
        importer.FileFilter.Returns("mRemoteNG Config (*.xml)|*.xml");
        importer.ParseAsync(Arg.Any<Stream>(), Arg.Any<CancellationToken>())
                .Returns<Task<ImportResult>>(_ => throw new ImportException(errorMessage));
        return importer;
    }

    private static ImportWizardViewModel BuildViewModel(
        IConnectionImporter importer,
        IConnectionStore? store = null,
        IEventBus? bus = null,
        IAuditLogger? audit = null,
        IImportExecutor? executor = null)
    {
        store ??= Substitute.For<IConnectionStore>();
        bus ??= Substitute.For<IEventBus>();
        audit ??= Substitute.For<IAuditLogger>();
        // Phase 22 Plan 22-02: VM now requires IImportExecutor. Use the real
        // implementation by default so the existing semantic-equivalence tests
        // (Skip / Rename / Overwrite / auto-rename) remain end-to-end.
        executor ??= new Deskbridge.Core.Services.MRemoteNGImportExecutor();

        store.GetAll().Returns([]);
        store.GetGroups().Returns([]);

        return new ImportWizardViewModel(
            importers: [importer],
            store: store,
            bus: bus,
            audit: audit,
            executor: executor,
            credentials: Substitute.For<ICredentialService>(),
            fileBrowser: null);
    }

    private static Stream EmptyStream() => new MemoryStream(Encoding.UTF8.GetBytes("<empty/>"));

    // ---------------------------------------------------------------- Test 1

    // Test 1: Initial state is step 1 with AvailableImporters populated
    [Fact]
    public void InitialState_IsStep1_WithAvailableImporters()
    {
        var importer = BuildMockImporter(BuildStandardImportResult());
        var vm = BuildViewModel(importer);

        vm.CurrentStep.Should().Be(1);
        vm.AvailableImporters.Should().HaveCount(1);
        vm.AvailableImporters[0].Should().BeSameAs(importer);
        vm.SelectedImporter.Should().BeSameAs(importer); // auto-selected first importer
    }

    // ---------------------------------------------------------------- Test 2

    // Test 2: NextStep from step 1 with no importer selected does not advance
    [Fact]
    public async Task NextStep_Step1_NoImporterSelected_DoesNotAdvance()
    {
        var importer = BuildMockImporter(BuildStandardImportResult());
        var store = Substitute.For<IConnectionStore>();
        store.GetAll().Returns([]);
        store.GetGroups().Returns([]);
        var vm = new ImportWizardViewModel(
            importers: [importer],
            store: store,
            bus: Substitute.For<IEventBus>(),
            audit: Substitute.For<IAuditLogger>(),
            executor: new Deskbridge.Core.Services.MRemoteNGImportExecutor(),
            credentials: Substitute.For<ICredentialService>(),
            fileBrowser: null);

        // Force no importer selected
        vm.SelectedImporter = null;

        await vm.NextStepCommand.ExecuteAsync(null);

        vm.CurrentStep.Should().Be(1);
    }

    // ---------------------------------------------------------------- Test 3

    // Test 3: NextStep from step 1 with importer selected advances to step 2
    [Fact]
    public async Task NextStep_Step1_ImporterSelected_AdvancesToStep2()
    {
        var importer = BuildMockImporter(BuildStandardImportResult());
        var vm = BuildViewModel(importer);

        vm.SelectedImporter = importer;
        await vm.NextStepCommand.ExecuteAsync(null);

        vm.CurrentStep.Should().Be(2);
    }

    // ---------------------------------------------------------------- Test 4

    // Test 4: NextStep from step 2 with no file selected does not advance
    [Fact]
    public async Task NextStep_Step2_NoFileSelected_DoesNotAdvance()
    {
        var importer = BuildMockImporter(BuildStandardImportResult());
        var vm = BuildViewModel(importer);

        // Advance to step 2
        await vm.NextStepCommand.ExecuteAsync(null);
        vm.CurrentStep.Should().Be(2);

        // Ensure no file path set
        vm.FilePath = null;

        await vm.NextStepCommand.ExecuteAsync(null);

        vm.CurrentStep.Should().Be(2);
    }

    // ---------------------------------------------------------------- Test 5

    // Test 5: NextStep from step 2 with valid file (via ParseFromStreamAsync) advances to step 3
    [Fact]
    public async Task ParseFromStream_ValidResult_AdvancesToStep3()
    {
        var importResult = BuildStandardImportResult();
        var importer = BuildMockImporter(importResult);
        var vm = BuildViewModel(importer);

        // Start at step 2 for context
        await vm.NextStepCommand.ExecuteAsync(null); // 1 -> 2
        vm.FilePath = "/fake/path/confCons.xml"; // set a file path (bypassed by ParseFromStream)

        using var stream = EmptyStream();
        await vm.ParseFromStreamAsync(stream);

        vm.CurrentStep.Should().Be(3);
        vm.ParseResult.Should().NotBeNull();
        vm.ParseResult!.TotalConnections.Should().Be(3);
        vm.ParseResult.TotalFolders.Should().Be(2);
    }

    // ---------------------------------------------------------------- Test 6

    // Test 6: ParseAsync failure sets ErrorMessage and stays on step 2
    [Fact]
    public async Task ParseFromStream_ImportException_SetsErrorMessageAndStaysOnStep2()
    {
        const string errorMsg = "File is encrypted. Export unencrypted first.";
        var importer = BuildFailingImporter(errorMsg);
        var vm = BuildViewModel(importer);

        await vm.NextStepCommand.ExecuteAsync(null); // 1 -> 2
        vm.FilePath = "/fake/path/confCons.xml";

        using var stream = EmptyStream();
        await vm.ParseFromStreamAsync(stream);

        vm.CurrentStep.Should().Be(2);
        vm.ErrorMessage.Should().Be(errorMsg);
    }

    // ---------------------------------------------------------------- Test 7

    // Test 7: PreviewItems populated with correct tree structure after parse
    [Fact]
    public async Task ParseFromStream_ValidResult_BuildsPreviewTreeWithCorrectStructure()
    {
        var importResult = BuildStandardImportResult();
        var importer = BuildMockImporter(importResult);
        var vm = BuildViewModel(importer);

        using var stream = EmptyStream();
        await vm.ParseFromStreamAsync(stream);

        vm.PreviewItems.Should().HaveCount(2, "two root containers");

        var containerA = vm.PreviewItems[0];
        containerA.Name.Should().Be("Container A");
        containerA.Type.Should().Be(ImportNodeType.Container);
        containerA.Children.Should().HaveCount(2);
        containerA.Children[0].Name.Should().Be("Server A1");
        containerA.Children[0].Type.Should().Be(ImportNodeType.Connection);
        containerA.Children[0].Hostname.Should().Be("a1.local");

        var containerB = vm.PreviewItems[1];
        containerB.Name.Should().Be("Container B");
        containerB.Children.Should().HaveCount(1);
        containerB.Children[0].Name.Should().Be("Server B1");
    }

    // ---------------------------------------------------------------- Test 8

    // Test 8: Unchecking a folder unchecks all children (cascade)
    [Fact]
    public async Task UncheckFolder_CascadesUncheckedToAllChildren()
    {
        var importResult = BuildStandardImportResult();
        var importer = BuildMockImporter(importResult);
        var vm = BuildViewModel(importer);

        using var stream = EmptyStream();
        await vm.ParseFromStreamAsync(stream);

        var containerA = vm.PreviewItems[0];
        // Verify children are checked by default before unchecking parent
        containerA.IsChecked.Should().BeTrue();
        containerA.Children.Should().AllSatisfy(c => c.IsChecked.Should().BeTrue());

        // Uncheck the folder
        containerA.IsChecked = false;

        // All children should be unchecked
        containerA.Children.Should().AllSatisfy(c =>
            c.IsChecked.Should().BeFalse("unchecking parent folder cascades to children"));
    }

    // ---------------------------------------------------------------- Test 9

    // Test 9: NextStep from step 3 imports selected connections via SaveBatch
    [Fact]
    public async Task ImportSelected_CallsSaveBatchWithAllCheckedConnections()
    {
        var importResult = BuildStandardImportResult();
        var importer = BuildMockImporter(importResult);
        var store = Substitute.For<IConnectionStore>();
        store.GetAll().Returns([]);
        store.GetGroups().Returns([]);
        var vm = BuildViewModel(importer, store: store);

        using var stream = EmptyStream();
        await vm.ParseFromStreamAsync(stream);

        await vm.ImportSelectedAsync();

        // 3 connections all checked by default -> SaveBatch called once with 3 connections
        store.Received(1).SaveBatch(
            Arg.Is<IEnumerable<ConnectionModel>>(c => c.Count() == 3),
            Arg.Any<IEnumerable<ConnectionGroup>>());
        // No per-item Save calls
        store.DidNotReceive().Save(Arg.Any<ConnectionModel>());
    }

    // ---------------------------------------------------------------- Test 10 (revised for 260428-oga refinement)

    // Test 10: Imported connections always resolve to CredentialMode.Own.
    // MIG-03 means passwords are never imported; group-level credentials are not migrated either,
    // so the inheritance parser was removed and every imported connection defaults to Own.
    // BuildStandardImportResult places connections under containers; placement no longer affects mode.
    [Fact]
    public async Task ImportSelected_GroupedConnections_AlwaysResolveToOwn()
    {
        var importResult = BuildStandardImportResult();
        var importer = BuildMockImporter(importResult);
        var capturedConnections = new List<ConnectionModel>();
        var store = Substitute.For<IConnectionStore>();
        store.GetAll().Returns([]);
        store.GetGroups().Returns([]);
        store.When(s => s.SaveBatch(Arg.Any<IEnumerable<ConnectionModel>>(), Arg.Any<IEnumerable<ConnectionGroup>>()))
             .Do(ci => capturedConnections.AddRange(ci.Arg<IEnumerable<ConnectionModel>>()));
        var vm = BuildViewModel(importer, store: store);

        using var stream = EmptyStream();
        await vm.ParseFromStreamAsync(stream);
        await vm.ImportSelectedAsync();

        capturedConnections.Should().NotBeEmpty();
        capturedConnections.Should().AllSatisfy(c =>
            c.CredentialMode.Should().Be(CredentialMode.Own,
                "all imported connections default to Own — passwords and group credentials are not migrated"));
    }

    // Top-level imported connection -> CredentialMode.Own
    [Fact]
    public async Task ImportSelected_TopLevelConnection_ResolvesToOwn()
    {
        var importResult = new ImportResult(
            RootNodes: [
                new ImportedNode("Solo", ImportNodeType.Connection, "solo.local", 3389, "u", null, Protocol.Rdp, null, [])
            ],
            TotalConnections: 1,
            TotalFolders: 0);
        var importer = BuildMockImporter(importResult);
        var captured = new List<ConnectionModel>();
        var store = Substitute.For<IConnectionStore>();
        store.GetAll().Returns([]);
        store.GetGroups().Returns([]);
        store.When(s => s.SaveBatch(Arg.Any<IEnumerable<ConnectionModel>>(), Arg.Any<IEnumerable<ConnectionGroup>>()))
             .Do(ci => captured.AddRange(ci.Arg<IEnumerable<ConnectionModel>>()));
        var vm = BuildViewModel(importer, store: store);

        using var stream = EmptyStream();
        await vm.ParseFromStreamAsync(stream);
        await vm.ImportSelectedAsync();

        captured.Should().HaveCount(1);
        captured[0].CredentialMode.Should().Be(CredentialMode.Own,
            "top-level imported connection always defaults to Own");
    }

    // ---------------------------------------------------------------- Test 11

    // Test 11: Import publishes ConnectionImportedEvent with correct count and source name
    [Fact]
    public async Task ImportSelected_PublishesConnectionImportedEventWithCorrectCountAndSource()
    {
        var importResult = BuildStandardImportResult();
        var importer = BuildMockImporter(importResult);
        var bus = Substitute.For<IEventBus>();
        var vm = BuildViewModel(importer, bus: bus);

        using var stream = EmptyStream();
        await vm.ParseFromStreamAsync(stream);
        await vm.ImportSelectedAsync();

        bus.Received(1).Publish(Arg.Is<ConnectionImportedEvent>(e =>
            e.Count == 3 && e.Source == "mRemoteNG"));
    }

    // ---------------------------------------------------------------- Test 12

    // Test 12: Import writes audit log entry with ConnectionsImported action
    [Fact]
    public async Task ImportSelected_WritesAuditLogWithConnectionsImportedAction()
    {
        var importResult = BuildStandardImportResult();
        var importer = BuildMockImporter(importResult);
        var audit = Substitute.For<IAuditLogger>();
        var vm = BuildViewModel(importer, audit: audit);

        using var stream = EmptyStream();
        await vm.ParseFromStreamAsync(stream);
        await vm.ImportSelectedAsync();

        await audit.Received(1).LogAsync(
            Arg.Is<AuditRecord>(r =>
                r.Type == AuditAction.ConnectionsImported.ToString()),
            Arg.Any<CancellationToken>());
    }

    // ---------------------------------------------------------------- Test 13

    // Test 13: what happens to a connection that is already in the list is the person's choice
    [Theory]
    [InlineData(DuplicateAction.Skip, 2, 1, 0)]
    [InlineData(DuplicateAction.Overwrite, 3, 0, 0)]
    [InlineData(DuplicateAction.Rename, 3, 0, 1)]
    public async Task ImportSelected_ConnectionAlreadyInTheList_FollowsTheChoice(
        DuplicateAction choice, int imported, int skipped, int renamed)
    {
        var importResult = BuildStandardImportResult();
        var importer = BuildMockImporter(importResult);

        // Pre-populate store with a connection that matches "a1.local"
        var existingConnection = new ConnectionModel
        {
            Id = Guid.NewGuid(),
            Name = "Existing Server",
            Hostname = "a1.local",
            Port = 3389,
            Protocol = Protocol.Rdp,
            CredentialMode = CredentialMode.Own
        };

        // Build store directly — do NOT use BuildViewModel helper because it
        // would call store.GetAll().Returns([]) and overwrite the duplicate seed.
        var store = Substitute.For<IConnectionStore>();
        store.GetAll().Returns(new List<ConnectionModel> { existingConnection });
        store.GetGroups().Returns(new List<ConnectionGroup>());

        var vm = new ImportWizardViewModel(
            importers: [importer],
            store: store,
            bus: Substitute.For<IEventBus>(),
            audit: Substitute.For<IAuditLogger>(),
            executor: new Deskbridge.Core.Services.MRemoteNGImportExecutor(),
            credentials: Substitute.For<ICredentialService>(),
            fileBrowser: null);

        using var stream = EmptyStream();
        await vm.ParseFromStreamAsync(stream);
        vm.DuplicateCount.Should().Be(1, "a1.local is in the list");
        vm.Duplicates.Should().Be(DuplicateAction.Skip, "importing a file again must not double everything");
        vm.Duplicates = choice;
        await vm.ImportSelectedAsync();

        (vm.ImportedCount, vm.SkippedCount, vm.RenamedCount).Should().Be((imported, skipped, renamed));
    }

    private static ImportedNode Folder(string name, params ImportedNode[] children) =>
        new(name, ImportNodeType.Container, null, 3389, null, null, Protocol.Rdp, null, children);

    private static ImportedNode Server(string name, Protocol protocol = Protocol.Rdp, string? protocolName = "RDP") =>
        new(name, ImportNodeType.Connection, name + ".local", 3389, null, null, protocol, "notes of " + name, [], protocolName);

    private static async Task<(ImportWizardViewModel Vm, List<ConnectionModel> Saved, List<ConnectionGroup> Groups)> Preview(
        params ImportedNode[] nodes)
    {
        var store = Substitute.For<IConnectionStore>();
        var saved = new List<ConnectionModel>();
        var groups = new List<ConnectionGroup>();
        store.When(s => s.SaveBatch(Arg.Any<IEnumerable<ConnectionModel>>(), Arg.Any<IEnumerable<ConnectionGroup>>()))
            .Do(ci =>
            {
                saved.AddRange(ci.Arg<IEnumerable<ConnectionModel>>());
                groups.AddRange(ci.Arg<IEnumerable<ConnectionGroup>>());
            });
        var vm = BuildViewModel(BuildMockImporter(new ImportResult(nodes, 0, 0)), store);
        using var stream = EmptyStream();
        await vm.ParseFromStreamAsync(stream);
        return (vm, saved, groups);
    }

    [Fact]
    public async Task TickingOneConnectionInAnUntickedFolder_ImportsItInItsFolder()
    {
        var (vm, saved, groups) = await Preview(Folder("Lab", Folder("Web", Server("one"), Server("two"))));
        var lab = vm.PreviewItems[0];
        lab.IsChecked = false;

        lab.Children[0].Children[1].IsChecked = true;
        lab.IsChecked.Should().BeNull("a part of it is ticked");
        await vm.ImportSelectedAsync();

        saved.Should().ContainSingle().Which.Name.Should().Be("two");
        groups.Select(g => g.Name).Should().Equal("Lab", "Web");
    }

    [Fact]
    public async Task FolderTick_FollowsWhatIsInIt()
    {
        var (vm, _, _) = await Preview(Folder("Lab", Server("one"), Server("two")));
        var lab = vm.PreviewItems[0];

        lab.Children[0].IsChecked = false;
        lab.IsChecked.Should().BeNull();
        lab.Children[1].IsChecked = false;
        lab.IsChecked.Should().BeFalse();
        lab.IsChecked = true;
        lab.Children.Should().OnlyContain(c => c.IsChecked == true);
    }

    [Fact]
    public async Task OtherProtocols_CannotBeTicked_AndAreNotImported()
    {
        var (vm, saved, groups) = await Preview(
            Folder("Mixed", Server("rdp"), Server("shell", Protocol.Ssh, "SSH2")),
            Folder("Linux", Server("other", Protocol.Other, "Telnet")));

        vm.UnsupportedCount.Should().Be(2);
        vm.PreviewItems[0].IsChecked.Should().BeTrue("everything that can be imported is ticked");
        vm.PreviewItems[0].Children[1].Detail.Should().Be("SSH2 is not supported");
        vm.PreviewItems[1].IsChecked.Should().BeFalse();
        await vm.ImportSelectedAsync();

        saved.Should().ContainSingle().Which.Name.Should().Be("rdp");
        saved[0].Notes.Should().Be("notes of rdp");
        groups.Select(g => g.Name).Should().Equal("Mixed");
    }

    [Fact]
    public async Task NextWithNothingTicked_SaysWhatIsMissing()
    {
        var (vm, saved, _) = await Preview(Server("one"));
        vm.PreviewItems[0].IsChecked = false;

        await vm.NextStepCommand.ExecuteAsync(null);

        vm.ErrorMessage.Should().Be("Tick at least one connection.");
        vm.CurrentStep.Should().Be(3);
        saved.Should().BeEmpty();
    }

    // ---------------------------------------------------------------- Test 14

    // Test 14: PreviousStep decrements current step
    [Fact]
    public async Task PreviousStep_DecrementsCurrentStep()
    {
        var importer = BuildMockImporter(BuildStandardImportResult());
        var vm = BuildViewModel(importer);

        // Advance to step 2
        await vm.NextStepCommand.ExecuteAsync(null);
        vm.CurrentStep.Should().Be(2);

        // Go back
        vm.PreviousStepCommand.Execute(null);

        vm.CurrentStep.Should().Be(1);
    }
}
