using DockerDiagram.ApplicationServices;
using DockerDiagram.Contracts;
using DockerDiagram.Diagram;
using DockerDiagram.Infrastructure;
using DockerDiagram.Models;
using DockerDiagram.ViewModels;
using System.Reflection;
using System.Windows;

namespace DockerDiagram.Tests;

public sealed class RuntimeSyncContextTests
{
    [Fact]
    public void StableTopologySkipsReconciliationUntilRuntimeRelationshipsOrSheetContentsChange()
    {
        using IDockerService service = DispatchProxy.Create<IDockerService, ControlledSyncDockerServiceProxy>();
        IDialogService dialog = DispatchProxy.Create<IDialogService, LenientDialogServiceProxy>();
        using var sheet = new SheetViewModel("topology", CreateContextProfile("topology"), service, dialog);
        var volume = new DockerVolume { Id = "data", Name = "data" };
        sheet.PlaceNodeAt(Container("app"), 100, 100);
        sheet.PlaceNodeAt(volume, 300, 100);

        var serviceTopology = new DockerSheetTopologyService();
        var first = new DockerRuntimeInventory { Containers = [Container("app", "data")], Volumes = [volume], Networks = [] };
        bool Reconcile(DockerRuntimeInventory observed, DockerRuntimeInventory retained) =>
            serviceTopology.Reconcile([sheet], DockerSheetTopologyService.Capture([sheet]), observed, retained);

        Assert.True(Reconcile(first, first));
        Assert.Single(sheet.Connectors);

        DockerContainer stopped = Container("app", "data");
        stopped.State = "exited";
        var statusOnly = first with { Containers = [stopped] };
        Assert.False(Reconcile(statusOnly, statusOnly));

        sheet.Connectors.Clear();
        Assert.True(Reconcile(statusOnly, statusOnly));
        Assert.Single(sheet.Connectors);

        var partial = statusOnly with { Volumes = null };
        Assert.True(Reconcile(partial, statusOnly));
        Assert.Single(sheet.Connectors);
        Assert.True(Reconcile(statusOnly, statusOnly));
        Assert.False(Reconcile(statusOnly, statusOnly));

        var detached = statusOnly with { Containers = [Container("app")] };
        Assert.True(Reconcile(detached, detached));
        Assert.Empty(sheet.Connectors);
        Assert.False(Reconcile(detached, detached));

        var duringRead = DockerSheetTopologyService.Capture([sheet]);
        sheet.Nodes.Remove(sheet.Nodes.Single(node => node.Type == NodeType.Container));
        NodeViewModel restoredOnTheSheet = sheet.PlaceNodeAt(Container("app"), 100, 100);
        var deleted = detached with { Containers = [] };
        Assert.True(serviceTopology.Reconcile([sheet], duringRead, deleted, deleted));
        Assert.Contains(restoredOnTheSheet, sheet.Nodes);
        Assert.True(Reconcile(deleted, deleted));
        Assert.DoesNotContain(restoredOnTheSheet, sheet.Nodes);
    }

