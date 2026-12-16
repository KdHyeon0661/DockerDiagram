using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Docker.DotNet.Models;
using DockerDiagram.ApplicationServices;
using DockerDiagram.Common;
using DockerDiagram.Contracts;
using DockerDiagram.Diagram;
using DockerDiagram.Models;
using DockerDiagram.ViewModels;

namespace DockerDiagram.Tests;

public sealed class DiagramTests
{
    [Fact]
    public void PlacingNodesKeepsTheirStartingPositions()
    {
        using var diagram = new TestSheet();
        var first = diagram.Sheet.PlaceNodeAt(new DockerContainer { Name = "api" }, 120, 220);
        var next = diagram.Sheet.PlaceNodeAt(new DockerContainer { Name = "db" }, 430, 90);
        Assert.Equal((120d, 220d), (first.X, first.Y));
        Assert.Equal((430d, 90d), (next.X, next.Y));
        Assert.Equal(2, diagram.Sheet.Nodes.Count);
        Assert.All(diagram.Sheet.Nodes, node => Assert.Same(diagram.Sheet, node.ParentSheet));
    }

    [Fact]
    public Task DeletingAConnectorUnindexesItsEndpointsAndRemovesItsMountAsync() => TestAccess.OnStaAsync(async () =>
    {
        using var project = new TestProject();
        var sheet = project.ActiveSheet;
        var first = sheet.PlaceNodeAt(new DockerContainer { Name = "web" }, 20, 20);
        var volume = DiagramNodeFactory.CreateVolume(project.Engine, project.Engine, project.Dialogs, "data", 300, 0, false);
        sheet.Nodes.Add(volume);
        first.SetMountSpecifications(
        [
            new ContainerMountSpec { Kind = MountKind.Volume, Source = "data", Target = "/old" },
            new ContainerMountSpec { Kind = MountKind.Tmpfs, Target = "/cache" }
        ]);
        var mount = new ConnectorViewModel(first, volume, PortDirection.Right, PortDirection.Left, project.Dialogs)
        {
            RelationType = RelationType.VolumeMount,
            MountPath = "/old"
        };
        sheet.Connectors.Add(mount);
        Assert.Same(mount, Assert.Single(sheet.ConnectorsFor(first)));
        Assert.Same(mount, Assert.Single(sheet.ConnectorsFor(volume)));
        mount.MountPath = "/new";

        Assert.Equal(new[] { "/cache", "/new" },
            DockerGroupConnections.ResolveRuntimeMounts(sheet, first, out _).Select(spec => spec.Target));
        await project.Editor.History.ExecuteAndRecordAsync(project.Editor.CreateConnectorDeleteCommand(sheet, mount), sheet);
        Assert.Empty(sheet.ConnectorsFor(first));
        Assert.Empty(sheet.ConnectorsFor(volume));
        Assert.Equal("/cache", Assert.Single(DockerGroupConnections.ResolveRuntimeMounts(sheet, first, out _)).Target);
    });

    [Fact]
    public async Task ResizingVisualGroupPreservesMemberCoordinatesAsync()
    {
        using var diagram = new TestSheet();
        var group = diagram.Group("box");
        var node = diagram.Container("api", 120, 140);
        await group.AddNodeAsync(node);

        group.Width += 250;
        group.Height += 100;

        Assert.Contains(node, group.ContainedNodes);
        Assert.Equal((120d, 140d), (node.X, node.Y));
    }

