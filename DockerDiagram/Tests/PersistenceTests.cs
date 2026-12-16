using System.Text.Json;
using DockerDiagram.ApplicationServices;
using DockerDiagram.Contracts;
using DockerDiagram.Diagram;
using DockerDiagram.Infrastructure;
using DockerDiagram.Models;
using DockerDiagram.ViewModels;

namespace DockerDiagram.Tests;

public sealed class PersistenceTests
{
    [Fact]
    public Task DuplicateSheetRoundTripsWithItsOwnSelectedGraphAsync() => TestAccess.OnStaAsync(async () =>
    {
        using var disk = new ScenarioDirectory();
        using var project = new TestProject();
        var original = project.ActiveSheet;
        original.Title = "original";
        var worker = original.PlaceNodeAt(new DockerContainer { Name = "worker", Image = "alpine:3" }, 20, 40);
        var other = original.PlaceNodeAt(new DockerContainer { Name = "worker", Image = "busybox:1" }, 260, 40);
        worker.ContainerId = "original-runtime-id";
        var volume = DiagramNodeFactory.CreateVolume(project.Engine, project.Engine, project.Dialogs, "state", 480, 40, false);
        original.Nodes.Add(volume);
        var network = new GroupViewModel(0, 0, 230, 240, project.Engine, project.Dialogs, "backend", GroupType.Network);
        original.AddGroup(network);
        await network.AddNodeAsync(worker, isRestoring: true);
        worker.NetworkOptionsMap[network.NetworkOptionsKey] = new ContainerNetworkOptions { StaticIPv4 = "10.2.0.9" };
        worker.SetMountSpecifications([new() { Kind = MountKind.Volume, Source = "state", Target = "/state", ReadOnly = true }]);
        var originalMount = new ConnectorViewModel(worker, volume, PortDirection.Right, PortDirection.Left, project.Dialogs)
        {
            RelationType = RelationType.VolumeMount, MountPath = "/state", MountReadOnly = true
        };
        original.Connectors.Add(originalMount);

        Assert.True(await project.Editor.SheetManager.DuplicateSheetAsync(original));
        var duplicate = project.ActiveSheet;
        string duplicateId = duplicate.SheetId;
        string originalId = original.SheetId;
        string originalWorkerId = worker.Id;
        Assert.NotEqual(originalId, duplicateId);
        Assert.Equal("original-runtime-id", worker.ContainerId);

        string path = disk.PathFor("work.vdm");
        var saved = await project.SaveAsync(path);
        Assert.True(saved.Success, saved.ErrorMessage);
        Assert.True(await project.OpenAsync(path));

        var reloaded = project.ActiveSheet;
        Assert.Equal(duplicateId, reloaded.SheetId);
        Assert.Equal(originalId, project.Editor.Sheets[0].SheetId);
        Assert.Equal(2, project.Editor.Sheets.Count);
        var reloadedWorker = Assert.Single(reloaded.Nodes, node => node.ImageName == "alpine:3");
        var reloadedOther = Assert.Single(reloaded.Nodes, node => node.ImageName == "busybox:1");
        Assert.Equal(reloadedWorker.Name, reloadedOther.Name);
        Assert.NotEqual(reloadedWorker.Id, reloadedOther.Id);
        Assert.NotEqual(originalWorkerId, reloadedWorker.Id);
        Assert.Empty(reloadedWorker.ContainerId);
        var reloadedNetwork = Assert.Single(reloaded.Groups);
        Assert.Same(reloadedWorker, Assert.Single(reloadedNetwork.ContainedNodes));
        Assert.Equal("10.2.0.9", reloadedWorker.NetworkOptionsMap[reloadedNetwork.NetworkOptionsKey].StaticIPv4);
        var mount = Assert.Single(reloaded.Connectors);
        Assert.Same(reloadedWorker, mount.Source);
        Assert.Same(Assert.Single(reloaded.Nodes, node => node.Type == NodeType.Volume), mount.Target);
        Assert.Equal("/state", mount.MountPath);
        Assert.True(Assert.Single(reloadedWorker.MountSpecifications).ReadOnly);
    });