    [Fact]
    public async Task RuntimeInventorySkipsUnsynchronizedSheetAndRefreshesSynchronizedWorkspace()
    {
        using IDockerService defaultService = DispatchProxy.Create<IDockerService, ControlledSyncDockerServiceProxy>();
        using IDockerService firstService = DispatchProxy.Create<IDockerService, ControlledSyncDockerServiceProxy>();
        using IDockerService secondService = DispatchProxy.Create<IDockerService, ControlledSyncDockerServiceProxy>();
        var first = (ControlledSyncDockerServiceProxy)(object)firstService;
        var second = (ControlledSyncDockerServiceProxy)(object)secondService;
        IDialogService dialogService = DispatchProxy.Create<IDialogService, LenientDialogServiceProxy>();
        using var factory = new DockerServiceFactory(_ =>
            DispatchProxy.Create<IDockerService, ControlledSyncDockerServiceProxy>());
        using var main = new MainViewModel(defaultService, dialogService, factory);

        main.SheetManager.AddWorkspace(
            CreateContextProfile("first"),
            firstService,
            activate: true);
        SheetViewModel firstSheet = Assert.IsType<SheetViewModel>(main.ActiveSheet);
        Assert.True(firstSheet.IsSyncEnabled);

        await main.SheetManager.ToggleSheetSynchronizationAsync(firstSheet);
        Assert.False(firstSheet.IsSyncEnabled);
        Assert.True(firstSheet.IsDiagramInteractionLocked);

        first.Containers = new List<DockerContainer>
        {
            new() { Id = "old-id", Name = "old-service", State = "running" }
        };
        second.Containers = [Container("new-id"), Container("sidebar-id")];
        ConnectionWorkspaceViewModel secondWorkspace = main.SheetManager.AddWorkspace(
            CreateContextProfile("second"), secondService, activate: false);
        SheetViewModel secondSheet = Assert.Single(secondWorkspace.Sheets);
        secondSheet.Nodes.Add(new NodeViewModel(secondService, secondService, dialogService)
        {
            Type = NodeType.Container,
            ContainerId = "new-id",
            Name = "new-service"
        });

        await main.SetDockerRuntimeAvailabilityAsync(
            available: true,
            refreshRuntimeResources: false);

        await WaitUntilAsync(
            () => Assert.Single(secondSheet.Nodes).IsDockerConnected,
            TimeSpan.FromSeconds(5));
        await second.EventMonitorStarted.WaitAsync(TimeSpan.FromSeconds(5));
        await main.RefreshRuntimeResourcesAsync().WaitAsync(TimeSpan.FromSeconds(5));
        await main.SetDockerRuntimeAvailabilityAsync(available: true, sheet: secondSheet);
        Assert.Same(firstSheet, main.ActiveSheet);
        Assert.True(second.ContainerQueryCount > 0);
        Assert.Equal(0, first.InventoryQueryCount);
        Assert.False(first.EventMonitorStarted.IsCompleted);
        Assert.Empty(main.Explorer.ExistingContainers);

        main.SheetManager.ActiveWorkspace = secondWorkspace;
        Assert.Equal(new[] { "sidebar-id" }, main.Explorer.ExistingContainers.Select(container => container.Id));
        Assert.DoesNotContain(main.Explorer.ExistingContainers, container => container.Id == "old-id");

        await main.SetDockerRuntimeAvailabilityAsync(available: false, sheet: firstSheet);
        second.Containers = [Container("still-refreshing")];
        await main.RefreshRuntimeResourcesAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(new[] { "still-refreshing" }, main.Explorer.ExistingContainers.Select(container => container.Id));
        Assert.Empty(secondSheet.Nodes);
    }