    [Fact]
    public Task ConnectionHitTestingChoosesTheRequestedElementUnderAnExistingLineAsync() => TestAccess.OnStaAsync(() =>
    {
        using var diagram = new TestSheet();
        var group = diagram.Group("left", 25, 25);
        var node = diagram.Container("target", 80, 80);
        var source = diagram.Container("source", 450, 80);
        var line = new ConnectorViewModel(source, node, PortDirection.Left, PortDirection.Right, diagram.Dialogs);
        var canvas = new Canvas();
        AddHitArea(canvas, group, 25, 25, 240, 240);
        AddHitArea(canvas, node, 80, 80, 100, 100);
        AddHitArea(canvas, line, 90, 100, 150, 5);
        canvas.Measure(new Size(600, 400));
        canvas.Arrange(new Rect(0, 0, 600, 400));
        var point = new Point(120, 102);
        Assert.Same(node, MainWindow.HitConnectionTarget(canvas, point, preferGroup: false, _ => true));
        Assert.Same(group, MainWindow.HitConnectionTarget(canvas, point, preferGroup: true, _ => true));
        Assert.Same(group, MainWindow.HitConnectionTarget(canvas, point, preferGroup: false, item => item != node));
    });

    [Fact]
    public Task NewAndReconnectedEdgesRejectSelfAndDuplicatesAsync() => TestAccess.OnStaAsync(() =>
    {
        using var project = new TestProject();
        var sheet = project.ActiveSheet;
        var web = sheet.PlaceNodeAt(new DockerContainer { Name = "web" }, 20, 20);
        var db = sheet.PlaceNodeAt(new DockerContainer { Name = "db" }, 450, 20);
        var cache = sheet.PlaceNodeAt(new DockerContainer { Name = "cache" }, 450, 220);
        Assert.False(sheet.TryAddDirectedConnection(web, web, RelationType.Dependency));
        Assert.True(sheet.TryAddDirectedConnection(web, db, RelationType.Dependency));
        Assert.False(sheet.TryAddDirectedConnection(web, db, RelationType.Dependency));
        Assert.True(sheet.TryAddDirectedConnection(web, cache, RelationType.Dependency));
        var edge = Assert.Single(sheet.Connectors, item => item.Target == cache);
        Assert.False(project.Editor.TryReconnect(edge, web, PortDirection.Right, web, PortDirection.Left));
        Assert.False(project.Editor.TryReconnect(edge, web, PortDirection.Right, db, PortDirection.Left));
        Assert.Same(cache, edge.Target);
        Assert.Equal(2, sheet.Connectors.Count);
    });

    [Fact]
    public Task GroupStartRunsEachContainerOnceWithoutRemovingItsCycleAsync() => TestAccess.OnStaAsync(async () =>
    {
        var started = new List<string>();
        using var diagram = new TestSheet(engine: (method, args) => method.Name switch
        {
            nameof(IContainerService.StartContainerAsync) => RecordStart((string)args[0]!),
            nameof(IContainerService.InspectContainerAsync) => Task.FromResult(new ContainerInspectResponse
                { ID = (string)args[0]!, State = new ContainerState { Running = true, Status = "running" } }),
            _ => throw new InvalidOperationException(method.Name)
        }, dialogs: (method, _) => method.Name switch
        {
            nameof(IDialogService.SetBusyCursor) or nameof(IDialogService.ShowMessage) => null,
            _ => throw new InvalidOperationException(method.Name)
        });
        var relay = diagram.Container("relay");
        var web = diagram.Container("web", 400);
        var archive = diagram.Container("archive", 800);
        var group = diagram.Group("batch");
        foreach (var node in new[] { relay, web, archive })
        {
            node.ContainerId = node.Name;
            node.BindingState = RuntimeBindingState.Bound;
            node.ApplyObservedContainerState(connected: true, dockerState: "exited");
            await group.AddNodeAsync(node, isRestoring: true);
        }
        Assert.True(diagram.Sheet.TryAddDirectedConnection(web, relay, RelationType.Dependency));
        Assert.True(diagram.Sheet.TryAddDirectedConnection(relay, archive, RelationType.Dependency));
        Assert.True(diagram.Sheet.TryAddDirectedConnection(archive, web, RelationType.Dependency));
        Assert.Single(DockerGroupConnections.DependencyTargets(diagram.Sheet, archive), node => node == web);
        await Assert.IsType<AsyncRelayCommand>(group.StartAllCommand).ExecuteAsync(null);
        Assert.Equal(new[] { "archive", "relay", "web" }, started.Order());
        Assert.Equal(3, diagram.Sheet.Connectors.Count);

        Task RecordStart(string id)
        {
            started.Add(id);
            return Task.CompletedTask;
        }
    });

