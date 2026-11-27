using System.Reflection;
using Docker.DotNet.Models;
using DockerDiagram.ApplicationServices;
using DockerDiagram.Contracts;
using DockerDiagram.Diagram;
using DockerDiagram.Infrastructure;
using DockerDiagram.Models;
using DockerDiagram.ViewModels;

namespace DockerDiagram.Tests;

public sealed class VolumeReplacementTests
{
    private static readonly string[] ExpectedOriginalBinds = new[] { "existing:/existing" };

    [Fact]
    public async Task ConnectVolumeUsesEffectiveDockerNameAndPreservesInspectConfiguration()
    {
        using IDockerService service = DispatchProxy.Create<IDockerService, VolumeReplacementDockerProxy>();
        var docker = (VolumeReplacementDockerProxy)(object)service;
        IDialogService dialog = DispatchProxy.Create<IDialogService, MountDialogServiceProxy>();
        using var factory = new DockerServiceFactory(_ =>
            DispatchProxy.Create<IDockerService, VolumeReplacementDockerProxy>());
        using var main = new MainViewModel(service, dialog, factory);
        using NodeViewModel container = CreateContainer(main.ActiveSheet!, service, dialog);
        using NodeViewModel volume = CreateVolume(main.ActiveSheet!, service, dialog);
        DiagramResourceBinding binding = BindContainer(main.ActiveSheet!, container);

        bool success = await main.ConnectVolumeToContainerAsync(container, volume);

        Assert.True(success);
        Assert.Equal(1, docker.RecreateCount);
        Assert.Equal(new[] { "commit:original-id", "remove:original-id" }, docker.ReplacementSteps);
        Assert.Equal(docker.SnapshotReference, Assert.Single(docker.RecreateImages));
        Assert.Contains("actual-volume:/data", docker.LastBinds);
        Assert.DoesNotContain("display-volume:/data", docker.LastBinds);
        Assert.Equal("replacement-1", container.ContainerId);
        Assert.Equal(container.ContainerId, container.RuntimeResourceId);
        Assert.Equal(container.ContainerId, binding.RuntimeResourceId);
        Assert.True(DiagramSynchronizationOwnership.IsExplicitlyClaimed(binding, container.ContainerId));
        Assert.Equal(binding.OwnershipLabel, container.OwnershipLabel);
        Assert.False(docker.LastStartContainer);
        Assert.Equal(0, docker.StopCount);
    }

    [Fact]
    public async Task ConnectVolumePreservesOriginalStateIfSnapshotOrCopyFails()
    {
        {
            using IDockerService service = DispatchProxy.Create<IDockerService, VolumeReplacementDockerProxy>();
            var docker = (VolumeReplacementDockerProxy)(object)service;
            docker.FailCopyTo = true;
            IDialogService dialog = DispatchProxy.Create<IDialogService, MountDialogServiceProxy>();
            using var factory = new DockerServiceFactory(_ =>
                DispatchProxy.Create<IDockerService, VolumeReplacementDockerProxy>());
            using var main = new MainViewModel(service, dialog, factory);
            using NodeViewModel container = CreateContainer(main.ActiveSheet!, service, dialog);
            using NodeViewModel volume = CreateVolume(main.ActiveSheet!, service, dialog);
            DiagramResourceBinding binding = BindContainer(main.ActiveSheet!, container);

            bool success = await main.ConnectVolumeToContainerAsync(container, volume);

            Assert.False(success);
            Assert.Equal(2, docker.RecreateCount);
            Assert.All(docker.RecreateImages, image => Assert.Equal(docker.SnapshotReference, image));
            Assert.Equal("replacement-2", container.ContainerId);
            Assert.Equal(container.ContainerId, binding.RuntimeResourceId);
            Assert.True(DiagramSynchronizationOwnership.IsExplicitlyClaimed(binding, container.ContainerId));
            Assert.Equal(binding.OwnershipLabel, container.OwnershipLabel);
            Assert.Equal(ExpectedOriginalBinds, docker.LastBinds);
        }

        {
            using IDockerService service = DispatchProxy.Create<IDockerService, VolumeReplacementDockerProxy>();
            var docker = (VolumeReplacementDockerProxy)(object)service;
            docker.FailSnapshot = true;
            docker.Running = true;
            IDialogService dialog = DispatchProxy.Create<IDialogService, MountDialogServiceProxy>();
            using var factory = new DockerServiceFactory(_ => service);
            using var main = new MainViewModel(service, dialog, factory);
            using NodeViewModel container = CreateContainer(main.ActiveSheet!, service, dialog);
            using NodeViewModel volume = CreateVolume(main.ActiveSheet!, service, dialog);

            bool success = await main.ConnectVolumeToContainerAsync(container, volume);

            Assert.False(success);
            Assert.Equal("original-id", container.ContainerId);
            Assert.Equal(new[] { "commit:original-id" }, docker.ReplacementSteps);
            Assert.Equal(0, docker.RecreateCount);
            Assert.Equal(1, docker.StopCount);
            Assert.Equal("original-id", docker.LastStartedId);
        }
    }