    [Fact]
    public void ExistingFileIsReplacedWithoutDeletingUserBackup()
    {
        using var disk = new ScenarioDirectory();
        string path = disk.Write("work.vdm", JsonSerializer.Serialize(Document("before")));
        string userBackup = disk.Write("work.vdm.bak", "user backup");
        Assert.True(FileService.WriteValidatedFileAtomically(path, JsonSerializer.Serialize(Document("after"))).Success);
        Assert.Equal("after", Assert.Single(Read(File.ReadAllText(path)).Sheets).Title);
        Assert.Equal("user backup", File.ReadAllText(userBackup));
        Assert.Equal(2, Directory.EnumerateFiles(disk.Root).Count());
    }

    [Fact]
    public void InvalidJsonDoesNotDestroyPreviousFile()
    {
        using var disk = new ScenarioDirectory();
        string original = JsonSerializer.Serialize(Document("keep me"));
        string path = disk.Write("work.vdm", original);
        Assert.False(FileService.WriteValidatedFileAtomically(path, "{\"Sheets\":").Success);
        Assert.Equal(original, File.ReadAllText(path));
        Assert.Single(Directory.EnumerateFiles(disk.Root));
    }

    [Fact]
    public void SavingIntoAMissingFolderReturnsFailure()
    {
        using var disk = new ScenarioDirectory();
        var result = FileService.WriteValidatedFileAtomically(disk.PathFor("absent/work.vdm"),
            JsonSerializer.Serialize(Document("unsaved")));
        Assert.False(result.Success);
        Assert.False(result.HasConflict);
        Assert.Empty(Directory.EnumerateFileSystemEntries(disk.Root));
    }

    [Fact]
    public Task LegacyFilesWithoutVersionRestoreNodesAndConnectionsAsync() => TestAccess.OnStaAsync(async () =>
    {
        using var disk = new ScenarioDirectory();
        var notices = new List<string>();
        var dialogs = TestDouble.Create<IDialogService>((method, args) =>
        {
            if (method.Name == nameof(IDialogService.ShowInfo))
                notices.Add(Assert.IsType<string>(args[0]));
            return null;
        });
        using var project = new TestProject(dialogs: dialogs);
        const string json = """
            {"Sheets":[{"Title":"legacy",
              "Nodes":[{"Id":"first","Name":"same"},{"Id":"second","Name":"same"}],
              "Connections":[{"SourceNodeId":"first","TargetNodeId":"second"}]}]}
            """;

        Assert.True(await project.OpenAsync(disk.Write("legacy.vdm", json)));
        Assert.Empty(notices);
        AssertLegacyGraph();

        string damagedJson = json.Replace("""
            {"SourceNodeId":"first","TargetNodeId":"second"}
            """, """
            {"SourceNodeId":"first","TargetNodeId":"second"},{"SourceNodeId":"missing","TargetNodeId":"second"}
            """, StringComparison.Ordinal);
        string damagedPath = disk.Write("legacy-damaged.vdm", damagedJson);
        Assert.True(await project.OpenAsync(damagedPath));
        Assert.Contains("연결선 1개", Assert.Single(notices));
        Assert.Equal(damagedJson, File.ReadAllText(damagedPath));
        AssertLegacyGraph();

        void AssertLegacyGraph()
        {
            Assert.Equal("legacy", project.ActiveSheet.Title);
            var nodes = project.ActiveSheet.Nodes;
            var connection = Assert.Single(project.ActiveSheet.Connectors);
            Assert.Equal(new[] { "first", "second" }, nodes.Select(node => node.Id));
            Assert.Same(nodes[0], connection.Source);
            Assert.Same(nodes[1], connection.Target);
        }
    });