    [Fact]
    public async Task PartialEngineRefreshRetainsFailedSectionsAndAppliesSuccessfulSections()
    {
        using IDockerService service = DispatchProxy.Create<IDockerService, ControlledSyncDockerServiceProxy>();
        var docker = (ControlledSyncDockerServiceProxy)(object)service;
        IDialogService dialog = DispatchProxy.Create<IDialogService, LenientDialogServiceProxy>();
        using var factory = new DockerServiceFactory(_ => service);
        using var main = new MainViewModel(service, dialog, factory);
        ConnectionWorkspaceViewModel workspace = main.SheetManager.AddWorkspace(
            CreateContextProfile("partial"), service);
        SheetViewModel sheet = Assert.Single(workspace.Sheets);
        var existingVolume = new DockerVolume { Id = "kept-volume", Name = "kept-volume" };
        docker.Volumes = [existingVolume, new() { Id = "visible-volume", Name = "visible-volume" }];
        await main.CreateNodeAtAsync(existingVolume, 0, 0, sheet);
        NodeViewModel volume = Assert.Single(sheet.Nodes);
        volume.SetDockerConnection(false);
        docker.Images = [new() { Id = "kept-image" }];
        docker.Containers = [Container("old-container")];

        await main.SetDockerRuntimeAvailabilityAsync(available: true);
        Assert.True(volume.IsDockerConnected);
        Assert.Single(main.Explorer.LocalImages);

        docker.FailVolumes = true;
        docker.FailImages = true;
        docker.Containers = [Container("new-container")];
        docker.Networks = [new() { Id = "new-network", Name = "new-network" }];
        await main.RefreshRuntimeResourcesAsync();

        Assert.Equal("new-container", Assert.Single(main.Explorer.ExistingContainers).Id);
        Assert.Equal("new-network", Assert.Single(main.Explorer.ExistingNetworks).Id);
        Assert.Equal("visible-volume", Assert.Single(main.Explorer.ExistingVolumes).Name);
        Assert.Equal("kept-image", Assert.Single(main.Explorer.LocalImages).Id);
        Assert.True(volume.IsDockerConnected);
        Assert.False(sheet.IsRuntimeUnavailable);
        Assert.Equal(RuntimeConnectionState.Connected, workspace.ConnectionState);
        Assert.Equal("Partial sync: Volumes, Images", main.Explorer.LastSyncTime);

        docker.FailVolumes = false;
        docker.FailImages = false;
        docker.Volumes = [];
        docker.Images = [];
        await main.RefreshRuntimeResourcesAsync();

        Assert.Empty(main.Explorer.ExistingVolumes);
        Assert.Empty(main.Explorer.LocalImages);
        Assert.DoesNotContain(volume, sheet.Nodes);
    }