    [Fact]
    public async Task ConnectVolumeRejectsAutoRemoveContainerBeforeDestructiveReplacement()
    {
        using IDockerService service = DispatchProxy.Create<IDockerService, VolumeReplacementDockerProxy>();
        var docker = (VolumeReplacementDockerProxy)(object)service;
        docker.AutoRemove = true;
        IDialogService dialog = DispatchProxy.Create<IDialogService, MountDialogServiceProxy>();
        using var factory = new DockerServiceFactory(_ =>
            DispatchProxy.Create<IDockerService, VolumeReplacementDockerProxy>());
        using var main = new MainViewModel(service, dialog, factory);
        using NodeViewModel container = CreateContainer(main.ActiveSheet!, service, dialog);
        using NodeViewModel volume = CreateVolume(main.ActiveSheet!, service, dialog);

        bool success = await main.ConnectVolumeToContainerAsync(container, volume);

        Assert.False(success);
        Assert.Equal(0, docker.RecreateCount);
        Assert.Equal(0, docker.StopCount);
        Assert.Empty(docker.ReplacementSteps);
    }

    [Fact]
    public async Task DisconnectVolumeRequiresBackupBeforeReplacingContainer()
    {
        bool[] cases =
        [
            false,
            true
        ];

        await Assert.AllAsync(cases, async failBackup =>
        {
            using IDockerService service = DispatchProxy.Create<IDockerService, VolumeReplacementDockerProxy>();
            var docker = (VolumeReplacementDockerProxy)(object)service;
            docker.Mounted = true;
            docker.Running = failBackup;
            docker.FailCopyFrom = failBackup;
            IDialogService dialog = DispatchProxy.Create<IDialogService, MountDialogServiceProxy>();
            using var factory = new DockerServiceFactory(_ => service);
            using var main = new MainViewModel(service, dialog, factory);
            SheetViewModel sheet = main.ActiveSheet!;
            using NodeViewModel container = CreateContainer(sheet, service, dialog);
            using NodeViewModel volume = CreateVolume(sheet, service, dialog);
            var connector = new ConnectorViewModel(container, volume, PortDirection.Right, PortDirection.Left, dialog)
            {
                RelationType = RelationType.VolumeMount,
                MountPath = "/data"
            };
            sheet.Connectors.Add(connector);
            main.Inspector.SelectedElement = connector;

            await main.Inspector.DeleteSelectedAsync();

            if (failBackup)
            {
                Assert.Contains(connector, sheet.Connectors);
                Assert.Empty(docker.ReplacementSteps);
                Assert.Equal(0, docker.RecreateCount);
                Assert.Equal("original-id", container.ContainerId);
                Assert.Equal("original-id", docker.LastStartedId);
                return;
            }

            Assert.DoesNotContain(connector, sheet.Connectors);
            Assert.Equal(new[] { "commit:original-id", "remove:original-id" }, docker.ReplacementSteps);
            Assert.Equal(docker.SnapshotReference, Assert.Single(docker.RecreateImages));
            Assert.Equal(ExpectedOriginalBinds, docker.LastBinds);
            Assert.Equal((container.ContainerId, "/data"), docker.LastCopyTarget);
        });
    }

    private static DiagramResourceBinding BindContainer(SheetViewModel sheet, NodeViewModel container)
    {
        var binding = new DiagramResourceBinding
        {
            LocalResourceId = container.Id,
            ResourceKind = RuntimeResourceKind.DockerContainer,
            Ownership = DiagramResourceOwnership.Managed,
            RuntimeResourceId = container.ContainerId,
            OwnershipLabel = DiagramSynchronizationOwnership.CreateExplicitClaim(container.ContainerId)
        };
        container.SyncBindingId = binding.BindingId;
        sheet.ResourceBindings.Add(binding);
        return binding;
    }

    private static NodeViewModel CreateContainer(
        SheetViewModel sheet,
        IDockerService service,
        IDialogService dialog)
    {
        var node = new NodeViewModel(service, service, dialog)
        {
            Name = "web",
            Type = NodeType.Container,
            ContainerId = "original-id",
            ParentSheet = sheet
        };
        sheet.Nodes.Add(node);
        return node;
    }

    private static NodeViewModel CreateVolume(
        SheetViewModel sheet,
        IDockerService service,
        IDialogService dialog)
    {
        var node = new NodeViewModel(service, service, dialog)
        {
            Name = "display-volume",
            DockerVolumeName = "actual-volume",
            Type = NodeType.Volume,
            ParentSheet = sheet
        };
        sheet.Nodes.Add(node);
        return node;
    }
}

public class MountDialogServiceProxy : DispatchProxy
{
    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        if (targetMethod?.Name == nameof(IDialogService.TryShowMountDialog))
        {
            args![0] = "/data";
            args[1] = string.Empty;
            return true;
        }