    [Fact]
    public void ContainerGroupAndVolumeRelationsKeepTheirDirection()
    {
        using var diagram = new TestSheet();
        var container = diagram.Container("web");
        var group = diagram.Group("stack");
        var volume = DiagramNodeFactory.CreateVolume(diagram.Engine, diagram.Engine, diagram.Dialogs, "store", 0, 0, false);
        Assert.Equal(RelationType.ContainerToGroup, DockerGroupConnections.Classify(container, group));
        Assert.Equal(RelationType.GroupVolumeMount, DockerGroupConnections.Classify(group, volume));
        Assert.Equal(RelationType.DiagramFlow, DockerGroupConnections.Classify(volume, group));
        var path = DiagramNodeFactory.CreateHostPath(diagram.Engine, diagram.Engine, diagram.Dialogs);
        Assert.Equal(RelationType.VolumeMount, DockerGroupConnections.Classify(container, path));
        var source = diagram.Group("source");
        var destination = diagram.Group("destination", 600);
        Assert.Equal(RelationType.DiagramFlow, DockerGroupConnections.Classify(source, destination));
        diagram.Sheet.Connectors.Add(new ConnectorViewModel(source, destination, PortDirection.Right, PortDirection.Left,
            diagram.Dialogs) { RelationType = RelationType.DiagramFlow });
        Assert.Empty(source.ContainedNodes);
        Assert.Empty(destination.ContainedNodes);
    }

    [Fact]
    public async Task RouteUsesTheBorderOfEachNodeAsync()
    {
        await TestAccess.OnStaAsync(() =>
        {
            using var diagram = new TestSheet();
            var source = diagram.Container("front", 100, 100);
            var destination = diagram.Container("back", 660, 100);
            source.Width = destination.Width = 160;
            source.Height = destination.Height = 80;
            var route = ConnectorRoutePlanner.Calculate(source, destination);
            Assert.True(route.Points.Count >= 2);
            Assert.Equal(PortDirection.Right, route.SourceDirection);
            Assert.Equal(PortDirection.Left, route.TargetDirection);
            Assert.Equal(new Point(260, 140), route.Points[0]);
            Assert.Equal(new Point(660, 140), route.Points[^1]);
        });
    }

    [Fact]
    public void OverlappingGroupsUseDeterministicLayering()
    {
        using var diagram = new TestSheet();
        var big = diagram.Group("outer", 0, 0, 700, 600);
        var small = diagram.Group("inner", 60, 60, 320, 220);
        diagram.Sheet.UpdateGroupLayering();
        Assert.NotEqual(small.ZIndex, big.ZIndex);
        Assert.True(small.ZIndex > big.ZIndex);
    }

    [Fact]
    public void ViewportCenterSurvivesWindowSizeChanges()
    {
        using var diagram = new TestSheet();
        var sheet = diagram.Sheet;
        sheet.Scale = 1.5;
        sheet.OffsetX = 300;
        sheet.OffsetY = 200;
        Assert.True(sheet.CaptureViewportCenter(800, 600));
        Assert.True(sheet.RestoreViewportOffset(1000, 700));
        Assert.Equal(400, sheet.OffsetX, 5);
        Assert.Equal(250, sheet.OffsetY, 5);
    }