    [Fact]
    public async Task RuntimeReconciliationRequiresObservedIdentityBeforeReplacingOrRemovingResources()
    {
        {
            using IDockerService service = DispatchProxy.Create<IDockerService, ControlledSyncDockerServiceProxy>();
            var docker = (ControlledSyncDockerServiceProxy)(object)service;
            IDialogService dialog = DispatchProxy.Create<IDialogService, LenientDialogServiceProxy>();
            using var factory = new DockerServiceFactory(_ => service);
            using var main = new MainViewModel(service, dialog, factory);
            SheetViewModel sheet = Assert.Single(main.SheetManager.AddWorkspace(CreateContextProfile("replacement-ids"), service).Sheets);
            var oldNetwork = new DockerNetworkGroup { Id = "old-net", Name = "backend" };
            var newNetwork = new DockerNetworkGroup { Id = "new-net", Name = oldNetwork.Name };
            DockerContainer ComposeContainer(string id, DockerNetworkGroup network)
            {
                var container = Container(id);
                container.Name = "project-api-1";
                container.ComposeProjectName = "project";
                container.ComposeServiceName = "api";
                container.ComposeContainerNumber = 1;
                container.ProjectSource = "Compose";
                container.ObservedNetworks = [new(network.Id, network.Name)];
                return container;
            }

            DockerContainer oldContainer = ComposeContainer("old-container", oldNetwork);
            NodeViewModel node = sheet.PlaceNodeAt(oldContainer, 250, 250);
            GroupViewModel group = sheet.PlaceObservedDockerNetwork(oldNetwork, new Rect(200, 200, 300, 200));
            group.ContainedNodes.Add(node);
            docker.Containers = [oldContainer];
            docker.Networks = [oldNetwork];
            await main.SetDockerRuntimeAvailabilityAsync(available: true);

            docker.Containers = [ComposeContainer("new-container", newNetwork)];
            docker.Networks = [newNetwork];
            await main.RefreshRuntimeResourcesAsync();

            Assert.Equal("old-container", node.ContainerId);
            Assert.Equal("old-net", group.DockerNetworkId);
            Assert.Empty(sheet.Nodes);
            Assert.Empty(sheet.Groups);
            Assert.Equal("new-net", Assert.Single(main.Explorer.ExistingNetworks).Id);
            Assert.Equal("new-container", Assert.Single(Assert.Single(main.Explorer.ComposeProjects).Containers).Id);
        }

        {
            using IDockerService service = DispatchProxy.Create<IDockerService, ControlledSyncDockerServiceProxy>();
            var docker = (ControlledSyncDockerServiceProxy)(object)service;
            IDialogService dialog = DispatchProxy.Create<IDialogService, LenientDialogServiceProxy>();
            using var factory = new DockerServiceFactory(_ => service);
            using var main = new MainViewModel(service, dialog, factory);
            SheetViewModel sheet = Assert.Single(main.SheetManager.AddWorkspace(CreateContextProfile("restored"), service).Sheets);
            var savedVolume = new DockerVolume { Id = "saved-data", Name = "saved-data" };
            var savedNetwork = new DockerNetworkGroup { Id = "saved-net", Name = "saved-net" };
            DockerContainer savedContainer = Container("saved-app", savedVolume.Name);
            savedContainer.ObservedNetworks = [new(savedNetwork.Id, savedNetwork.Name)];

            NodeViewModel container = sheet.PlaceNodeAt(savedContainer, 250, 250);
            NodeViewModel volume = sheet.PlaceNodeAt(savedVolume, 600, 250);
            GroupViewModel group = sheet.PlaceObservedDockerNetwork(savedNetwork, new Rect(200, 200, 300, 200));
            group.ContainedNodes.Add(container);
            sheet.SynchronizeContainerMounts(container, savedContainer.ObservedMounts, existingStorageOnly: true);
            ConnectorViewModel mount = Assert.Single(sheet.Connectors);

            await main.SetDockerRuntimeAvailabilityAsync(available: true);
            await main.RefreshRuntimeResourcesAsync();
            Assert.Contains(container, sheet.Nodes);
            Assert.Contains(volume, sheet.Nodes);
            Assert.Same(group, Assert.Single(sheet.Groups));
            Assert.Same(container, Assert.Single(group.ContainedNodes));
            Assert.Same(mount, Assert.Single(sheet.Connectors));
            Assert.False(container.IsDockerConnected);
            Assert.False(volume.IsDockerConnected);
            Assert.False(group.IsDockerConnected);

            docker.Containers = [savedContainer];
            docker.Volumes = [savedVolume];
            docker.Networks = [savedNetwork];
            await main.RefreshRuntimeResourcesAsync();
            Assert.True(container.IsDockerConnected);
            Assert.True(volume.IsDockerConnected);
            Assert.True(group.IsDockerConnected);

            docker.Containers = [];
            docker.Volumes = [];
            docker.Networks = [];
            docker.FailVolumes = true;
            using (sheet.BeginRuntimeMutation())
            {
                await main.RefreshRuntimeResourcesAsync();
                Assert.Equal(2, sheet.Nodes.Count);
                Assert.Same(group, Assert.Single(sheet.Groups));
            }

            await main.RefreshRuntimeResourcesAsync();
            Assert.Same(volume, Assert.Single(sheet.Nodes));
            Assert.Empty(sheet.Groups);
            Assert.Empty(sheet.Connectors);

            docker.FailVolumes = false;
            await main.RefreshRuntimeResourcesAsync();
            Assert.Empty(sheet.Nodes);
        }
    }