        Type returnType = targetMethod?.ReturnType ?? typeof(void);
        if (returnType == typeof(void)) return null;
        if (returnType == typeof(bool)) return true;
        if (returnType == typeof(DialogChoice)) return DialogChoice.Yes;
        return returnType.IsValueType ? Activator.CreateInstance(returnType) : null;
    }
}

public class VolumeReplacementDockerProxy : DispatchProxy
{
    public bool FailCopyFrom { get; set; }
    public bool FailCopyTo { get; set; }
    public bool FailSnapshot { get; set; }
    public bool AutoRemove { get; set; }
    public bool Running { get; set; }
    public bool Mounted { get; set; }
    public int RecreateCount { get; private set; }
    public int StopCount { get; private set; }
    public string? LastStartedId { get; private set; }
    public bool LastStartContainer { get; private set; }
    public (string ContainerId, string Path) LastCopyTarget { get; private set; }
    public IReadOnlyList<string> LastBinds { get; private set; } = Array.Empty<string>();
    public string? SnapshotReference { get; private set; }
    public List<string> ReplacementSteps { get; } = [];
    public List<string> RecreateImages { get; } = [];

    private ContainerInspectResponse CreateInspect() => new()
    {
        ID = "original-id",
        Name = "/web",
        Created = DateTime.UtcNow,
        State = new ContainerState
        {
            Status = Running ? "running" : "exited",
            Running = Running,
            Paused = false,
            StartedAt = string.Empty,
            FinishedAt = string.Empty
        },
        Config = new Config
        {
            Image = "nginx:latest",
            Env = new List<string> { "MODE=prod" }
        },
        HostConfig = new HostConfig
        {
            Binds = Mounted ? ["existing:/existing", "actual-volume:/data"] : ["existing:/existing"],
            Memory = 134217728,
            AutoRemove = AutoRemove,
            RestartPolicy = new RestartPolicy { Name = RestartPolicyKind.No }
        },
        Mounts = Mounted ? [new MountPoint { Type = "volume", Name = "actual-volume", Destination = "/data" }] : [],
        NetworkSettings = new NetworkSettings
        {
            Networks = new Dictionary<string, EndpointSettings>()
        }
    };

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        switch (targetMethod?.Name)
        {
            case nameof(IContainerService.InspectContainerAsync):
                return Task.FromResult(CreateInspect());
            case nameof(IContainerService.CopyFromContainerAsync):
                return FailCopyFrom
                    ? Task.FromException(new InvalidOperationException("backup failed"))
                    : Task.CompletedTask;
            case nameof(IContainerService.CommitContainerAsync):
                ReplacementSteps.Add($"commit:{args![0]}");
                SnapshotReference = $"{args[1]}:{args[2]}";
                return FailSnapshot
                    ? Task.FromException<string>(new InvalidOperationException("snapshot failed"))
                    : Task.FromResult("snapshot-id");
            case nameof(IContainerService.RemoveContainerAsync):
                ReplacementSteps.Add($"remove:{args![0]}");
                return Task.CompletedTask;
            case nameof(IContainerService.StartContainerAsync):
                LastStartedId = (string)args![0]!;
                return Task.CompletedTask;
            case nameof(IContainerService.StopContainerAsync):
                StopCount++;
                return Task.CompletedTask;
            case nameof(IContainerService.CopyToContainerAsync):
                LastCopyTarget = ((string)args![0]!, (string)args[2]!);
                return FailCopyTo
                    ? Task.FromException(new InvalidOperationException("copy failed"))
                    : Task.CompletedTask;
            case nameof(IContainerService.RecreateContainerFromInspectAsync):
                RecreateCount++;
                RecreateImages.Add(((ContainerInspectResponse)args![1]!).Config.Image);
                LastBinds = ((IList<string>)args![2]!).ToList();
                LastStartContainer = (bool)args[3]!;
                return Task.FromResult($"replacement-{RecreateCount}");
            case nameof(IContainerService.GetSystemInfoAsync):
                return Task.FromException<SystemInfoResponse>(new InvalidOperationException("not available"));
            case nameof(IContainerService.GetContainersAsync):
                return Task.FromResult(new List<DockerContainer>());
            case nameof(IVolumeService.GetVolumesAsync):
                return Task.FromResult(new List<DockerVolume>());
            case nameof(INetworkService.GetNetworksAsync):
                return Task.FromResult(new List<DockerNetworkGroup>());
            case nameof(IImageService.GetImagesAsync):
                return Task.FromResult(new List<DockerImage>());
            case nameof(ISystemService.PingAsync):
                return Task.FromResult(true);
            case nameof(ISystemService.MonitorDockerEventsAsync):
                return Task.Delay(Timeout.Infinite, (CancellationToken)args![1]!);
            case nameof(IDisposable.Dispose):
                return null;
            default:
                throw new NotSupportedException($"Unexpected Docker service call: {targetMethod?.Name}");
        }
    }
}
