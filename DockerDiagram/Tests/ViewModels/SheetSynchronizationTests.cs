using System.Reflection;
using DockerDiagram.ApplicationServices;
using DockerDiagram.Contracts;
using DockerDiagram.Infrastructure;
using DockerDiagram.Models;
using DockerDiagram.ViewModels;

namespace DockerDiagram.Tests;

public sealed class SheetSynchronizationTests
{
    [Fact]
    public async Task EnteringUnsynchronizedModeAccountsForCurrentResourcesAndRuntimeLoss()
    {
        {
            using var context = new SynchronizationTestContext();
            SheetViewModel sheet = Assert.IsType<SheetViewModel>(context.Main.ActiveSheet);

            Assert.True(sheet.IsSyncEnabled);
            Assert.False(sheet.IsDiagramInteractionLocked);
            Assert.True(sheet.IsDiagramEditingEnabled);
            Assert.Equal(SheetSyncDisplayState.Synchronized, sheet.SyncDisplayState);
            Assert.Equal("↔", sheet.SyncStatusSymbol);
            Assert.True(sheet.CanSwitchToUnsynchronized);

            sheet.SyncCondition = SheetSyncCondition.Applying;
            Assert.Equal(SheetSyncDisplayState.Pending, sheet.SyncDisplayState);
            Assert.Equal("↔", sheet.SyncStatusSymbol);
            sheet.SyncCondition = SheetSyncCondition.Conflict;
            Assert.Equal(SheetSyncDisplayState.Problem, sheet.SyncDisplayState);
            sheet.SyncCondition = SheetSyncCondition.Clean;
            Assert.Equal(SheetSyncDisplayState.Synchronized, sheet.SyncDisplayState);

            await context.Main.SheetManager.ToggleSheetSynchronizationAsync(sheet);

            Assert.False(sheet.IsSyncEnabled);
            Assert.True(sheet.IsDiagramInteractionLocked);
            Assert.False(sheet.IsDiagramEditingEnabled);
            Assert.Equal(SheetSyncDisplayState.Unsynchronized, sheet.SyncDisplayState);
            Assert.Equal("×", sheet.SyncStatusSymbol);

            double zoom = sheet.Scale - 0.1;
            sheet.Scale = zoom;
            Assert.Equal(zoom, sheet.Scale);
        }

        {
            RuntimeResourceKind[] blockingKinds =
            [
                RuntimeResourceKind.DockerContainer,
                RuntimeResourceKind.DockerVolume,
                RuntimeResourceKind.DockerNetwork,
                RuntimeResourceKind.SwarmService,
                RuntimeResourceKind.SwarmVolume,
                RuntimeResourceKind.SwarmOverlayNetwork,
                RuntimeResourceKind.SwarmSecret,
                RuntimeResourceKind.SwarmConfig
            ];

            foreach (RuntimeResourceKind kind in blockingKinds)
            {
                using var context = new SynchronizationTestContext();
                SheetViewModel sheet = Assert.IsType<SheetViewModel>(context.Main.ActiveSheet);
                sheet.ResourceBindings.Add(new DiagramResourceBinding
                {
                    BindingId = $"binding-{kind}",
                    ResourceKind = kind,
                    Ownership = DiagramResourceOwnership.Managed,
                    RuntimeResourceId = $"runtime-{kind}",
                    HasEverApplied = true
                });

                await context.Main.SheetManager.ToggleSheetSynchronizationAsync(sheet);

                Assert.True(sheet.IsSyncEnabled);
                Assert.False(sheet.IsDiagramInteractionLocked);
                Assert.Equal(1, context.Dialog.InfoCount);

                sheet.IsRuntimeUnavailable = true;
                context.Main.SheetManager.EnterUnsynchronizedModeForUnavailableRuntime(sheet);

                Assert.False(sheet.IsSyncEnabled);
                Assert.True(sheet.IsDiagramInteractionLocked);
            }
        }

        {
            using var context = new SynchronizationTestContext();
            SheetViewModel sheet = Assert.IsType<SheetViewModel>(context.Main.ActiveSheet);
            GroupViewModel group = AddNetworkDesign(sheet, context.DockerService, context.DialogService, "deleted-network");
            var binding = new DiagramResourceBinding
            {
                BindingId = group.SyncBindingId,
                LocalResourceId = group.Id,
                ResourceKind = RuntimeResourceKind.DockerNetwork,
                Ownership = DiagramResourceOwnership.Managed,
                RuntimeResourceId = "network-id",
                HasEverApplied = true
            };
            sheet.ResourceBindings.Add(binding);
            sheet.OfflineChangedBindingIds.Add(binding.BindingId);
            Assert.True(sheet.HasDockerResources);

            sheet.ForgetSynchronizationBinding(group);
            sheet.Groups.Remove(group);

            Assert.Empty(sheet.ResourceBindings);
            Assert.DoesNotContain(binding.BindingId, sheet.OfflineChangedBindingIds);
            Assert.False(sheet.HasDockerResources);

            await context.Main.SheetManager.ToggleSheetSynchronizationAsync(sheet);
            Assert.False(sheet.IsSyncEnabled);
        }
    }

