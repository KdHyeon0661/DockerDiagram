using System.Reflection;
using DockerDiagram.Contracts;
using DockerDiagram.Infrastructure;
using DockerDiagram.Models;
using DockerDiagram.ViewModels;

namespace DockerDiagram.Tests;

public sealed class NodeLifetimeTests
{
    [Fact]
    public async Task CleanupRunsOnlyWhenSheetCanBeDeleted()
    {
        using IDockerService dockerService = DispatchProxy.Create<IDockerService, TrackingDockerServiceProxy>();
        IDialogService dialogService = DispatchProxy.Create<IDialogService, LenientDialogServiceProxy>();
        using var factory = new DockerServiceFactory(_ => dockerService);
        using var main = new MainViewModel(dockerService, dialogService, factory);
        SheetViewModel firstSheet = Assert.Single(main.AllSheets);
        var cleanup = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        int cleanupCalls = 0;

        Task<bool> CleanAsync()
        {
            cleanupCalls++;
            return cleanup.Task;
        }

        Assert.False(await main.SheetManager.DeleteSheetWithCleanupAsync(firstSheet, CleanAsync)
            .WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(0, cleanupCalls);

        main.SheetManager.AddSheet();
        SheetViewModel secondSheet = main.ActiveSheet!;
        Task<bool> deletion = main.SheetManager.DeleteSheetWithCleanupAsync(secondSheet, CleanAsync);
        Assert.Equal(1, cleanupCalls);
        Assert.False(main.SheetManager.DeleteSheet(firstSheet));

        cleanup.SetResult(true);
        Assert.True(await deletion.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Same(firstSheet, Assert.Single(main.AllSheets));
    }

    [Fact]
    public void NodeAndSheetRemovalDetachSelectionsAndStopMonitoring()
    {
        using IDockerService dockerService =
            DispatchProxy.Create<IDockerService, TrackingDockerServiceProxy>();
        IDialogService dialogService =
            DispatchProxy.Create<IDialogService, LenientDialogServiceProxy>();
        using var factory = new DockerServiceFactory(_ => dockerService);
        using var main = new MainViewModel(dockerService, dialogService, factory);

        SheetViewModel firstSheet = main.ActiveSheet!;
        var directlyRemoved = CreateContainer(
            dockerService,
            dialogService,
            "container-1",
            "web");
        firstSheet.Nodes.Add(directlyRemoved);
        directlyRemoved.IsSelected = true;
        directlyRemoved.IsPrimarySelection = true;
        Assert.True(directlyRemoved.IsMonitoring);

        firstSheet.Nodes.Remove(directlyRemoved);

        Assert.Null(directlyRemoved.ParentSheet);
        Assert.False(directlyRemoved.IsSelected);
        Assert.False(directlyRemoved.IsMonitoring);

        main.SheetManager.AddSheet();
        SheetViewModel deletedSheet = main.ActiveSheet!;
        var removedWithSheet = CreateContainer(
            dockerService,
            dialogService,
            "container-2",
            "worker");
        deletedSheet.Nodes.Add(removedWithSheet);
        removedWithSheet.IsSelected = true;
        removedWithSheet.IsPrimarySelection = true;
        Assert.True(removedWithSheet.IsMonitoring);

        main.SheetManager.DeleteSheet(deletedSheet);

        Assert.DoesNotContain(deletedSheet, main.AllSheets);
        Assert.Null(removedWithSheet.ParentSheet);
        Assert.False(removedWithSheet.IsSelected);
        Assert.False(removedWithSheet.IsMonitoring);
    }

    private static NodeViewModel CreateContainer(
        IDockerService dockerService,
        IDialogService dialogService,
        string id,
        string name) =>
        new(dockerService, dockerService, dialogService)
        {
            Type = NodeType.Container,
            ContainerId = id,
            Name = name
        };
}