    [Fact]
    public void InvalidRootAndFutureVersionAreRejected()
    {
        foreach (string invalid in new[] { "[]", "{}", """{"Version":"999.0","Sheets":[]}""" })
            Assert.Throws<InvalidDataException>(() => Read(invalid));
    }

    [Fact]
    public Task ProjectSecretsRoundTripWithoutWritingPlaintextAsync() => TestAccess.OnStaAsync(async () =>
    {
        const string secret = "PASSWORD=fictional-test-value";
        using var disk = new ScenarioDirectory();
        var dialogs = TestDouble.Create<IDialogService>((method, _) =>
        {
            Assert.Equal(nameof(IDialogService.ShowMessage), method.Name);
            return null;
        });
        using var project = new TestProject(dialogs: dialogs);
        var original = project.ActiveSheet;
        original.Title = "with-secret";
        var node = original.PlaceNodeAt(new DockerContainer { Name = "worker", Image = "alpine:3" }, 0, 0);
        node.EnvironmentVariables = [secret];
        string path = disk.PathFor("main.vdm");
        Assert.True((await project.SaveAsync(path)).Success);
        string raw = File.ReadAllText(path);
        Assert.DoesNotContain(secret, raw, StringComparison.Ordinal);
        string protectedValue = Assert.Single(Assert.Single(Assert.Single(Read(raw).Sheets).Nodes).EnvironmentVariables);
        Assert.StartsWith("dpapi:v1:", protectedValue);
        Assert.Equal(secret, UserDataProtection.Unprotect(protectedValue));
        Assert.Equal(secret, UserDataProtection.Unprotect(secret));
        Assert.Throws<InvalidDataException>(() => UserDataProtection.Unprotect("dpapi:v1:invalid#"));
        const string literal = "dpapi:v1:plain-text";
        Assert.Equal(literal, UserDataProtection.Unprotect(UserDataProtection.Protect(literal)));
        Assert.True(await project.OpenAsync(path));
        Assert.Equal(secret, Assert.Single(Assert.Single(project.ActiveSheet.Nodes).EnvironmentVariables));

        string portablePath = disk.PathFor("portable.vdm.json");
        const string password = "fixture-portable-password";
        Assert.True((await FileService.ExportPortableProjectAsync(project.Editor, portablePath, password)).Success);
        Assert.DoesNotContain(secret, File.ReadAllText(portablePath), StringComparison.Ordinal);
        var beforeImport = project.ActiveSheet;
        Assert.False(await FileService.ImportPortableProjectAsync(project.Editor, portablePath, "wrong-password",
            dialogs, project.Editor.SheetManager.ModificationVersion));
        Assert.Same(beforeImport, project.ActiveSheet);
        Assert.True(await FileService.ImportPortableProjectAsync(project.Editor, portablePath, password,
            dialogs, project.Editor.SheetManager.ModificationVersion));
        Assert.Equal(secret, Assert.Single(Assert.Single(project.ActiveSheet.Nodes).EnvironmentVariables));
    });

    [Fact]
    public Task QuickSavePreservesTheFirstEditorsWorkAndDoesNotRecreateDeletedFilesAsync() => TestAccess.OnStaAsync(async () =>
    {
        using var disk = new ScenarioDirectory();
        using var first = new TestProject();
        using var second = new TestProject();
        string path = disk.PathFor("shared.vdm");
        first.ActiveSheet.Title = "initial";
        Assert.True((await first.SaveAsync(path)).Success);
        Assert.True(await second.OpenAsync(path));

        first.Editor.SheetManager.RenameSheet(first.ActiveSheet, "first");
        second.Editor.SheetManager.RenameSheet(second.ActiveSheet, "second");
        Assert.True((await first.SaveAsync(path)).Success);
        Assert.True((await second.SaveAsync(path)).HasConflict);
        Assert.Equal("first", Assert.Single(Read(File.ReadAllText(path)).Sheets).Title);
        Assert.Equal("second", second.ActiveSheet.Title);
        Assert.True(second.Editor.IsModified);

        File.Delete(path);
        Assert.True((await first.SaveAsync(path)).HasConflict);
        Assert.False(File.Exists(path));
    });