    [Fact]
    public async Task UnsynchronizedDesignIsFullyAppliedWhenEnabledAndRemainsLockedWhenPlanningFails()
    {
        using (var success = new SynchronizationTestContext())
        {
            SheetViewModel sheet = Assert.IsType<SheetViewModel>(success.Main.ActiveSheet);
            sheet.SyncParticipation = SheetSyncParticipation.Excluded;
            (GroupViewModel network, NodeViewModel volume, NodeViewModel container) =
                AddCompleteDockerDesign(sheet, success.DockerService, success.DialogService);

            await success.Main.SheetManager.ToggleSheetSynchronizationAsync(sheet);

            Assert.True(sheet.IsSyncEnabled);
            Assert.False(sheet.IsDiagramInteractionLocked);
            Assert.Equal("sync-network", Assert.Single(success.Docker.CreatedNetworkNames));
            Assert.Equal("sync-volume", Assert.Single(success.Docker.CreatedVolumeNames));
            Assert.Equal("sync-container", Assert.Single(success.Docker.CreatedContainerNames));
            Assert.False(string.IsNullOrWhiteSpace(network.Id));
            Assert.False(string.IsNullOrWhiteSpace(volume.RuntimeResourceId));
            Assert.False(string.IsNullOrWhiteSpace(container.RuntimeResourceId));
            Assert.Equal(3, sheet.ResourceBindings.Count);
            Assert.All(sheet.ResourceBindings, binding =>
            {
                Assert.Equal(DiagramResourceOwnership.Managed, binding.Ownership);
                Assert.Equal(DiagramResourceSyncState.Synchronized, binding.SyncState);
                Assert.False(string.IsNullOrWhiteSpace(binding.RuntimeResourceId));
            });
        }

        using (var failure = new SynchronizationTestContext(pingAvailable: false))
        {
            SheetViewModel sheet = Assert.IsType<SheetViewModel>(failure.Main.ActiveSheet);
            sheet.SyncParticipation = SheetSyncParticipation.Excluded;
            AddNetworkDesign(sheet, failure.DockerService, failure.DialogService, "failed-network");

            await failure.Main.SheetManager.ToggleSheetSynchronizationAsync(sheet);

            Assert.False(sheet.IsSyncEnabled);
            Assert.True(sheet.IsDiagramInteractionLocked);
            Assert.Empty(failure.Docker.CreatedNetworkNames);
            Assert.Equal(1, failure.Dialog.ErrorCount);
        }
    }