    [Fact]
    public async Task RuntimeMountsUseTheExactVolumeNameDespiteAnIdenticalDisplayName()
    {
        using IDockerService service = DispatchProxy.Create<IDockerService, ControlledSyncDockerServiceProxy>();
        var docker = (ControlledSyncDockerServiceProxy)(object)service;
        IDialogService dialog = DispatchProxy.Create<IDialogService, LenientDialogServiceProxy>();
        using var factory = new DockerServiceFactory(_ => service);
        using var main = new MainViewModel(service, dialog, factory);
        SheetViewModel sheet = Assert.Single(main.SheetManager.AddWorkspace(CreateContextProfile("exact-volumes"), service).Sheets);
        var lower = new DockerVolume { Id = "cache", Name = "cache" };
        var upper = new DockerVolume { Id = "Cache", Name = "Cache" };
        NodeViewModel lowerNode = sheet.PlaceNodeAt(lower, 500, 250);
        lowerNode.Name = upper.Name;
        NodeViewModel upperNode = sheet.PlaceNodeAt(upper, 500, 360);
        sheet.PlaceNodeAt(Container("app"), 220, 250);
        docker.Containers = [Container("app", upper.Name)];
        docker.Volumes = [lower, upper];
        await main.SetDockerRuntimeAvailabilityAsync(available: true);

        Assert.Same(upperNode, Assert.Single(sheet.Connectors).Target);
        Assert.Empty(main.Explorer.ExistingVolumes);

        docker.Containers = [Container("app", lower.Name)];
        docker.Volumes = [lower];
        await main.RefreshRuntimeResourcesAsync();
        Assert.DoesNotContain(upperNode, sheet.Nodes);
        Assert.Same(lowerNode, Assert.Single(sheet.Connectors).Target);
    }

    [Fact]
    public async Task RuntimeReconciliationPlacesMountsOnTheirInactiveSheetAndClosesDeletedRow()
    {
        using IDockerService service = DispatchProxy.Create<IDockerService, ControlledSyncDockerServiceProxy>();
        var docker = (ControlledSyncDockerServiceProxy)(object)service;
        IDialogService dialog = DispatchProxy.Create<IDialogService, LenientDialogServiceProxy>();
        using var factory = new DockerServiceFactory(_ => service);
        using var main = new MainViewModel(service, dialog, factory);
        ConnectionWorkspaceViewModel workspace = main.SheetManager.AddWorkspace(CreateContextProfile("mounts"), service);
        SheetViewModel target = Assert.Single(workspace.Sheets);
        var first = new DockerVolume { Name = "first", Id = "first" };
        var bottom = new DockerVolume { Name = "bottom", Id = "bottom" };
        var newVolume = new DockerVolume { Name = "new-volume", Id = "new-volume" };
        var unrelated = new DockerVolume { Name = "unrelated", Id = "unrelated" };
        target.PlaceNodeAt(Container("app"), 500, 200);
        target.PlaceNodeAt(first, 250, 200);
        NodeViewModel bottomNode = target.PlaceNodeAt(bottom, 150, 640);
        main.SheetManager.AddSheet();
        Assert.NotSame(target, main.ActiveSheet);

        docker.Volumes = [first, bottom, unrelated];
        docker.Containers = [Container("app", "first", "bottom")];
        await main.SetDockerRuntimeAvailabilityAsync(available: true);
        Assert.Equal(2, target.Connectors.Count);

        docker.Volumes = [first, bottom, newVolume, unrelated];
        docker.Containers = [Container("app", "first", "bottom", "new-volume"), Container("worker", "first")];
        await main.RefreshRuntimeResourcesAsync();

        NodeViewModel volume = Assert.Single(target.Nodes, node => node.Name == "new-volume");
        Assert.Equal(bottomNode.X, volume.X);
        Assert.Equal(bottomNode.Y + bottomNode.Height + DockerTopologyLayout.Gap, volume.Y);
        NodeViewModel worker = Assert.Single(target.Nodes, node => node.Name == "worker");
        NodeViewModel app = Assert.Single(target.Nodes, node => node.Name == "app");
        Assert.Equal(app.X, worker.X);
        Assert.Equal(app.Y + app.Height + DockerTopologyLayout.Gap, worker.Y);
        Assert.Equal(4, target.Connectors.Count);
        Assert.Empty(main.ActiveSheet!.Nodes);
        Assert.Empty(main.Explorer.ExistingContainers);
        Assert.Equal("unrelated", Assert.Single(main.Explorer.ExistingVolumes).Name);

        double row = bottomNode.Y;
        docker.Volumes = [first, newVolume, unrelated];
        docker.Containers = [Container("app", "first", "new-volume"), Container("worker", "first")];
        await main.RefreshRuntimeResourcesAsync();
        Assert.DoesNotContain(bottomNode, target.Nodes);
        Assert.Equal(row, volume.Y);
        Assert.Equal(3, target.Connectors.Count);
        await main.RefreshRuntimeResourcesAsync();
        Assert.Equal(row, volume.Y);
        Assert.Equal(3, target.Connectors.Count);
    }