    [Fact]
    public Task ClearingAnUnappliedSheetKeepsTheTabAndDiscardsItsCanvasAsync() => TestAccess.OnStaAsync(async () =>
    {
        bool confirmed = false;
        var dialogs = TestDouble.Create<IDialogService>((method, _) =>
        {
            Assert.Equal(nameof(IDialogService.ShowConfirm), method.Name);
            return confirmed;
        });
        using var project = new TestProject(dialogs: dialogs);
        var sheet = project.ActiveSheet;
        var first = sheet.PlaceNodeAt(new DockerContainer { Name = "a" }, 20, 0);
        var second = sheet.PlaceNodeAt(new DockerContainer { Name = "b" }, 380, 0);
        sheet.AddGroup(new GroupViewModel(0, 0, 250, 200, project.Engine, project.Dialogs, "shell", GroupType.General));
        Assert.True(sheet.TryAddDirectedConnection(first, second, RelationType.Dependency));
        await project.Editor.ClearSheetContentsWithSynchronizationAsync(sheet);
        Assert.Equal(2, sheet.Nodes.Count);
        Assert.Single(sheet.Groups);
        Assert.Single(sheet.Connectors);

        confirmed = true;
        await project.Editor.ClearSheetContentsWithSynchronizationAsync(sheet);
        Assert.Same(sheet, project.ActiveSheet);
        Assert.Empty(sheet.Nodes);
        Assert.Empty(sheet.Groups);
        Assert.Empty(sheet.Connectors);
        Assert.True(project.Editor.IsModified);
    });

    [Fact]
    public Task RealSheetMovesKeepTheirOwnUndoAndRedoBranchesAsync() => TestAccess.OnStaAsync(async () =>
    {
        using var project = new TestProject();
        var editor = project.Editor;
        var first = project.ActiveSheet;
        var node = first.PlaceNodeAt(new DockerContainer { Name = "first" }, 20, 40);
        editor.SheetManager.AddSheet();
        var second = project.ActiveSheet;
        var other = second.PlaceNodeAt(new DockerContainer { Name = "second" }, 60, 80);
        var undo = Assert.IsType<AsyncRelayCommand>(editor.History.UndoCommand);
        var redo = Assert.IsType<AsyncRelayCommand>(editor.History.RedoCommand);

        await MoveAsync(other, 110);
        await undo.ExecuteAsync(null);
        Assert.Equal(60, other.X);
        Assert.True(editor.History.CanRedo);
        Assert.True(editor.SheetManager.TrySelectSheet(first));
        await MoveAsync(node, 100);
        Assert.True(editor.SheetManager.TrySelectSheet(second));
        Assert.True(editor.History.CanRedo);
        Assert.True(editor.SheetManager.TrySelectSheet(first));

        Assert.True(editor.History.CanUndo);
        await undo.ExecuteAsync(null);
        Assert.Equal(20, node.X);
        Assert.Equal(60, other.X);
        Assert.True(editor.History.CanRedo);
        await redo.ExecuteAsync(null);
        Assert.Equal(100, node.X);
        await undo.ExecuteAsync(null);
        await MoveAsync(node, 140);
        Assert.False(editor.History.CanRedo);
        Assert.True(editor.History.CanUndo);
        Assert.True(editor.SheetManager.TrySelectSheet(second));
        await redo.ExecuteAsync(null);
        Assert.Equal(110, other.X);
        Assert.Equal(140, node.X);

        Task MoveAsync(NodeViewModel target, double x)
        {
            var before = new Rect(target.X, target.Y, target.Width, target.Height);
            target.X = x;
            return editor.CompleteNodeRectChangeAsync(target, before,
                new Rect(target.X, target.Y, target.Width, target.Height), "move");
        }
    });

    [Fact]
    public void DeclinedDockerHistoryCannotBeEnabled()
    {
        int confirmations = 0;
        var dialogs = TestDouble.Create<IDialogService>((method, _) =>
        {
            Assert.Equal(nameof(IDialogService.ShowConfirm), method.Name);
            confirmations++;
            return false;
        });
        var history = new UndoRedoManagerViewModel(dialogs);
        history.IncludeDockerResourceHistory = true;

        Assert.Equal(1, confirmations);
        Assert.False(history.IncludeDockerResourceHistory);
    }

    private static void AddHitArea(Canvas canvas, object item, double x, double y, double width, double height)
    {
        var region = new Border { DataContext = item, Background = Brushes.Transparent, Width = width, Height = height };
        Canvas.SetLeft(region, x);
        Canvas.SetTop(region, y);
        canvas.Children.Add(region);
    }
}