    [Fact]
    public void RuntimeRefreshLeavesUnsynchronizedSheetStateUntouched()
    {
        using var context = new SynchronizationTestContext();
        SheetViewModel sheet = Assert.IsType<SheetViewModel>(context.Main.ActiveSheet);
        sheet.PlaceNodeAt(
            new DockerContainer
            {
                Id = "container-id",
                Name = "container",
                Image = "nginx:alpine",
                State = "running"
            },
            40,
            40);
        NodeViewModel node = Assert.Single(sheet.Nodes);
        Assert.True(node.IsDockerConnected);

        context.Main.SheetManager.EnterUnsynchronizedModeForUnavailableRuntime(sheet);
        context.Main.Explorer.UpdateDiagramConnectionStates();

        Assert.True(node.IsDockerConnected);

        sheet.SyncParticipation = SheetSyncParticipation.Included;
        context.Main.Explorer.UpdateDiagramConnectionStates();

        Assert.False(node.IsDockerConnected);
    }

    private static GroupViewModel AddNetworkDesign(
        SheetViewModel sheet,
        IDockerService dockerService,
        IDialogService dialogService,
        string name)
    {
        var group = new GroupViewModel(
            20,
            20,
            400,
            260,
            dockerService,
            dialogService,
            name,
            GroupType.Network)
        {
            ResourceKind = RuntimeResourceKind.DockerNetwork,
            RuntimeKind = RuntimeKind.DockerEngine,
            SyncBindingId = Guid.NewGuid().ToString("N")
        };
        sheet.AddGroup(group);
        return group;
    }

    private static (GroupViewModel Network, NodeViewModel Volume, NodeViewModel Container)
        AddCompleteDockerDesign(
            SheetViewModel sheet,
            IDockerService dockerService,
            IDialogService dialogService)
    {
        GroupViewModel network = AddNetworkDesign(
            sheet,
            dockerService,
            dialogService,
            "sync-network");
        NodeViewModel volume = DiagramNodeFactory.CreateVolume(
            dockerService,
            dockerService,
            dialogService,
            "sync-volume",
            460,
            20,
            isConnected: false);
        volume.ParentSheet = sheet;
        volume.RuntimeKind = RuntimeKind.DockerEngine;
        volume.ResourceKind = RuntimeResourceKind.DockerVolume;
        volume.SyncBindingId = Guid.NewGuid().ToString("N");
        sheet.Nodes.Add(volume);

        NodeViewModel container = DiagramNodeFactory.CreateContainer(
            dockerService,
            dockerService,
            dialogService);
        container.Name = "sync-container";
        container.ImageName = "nginx:alpine";
        container.X = 460;
        container.Y = 320;
        container.ParentSheet = sheet;
        container.RuntimeKind = RuntimeKind.DockerEngine;
        container.ResourceKind = RuntimeResourceKind.DockerContainer;
        container.SyncBindingId = Guid.NewGuid().ToString("N");
        sheet.Nodes.Add(container);

        return (network, volume, container);
    }
}

internal sealed class SynchronizationTestContext : IDisposable
{
    public SynchronizationTestContext(bool pingAvailable = true)
    {
        DockerService = DispatchProxy.Create<IDockerService, SynchronizationDockerServiceProxy>();
        Docker = (SynchronizationDockerServiceProxy)(object)DockerService;
        Docker.PingAvailable = pingAvailable;
        DialogService = DispatchProxy.Create<IDialogService, RecordingSynchronizationDialogProxy>();
        Dialog = (RecordingSynchronizationDialogProxy)(object)DialogService;
        Factory = new DockerServiceFactory(_ => DockerService);
        Main = new MainViewModel(DockerService, DialogService, Factory);
    }

    public IDockerService DockerService { get; }
    public SynchronizationDockerServiceProxy Docker { get; }
    public IDialogService DialogService { get; }
    public RecordingSynchronizationDialogProxy Dialog { get; }
    public DockerServiceFactory Factory { get; }
    public MainViewModel Main { get; }

    public void Dispose()
    {
        Main.Dispose();
        Factory.Dispose();
        DockerService.Dispose();
    }
}

public class SynchronizationDockerServiceProxy : DispatchProxy
{
    private readonly List<DockerContainer> _containers = [];
    private readonly List<DockerVolume> _volumes = [];
    private readonly List<DockerNetworkGroup> _networks = [];