    [Fact]
    public async Task RuntimeReconciliationPlacesNetworkMembersAndMakesRoomWhenNeeded()
    {
        {
            using IDockerService service = DispatchProxy.Create<IDockerService, ControlledSyncDockerServiceProxy>();
            var docker = (ControlledSyncDockerServiceProxy)(object)service;
            IDialogService dialog = DispatchProxy.Create<IDialogService, LenientDialogServiceProxy>();
            using var factory = new DockerServiceFactory(_ => service);
            using var main = new MainViewModel(service, dialog, factory);
            SheetViewModel sheet = Assert.Single(main.SheetManager.AddWorkspace(CreateContextProfile("networks"), service).Sheets);
            var left = new DockerNetworkGroup { Id = "n-left", Name = "left" };
            var right = new DockerNetworkGroup { Id = "n-right", Name = "right" };
            GroupViewModel a = sheet.PlaceObservedDockerNetwork(left, new Rect(200, 200, 500, 300));
            GroupViewModel b = sheet.PlaceObservedDockerNetwork(right, new Rect(420, 200, 500, 300));

            DockerContainer Join(params DockerNetworkGroup[] networks)
            {
                DockerContainer container = Container("shared");
                container.ObservedNetworks = networks.Select(network =>
                    new DockerNetworkAttachment(network.Id, network.Name)).ToArray();
                return container;
            }

            docker.Networks = [left, right];
            docker.Containers = [Join(left, right)];
            await main.SetDockerRuntimeAvailabilityAsync(available: true);
            NodeViewModel node = Assert.Single(sheet.Nodes);
            Assert.Contains(node, a.ContainedNodes);
            Assert.Contains(node, b.ContainedNodes);
            Assert.True(DockerTopologyLayout.Bounds(a).Contains(DockerTopologyLayout.Bounds(node)));
            Assert.True(DockerTopologyLayout.Bounds(b).Contains(DockerTopologyLayout.Bounds(node)));
            Assert.Empty(main.Explorer.ExistingContainers);
            Assert.Empty(main.Explorer.ExistingNetworks);

            docker.Containers = [Join(right)];
            await main.RefreshRuntimeResourcesAsync();
            Assert.Empty(a.ContainedNodes);
            Assert.Same(node, Assert.Single(b.ContainedNodes));
            Assert.True(node.X >= a.X + a.Width);
            Assert.True(DockerTopologyLayout.Bounds(b).Contains(DockerTopologyLayout.Bounds(node)));

            docker.Networks = [left];
            docker.Containers = [Join()];
            await main.RefreshRuntimeResourcesAsync();
            Assert.Same(a, Assert.Single(sheet.Groups));
            Assert.Same(node, Assert.Single(sheet.Nodes));
            Assert.Empty(a.ContainedNodes);
            Assert.False(Rect.Intersect(DockerTopologyLayout.Bounds(a), DockerTopologyLayout.Bounds(node)).Width > 0);
        }

        {
            using IDockerService service = DispatchProxy.Create<IDockerService, ControlledSyncDockerServiceProxy>();
            var docker = (ControlledSyncDockerServiceProxy)(object)service;
            IDialogService dialog = DispatchProxy.Create<IDialogService, LenientDialogServiceProxy>();
            using var factory = new DockerServiceFactory(_ => service);
            using var main = new MainViewModel(service, dialog, factory);
            SheetViewModel sheet = Assert.Single(main.SheetManager.AddWorkspace(CreateContextProfile("expansion"), service).Sheets);
            var runtimeNetwork = new DockerNetworkGroup { Id = "network", Name = "network" };
            var original = new Rect(400, 500, 300, 200);
            GroupViewModel network = sheet.PlaceObservedDockerNetwork(runtimeNetwork, original);
            NodeViewModel member = sheet.PlaceNodeAt(Container("resident"), 450, 550);
            network.ContainedNodes.Add(member);
            NodeViewModel neighbor = sheet.PlaceNodeAt(Container("neighbor"), 430, 700);
            DockerContainer resident = Container("resident");
            resident.ObservedNetworks = [new("network", "network")];
            docker.Containers = [resident, Container("neighbor")];
            docker.Networks = [runtimeNetwork];
            await main.SetDockerRuntimeAvailabilityAsync(available: true);

            DockerContainer incoming = Container("incoming");
            incoming.ObservedNetworks = [new("network", "network")];
            docker.Containers = [resident, Container("neighbor"), incoming];
            await main.RefreshRuntimeResourcesAsync();

            NodeViewModel placed = Assert.Single(network.ContainedNodes, node => node.Name == "incoming");
            Rect expanded = DockerTopologyLayout.Bounds(network);
            Assert.True(expanded.Bottom > original.Bottom);
            Assert.True(expanded.Contains(DockerTopologyLayout.Bounds(placed)));
            Assert.Equal(original.Bottom + (expanded.Bottom - original.Bottom), neighbor.Y);
            Assert.Equal((450d, 550d), (member.X, member.Y));
        }
    }

