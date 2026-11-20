using System.Reflection;
using DockerDiagram.Contracts;
using DockerDiagram.Diagram;
using DockerDiagram.Models;
using DockerDiagram.ViewModels;

namespace DockerDiagram.Tests;

public sealed class ContainerMountSynchronizationTests
{
    [Theory]
    [InlineData("./relative", "/data", "절대 Docker 호스트 경로")]
    [InlineData("C:\\data", "relative", "절대 경로")]
    public async Task ApplyingMountEditsRejectsRelativeHostAndContainerPaths(
        string source, string target, string expectedMessage)
    {
        using IDockerService docker = DispatchProxy.Create<IDockerService, TrackingDockerServiceProxy>();
        IDialogService dialogs = DispatchProxy.Create<IDialogService, RecordingSynchronizationDialogProxy>();
        using var sheet = new SheetViewModel("Mounts", new ConnectionProfile(), docker, dialogs);
        var container = new NodeViewModel(docker, docker, dialogs)
        {
            Type = NodeType.Container,
            ContainerId = "container-1",
            BindingState = RuntimeBindingState.Bound,
            ParentSheet = sheet
        };
        sheet.Nodes.Add(container);
        var operations = container.ContainerOperations;
        operations.AddBindMountCommand.Execute(null);
        MountDisplayItem mount = Assert.Single(operations.BindMountItems);
        mount.Source = source;
        mount.Target = target;

        await operations.ApplyRecreateChangesCommand.ExecuteAsync(null);

        var recording = (RecordingSynchronizationDialogProxy)(object)dialogs;
        Assert.Contains(expectedMessage, recording.LastError, StringComparison.Ordinal);
    }

    [Fact]
    public void StructuredContainerCreationKeepsItsOwnServiceContract()
    {
        MethodInfo overload = typeof(IContainerService).GetMethods().Single(method =>
            method.Name == nameof(IContainerService.CreateAndStartContainerAsync) &&
            method.GetParameters().Any(parameter =>
                parameter.ParameterType == typeof(IReadOnlyList<ContainerMountSpec>)));
        Assert.True(overload.IsAbstract);
    }

    [Fact]
    public void SynchronizationCreatesDistinctVolumeAndHostPathNodesButKeepsTmpfsInternal()
    {
        using IDockerService dockerService = DispatchProxy.Create<IDockerService, TrackingDockerServiceProxy>();
        IDialogService dialogService = DispatchProxy.Create<IDialogService, LenientDialogServiceProxy>();
        using var sheet = new SheetViewModel("Mounts", new ConnectionProfile(), dockerService, dialogService);
        var container = new NodeViewModel(dockerService, dockerService, dialogService)
        {
            Type = NodeType.Container,
            Name = "api",
            ContainerId = "container-1",
            ParentSheet = sheet,
            X = 100,
            Y = 100
        };
        sheet.Nodes.Add(container);

        sheet.SynchronizeContainerMounts(
            container,
            [
                new ContainerMountSpec { Kind = MountKind.Volume, Source = "api-data", Target = "/data", VolumeNoCopy = true },
                new ContainerMountSpec { Kind = MountKind.Bind, Source = "C:\\host\\config", Target = "/config", ReadOnly = true, BindPropagation = "rshared" },
                new ContainerMountSpec { Kind = MountKind.Tmpfs, Target = "/run/cache", TmpfsSizeBytes = 1024 }
            ]);

        NodeViewModel volume = Assert.Single(sheet.Nodes, node => node.Type == NodeType.Volume);
        NodeViewModel hostPath = Assert.Single(sheet.Nodes, node => node.Type == NodeType.HostPath);
        Assert.Equal("api-data", volume.EffectiveVolumeName);
        Assert.Equal("C:\\host\\config", hostPath.HostPath);
        Assert.DoesNotContain(sheet.Nodes, node => node.Name.Contains("tmpfs", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(3, container.MountCount);
        Assert.Equal(1, container.TmpfsMountCount);
        Assert.Equal(2, sheet.Connectors.Count(connector => connector.RelationType == RelationType.VolumeMount));

        ConnectorViewModel bindConnector = Assert.Single(sheet.Connectors, connector => connector.MountKind == MountKind.Bind);
        Assert.True(bindConnector.MountReadOnly);
        Assert.Contains("rshared", bindConnector.MountOptions, StringComparison.Ordinal);
    }

    [Fact]
    public void ResynchronizationRemovesStaleBindConnectorAndOrphanHostPathNode()
    {
        using IDockerService dockerService = DispatchProxy.Create<IDockerService, TrackingDockerServiceProxy>();
        IDialogService dialogService = DispatchProxy.Create<IDialogService, LenientDialogServiceProxy>();
        using var sheet = new SheetViewModel("Mounts", new ConnectionProfile(), dockerService, dialogService);
        var container = new NodeViewModel(dockerService, dockerService, dialogService)
        {
            Type = NodeType.Container,
            Name = "api",
            ParentSheet = sheet
        };
        sheet.Nodes.Add(container);
        sheet.SynchronizeContainerMounts(
            container,
            [new ContainerMountSpec { Kind = MountKind.Bind, Source = "/host/config", Target = "/config" }]);

        sheet.SynchronizeContainerMounts(
            container,
            [new ContainerMountSpec { Kind = MountKind.Volume, Source = "api-data", Target = "/data" }]);

        Assert.DoesNotContain(sheet.Nodes, node => node.Type == NodeType.HostPath);
        Assert.Single(sheet.Nodes, node => node.Type == NodeType.Volume);
        ConnectorViewModel connector = Assert.Single(sheet.Connectors);
        Assert.Equal(MountKind.Volume, connector.MountKind);
        Assert.Equal("/data", connector.MountPath);
        Assert.Single(container.MountSpecifications);
    }

}
