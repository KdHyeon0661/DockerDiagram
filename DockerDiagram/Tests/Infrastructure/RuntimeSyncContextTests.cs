using DockerDiagram.Contracts;
using DockerDiagram.Infrastructure;
using DockerDiagram.Models;
using DockerDiagram.ViewModels;
using System.Reflection;

namespace DockerDiagram.Tests;

public sealed class RuntimeSyncContextTests
{
    [Fact]
    public async Task RuntimeInventoryRefreshesIndependentlyFromSheetSynchronization()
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
        await main.SetDockerRuntimeAvailabilityAsync(
            available: true,
            refreshRuntimeResources: false);

        // Docker 온라인 전환 시 비동기화 시트도 읽기 전용 런타임 인벤토리를 표시합니다.
        Assert.Equal(1, first.ContainerQueryCount);
        Assert.Contains(main.Explorer.ExistingContainers, container => container.Id == "old-id");

        await main.RefreshRuntimeResourcesAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, first.ContainerQueryCount);

        second.Containers = new List<DockerContainer>
        {
            new() { Id = "new-id", Name = "new-service", State = "running" }
        };
        main.SheetManager.AddWorkspace(
            CreateContextProfile("second"),
            secondService,
            activate: true);

        // 연결/시트 전환 시에도 현재 연결의 인벤토리를 자동으로 다시 읽습니다.
        await WaitUntilAsync(
            () => second.ContainerQueryCount >= 1 &&
                  main.Explorer.ExistingContainers.Any(container => container.Id == "new-id"),
            TimeSpan.FromSeconds(5));

        Assert.Contains(main.Explorer.ExistingContainers, container => container.Id == "new-id");
        Assert.DoesNotContain(main.Explorer.ExistingContainers, container => container.Id == "old-id");
    }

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
    public List<DockerContainer> Containers { get; set; } = new();
    public int ContainerQueryCount { get; private set; }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        switch (targetMethod?.Name)
        {
            case nameof(ISystemService.PingAsync):
                return Task.FromResult(true);
            case nameof(IContainerService.GetContainersAsync):
                ContainerQueryCount++;
                return Task.FromResult(Containers.ToList());
            case nameof(IVolumeService.GetVolumesAsync):
                return Task.FromResult(new List<DockerVolume>());
            case nameof(INetworkService.GetNetworksAsync):
                return Task.FromResult(new List<DockerNetworkGroup>());
            case nameof(IImageService.GetImagesAsync):
                return Task.FromResult(new List<DockerImage>());
            case nameof(ISystemService.MonitorDockerEventsAsync):
                return Task.Delay(Timeout.Infinite, (CancellationToken)args![1]!);
            case nameof(IDisposable.Dispose):
                return null;
            default:
                throw new NotSupportedException($"Unexpected Docker service call: {targetMethod?.Name}");
        }
    }
}