    [Fact]
    public async Task RuntimeReconciliationLeavesCrossSheetResourcesInThePaletteUntilPlacementIsUnambiguous()
    {
        using IDockerService service = DispatchProxy.Create<IDockerService, ControlledSyncDockerServiceProxy>();
        var docker = (ControlledSyncDockerServiceProxy)(object)service;
        IDialogService dialog = DispatchProxy.Create<IDialogService, LenientDialogServiceProxy>();
        using var factory = new DockerServiceFactory(_ => service);
        using var main = new MainViewModel(service, dialog, factory);
        SheetViewModel first = Assert.Single(main.SheetManager.AddWorkspace(CreateContextProfile("separate"), service).Sheets);
        var firstVolume = new DockerVolume { Name = "first", Id = "first" };
        var secondVolume = new DockerVolume { Name = "second", Id = "second" };
        first.PlaceNodeAt(firstVolume, 100, 250);
        main.SheetManager.AddSheet();
        SheetViewModel second = Assert.IsType<SheetViewModel>(main.ActiveSheet);
        second.PlaceNodeAt(secondVolume, 600, 250);
        docker.Volumes = [firstVolume, secondVolume];
        docker.Containers = [Container("shared", "first", "second")];

        await main.SetDockerRuntimeAvailabilityAsync(available: true);
        Assert.Equal("shared", Assert.Single(main.Explorer.ExistingContainers).Id);
        Assert.Single(first.Nodes);
        Assert.Single(second.Nodes);
        Assert.Empty(main.Explorer.ExistingVolumes);

        docker.Containers = [Container("shared", "first")];
        await main.RefreshRuntimeResourcesAsync();
        Assert.Empty(main.Explorer.ExistingContainers);
        Assert.Equal(2, first.Nodes.Count);
        Assert.Single(first.Connectors);
        Assert.Single(second.Nodes);
        Assert.Empty(second.Connectors);
    }