    public bool PingAvailable { get; set; } = true;
    public List<string> CreatedContainerNames { get; } = [];
    public List<string> CreatedVolumeNames { get; } = [];
    public List<string> CreatedNetworkNames { get; } = [];

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        switch (targetMethod?.Name)
        {
            case nameof(ISystemService.PingAsync):
                return Task.FromResult(PingAvailable);
            case nameof(IContainerService.GetContainersAsync):
                return Task.FromResult(_containers.ToList());
            case nameof(IVolumeService.GetVolumesAsync):
                return Task.FromResult(_volumes.ToList());
            case nameof(INetworkService.GetNetworksAsync):
                return Task.FromResult(_networks.ToList());
            case nameof(IImageService.GetImagesAsync):
                return Task.FromResult(new List<DockerImage>());
            case nameof(IImageService.PullImageAsync):
                return Task.CompletedTask;
            case nameof(IContainerService.CreateAndStartContainerAsync):
                return CreateContainerAsync(args!);
            case nameof(IVolumeService.CreateVolumeAsync):
                return CreateVolumeAsync(args!);
            case nameof(INetworkService.CreateNetworkAsync):
                return CreateNetworkAsync(args!);
            case nameof(IDisposable.Dispose):
                return null;
            default:
                throw new NotSupportedException($"Unexpected Docker service call: {targetMethod?.Name}");
        }
    }

    private Task<string> CreateContainerAsync(object?[] args)
    {
        string name = (string)args[0]!;
        string id = $"container-{CreatedContainerNames.Count + 1}";
        var labels = args[12] as Dictionary<string, string> ?? [];
        CreatedContainerNames.Add(name);
        _containers.Add(new DockerContainer
        {
            Id = id,
            Name = name,
            Image = $"{args[1]}:{args[2]}",
            State = "running",
            Labels = new Dictionary<string, string>(labels)
        });
        return Task.FromResult(id);
    }

    private Task CreateVolumeAsync(object?[] args)
    {
        var options = (VolumeCreateOptions)args[0]!;
        string name = options.EffectiveDockerVolumeName;
        CreatedVolumeNames.Add(name);
        _volumes.Add(new DockerVolume
        {
            Id = name,
            Name = name,
            Driver = options.Driver,
            Labels = new Dictionary<string, string>(options.Labels)
        });
        return Task.CompletedTask;
    }

    private Task<string> CreateNetworkAsync(object?[] args)
    {
        var options = (NetworkCreateOptions)args[0]!;
        string id = $"network-{CreatedNetworkNames.Count + 1}";
        CreatedNetworkNames.Add(options.Name);
        _networks.Add(new DockerNetworkGroup
        {
            Id = id,
            Name = options.Name,
            Driver = options.Driver,
            Labels = new Dictionary<string, string>(options.Labels)
        });
        return Task.FromResult(id);
    }
}

public class RecordingSynchronizationDialogProxy : DispatchProxy
{
    public int InfoCount { get; private set; }
    public int ErrorCount { get; private set; }
    public string LastError { get; private set; } = string.Empty;

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        if (targetMethod?.Name == nameof(IDialogService.ShowInfo))
            InfoCount++;
        else if (targetMethod?.Name == nameof(IDialogService.ShowError))
        {
            ErrorCount++;
            LastError = (string)args![0]!;
        }

        Type returnType = targetMethod?.ReturnType ?? typeof(void);
        if (returnType == typeof(void)) return null;
        if (returnType == typeof(bool)) return true;
        if (returnType == typeof(DialogChoice)) return DialogChoice.Cancel;
        if (returnType == typeof(Task)) return Task.CompletedTask;
        if (returnType.IsGenericType && returnType.GetGenericTypeDefinition() == typeof(Task<>))
        {
            Type valueType = returnType.GetGenericArguments()[0];
            object? value = valueType.IsValueType ? Activator.CreateInstance(valueType) : null;
            return typeof(Task).GetMethod(nameof(Task.FromResult))!
                .MakeGenericMethod(valueType)
                .Invoke(null, [value]);
        }

        return returnType.IsValueType ? Activator.CreateInstance(returnType) : null;
    }
}