    [Fact]
    public void OnlyACommittedRevisionFromTheSameSessionSupersedesRecovery()
    {
        using var disk = new ScenarioDirectory();
        var session = Guid.NewGuid();
        var saved = Document("committed");
        saved.EditRevision = new(session, 5);
        string path = disk.Write("work.vdm", JsonSerializer.Serialize(saved));
        Assert.True(IsAlreadySaved(path, new(session, 5)));
        Assert.True(IsAlreadySaved(path, new(session, 4)));
        Assert.False(IsAlreadySaved(path, new(session, 6)));
        saved.EditRevision = new(Guid.NewGuid(), 2);
        File.WriteAllText(path, JsonSerializer.Serialize(saved));
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddHours(1));
        Assert.False(IsAlreadySaved(path, new(session, 2)));

        saved.RecoveredRevisions = [new(session, 5)];
        File.WriteAllText(path, JsonSerializer.Serialize(saved));
        Assert.True(IsAlreadySaved(path, new(session, 5)));
        Assert.False(IsAlreadySaved(path, new(session, 6)));
        saved.Recovery = new DiagramRecoveryMetadata();
        File.WriteAllText(path, JsonSerializer.Serialize(saved));
        Assert.False(IsAlreadySaved(path, new(session, 4)));
        Assert.False(IsAlreadySaved(disk.Write("corrupt.vdm", "["), new(session, 1)));
        Assert.False(IsAlreadySaved(disk.PathFor("missing.vdm"), new(session, 1)));
    }

    [Fact]
    public async Task LoadingAmbiguousElementIdsKeepsTheCurrentWorkspaceAsync()
    {
        using var disk = new ScenarioDirectory();
        var invalid = Document("broken diagram");
        invalid.Sheets[0].Nodes.Add(new() { Id = "source", Name = "source" });
        invalid.Sheets[0].Nodes.Add(new() { Id = "source", Name = "duplicate" });
        string path = disk.Write("outside.vdm", JsonSerializer.Serialize(invalid));

        await TestAccess.OnStaAsync(async () =>
        {
            var warnings = new List<string>();
            var dialogs = TestDouble.Create<IDialogService>((method, args) =>
            {
                Assert.Equal(nameof(IDialogService.ShowMessage), method.Name);
                warnings.Add(Assert.IsType<string>(args[0]));
                return null;
            });
            using var factory = new DockerServiceFactory(_ => TestDouble.Create<IDockerService>());
            var engine = factory.Create(new ConnectionProfile());
            using var editor = new MainViewModel(engine, dialogs, factory, startRuntimeSync: false);
            var currentSheet = Assert.IsType<SheetViewModel>(editor.ActiveSheet);
            currentSheet.Title = "unsaved work";
            editor.IsModified = true;

            Assert.False(await FileService.LoadDiagramFromPathAsync(editor, path, engine, engine, engine, dialogs));

            Assert.Same(currentSheet, editor.ActiveSheet);
            Assert.Equal("unsaved work", editor.ActiveSheet?.Title);
            Assert.True(editor.IsModified);
            Assert.Contains("중복된 요소 ID", Assert.Single(warnings), StringComparison.Ordinal);
        });
    }

    private static DiagramFile Document(string title) => new()
    {
        Version = DiagramFile.CurrentVersion,
        Sheets = [new SheetData { Title = title }]
    };

    private static DiagramFile Read(string text) =>
        TestAccess.Call<DiagramFile>(typeof(FileService), "DeserializeAndValidateDiagram", null, text);

    private static bool IsAlreadySaved(string path, DiagramEditRevision revision) =>
        TestAccess.Call<bool>(typeof(FileService), "HasSavedRecoveryRevision", null, path, revision);
}