    [Fact]
    public void NetworkExpansionUsesTheStripsAndTheirSharedCornerOnce()
    {
        var original = new Rect(400, 500, 500, 300);
        var aboveOnly = new Rect(400, 460, 500, 340);
        var leftAndAbove = new Rect(370, 460, 530, 340);
        var straddlesRay = new Rect(360, 300, 100, 80);
        var betweenRays = new Rect(500, 300, 100, 80);
        var outsideRays = new Rect(960, 300, 100, 80);
        var leftOfEdge = new Rect(300, 550, 50, 80);
        var corner = new Rect(300, 350, 50, 80);

        Assert.Equal(new Vector(0, -40), DockerTopologyLayout.ExpansionOffset(original, aboveOnly, straddlesRay));
        Assert.Equal(new Vector(0, -40), DockerTopologyLayout.ExpansionOffset(original, aboveOnly, betweenRays));
        Assert.Equal(new Vector(), DockerTopologyLayout.ExpansionOffset(original, aboveOnly, outsideRays));
        Assert.Equal(new Vector(-30, 0), DockerTopologyLayout.ExpansionOffset(original, leftAndAbove, leftOfEdge));
        Assert.Equal(new Vector(0, -40), DockerTopologyLayout.ExpansionOffset(original, leftAndAbove, betweenRays));
        Assert.Equal(new Vector(-30, -40), DockerTopologyLayout.ExpansionOffset(original, leftAndAbove, corner));
        Assert.Equal(new Vector(), DockerTopologyLayout.ExpansionOffset(original, leftAndAbove, outsideRays));
    }

    private static DockerContainer Container(string name, params string[] volumes) => new()
    {
        Id = name, Name = name, State = "running", ObservedNetworks = [],
        ObservedMounts = volumes.Select(volume => new ContainerMountSpec
        {
            Kind = MountKind.Volume, Source = volume, Target = $"/mnt/{volume}"
        }).ToArray()
    };

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        DateTime deadline = DateTime.UtcNow + timeout;
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline)
                throw new TimeoutException("Runtime inventory was not refreshed before the timeout.");
            await Task.Delay(20);
        }
    }

    private static ConnectionProfile CreateContextProfile(string name) => new()
    {
        Name = name,
        Type = EndpointType.DockerContext,
        DockerEndpoint = $"npipe://{name}",
        RuntimeKind = RuntimeKind.DockerEngine
    };
}

public class ControlledSyncDockerServiceProxy : DispatchProxy
{
    private readonly TaskCompletionSource _eventMonitorStarted = new(
        TaskCreationOptions.RunContinuationsAsynchronously);

    public Task EventMonitorStarted => _eventMonitorStarted.Task;

    public List<DockerContainer> Containers { get; set; } = new();
    public List<DockerVolume> Volumes { get; set; } = [];
    public List<DockerImage> Images { get; set; } = [];
    public List<DockerNetworkGroup> Networks { get; set; } = [];
    public bool FailVolumes { get; set; }
    public bool FailImages { get; set; }
    public int ContainerQueryCount { get; private set; }
    public int InventoryQueryCount { get; private set; }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        switch (targetMethod?.Name)
        {
            case nameof(ISystemService.PingAsync):
                return Task.FromResult(true);
            case nameof(IContainerService.GetContainersAsync):
                ContainerQueryCount++;
                InventoryQueryCount++;
                return Task.FromResult(Containers.ToList());
            case nameof(IVolumeService.GetVolumesAsync):
                InventoryQueryCount++;
                return FailVolumes
                    ? Task.FromException<List<DockerVolume>>(new InvalidOperationException("Volume listing failed."))
                    : Task.FromResult(Volumes.ToList());
            case nameof(INetworkService.GetNetworksAsync):
                InventoryQueryCount++;
                return Task.FromResult(Networks.ToList());
            case nameof(IImageService.GetImagesAsync):
                InventoryQueryCount++;
                return FailImages
                    ? Task.FromException<List<DockerImage>>(new InvalidOperationException("Image listing failed."))
                    : Task.FromResult(Images.ToList());
            case nameof(ISystemService.MonitorDockerEventsAsync):
                _eventMonitorStarted.TrySetResult();
                return Task.Delay(Timeout.Infinite, (CancellationToken)args![1]!);
            case nameof(IDisposable.Dispose):
                return null;
            default:
                throw new NotSupportedException($"Unexpected Docker service call: {targetMethod?.Name}");
        }
    }
}
