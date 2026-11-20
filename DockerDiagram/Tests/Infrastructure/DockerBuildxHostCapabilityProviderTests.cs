using System.Reflection;
using Docker.DotNet.Models;
using DockerDiagram.Contracts;
using DockerDiagram.Infrastructure;
using DockerDiagram.Models;

namespace DockerDiagram.Tests;

public sealed class DockerBuildxHostCapabilityProviderTests
{
    [Fact]
    public async Task GetCapabilitiesAsyncMapsContainerdClassicAndUnknownImageStores()
    {
        BuildxHostCapabilities containerd = await Provider(new SystemInfoResponse
        {
            Driver = "overlay2",
            DriverStatus = [["driver-type", "io.containerd.snapshotter.v1"]]
        }).GetCapabilitiesAsync();
        BuildxHostCapabilities classic = await Provider(new SystemInfoResponse
        {
            Driver = "overlay2",
            DriverStatus = [["driver-type", "overlay2"]]
        }).GetCapabilitiesAsync();
        BuildxHostCapabilities unknown = await Provider(new SystemInfoResponse
        {
            Driver = "overlay2",
            DriverStatus = []
        }).GetCapabilitiesAsync();

        Assert.True(containerd.SupportsMultiPlatformLocalImages);
        Assert.False(classic.SupportsMultiPlatformLocalImages);
        Assert.Null(unknown.SupportsMultiPlatformLocalImages);
        Assert.Equal("overlay2", unknown.ImageStoreDescription);
        Assert.Equal(
            "io.containerd.snapshotter.v1",
            DockerBuildxHostCapabilityProvider.FindDriverStatusValue(
                [[], ["Backing Filesystem"], ["driver-type", " io.containerd.snapshotter.v1 "]],
                "driver-type"));
    }

    [Fact]
    public async Task GetCapabilitiesAsyncHonorsPreCanceledTokenWithoutCallingDocker()
    {
        IContainerService service = CreateService(new SystemInfoResponse());
        var proxy = Assert.IsAssignableFrom<SystemInfoContainerServiceProxy>(service);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new DockerBuildxHostCapabilityProvider(service).GetCapabilitiesAsync(cancellation.Token));

        Assert.Equal(0, proxy.CallCount);
    }

    private static DockerBuildxHostCapabilityProvider Provider(SystemInfoResponse info) =>
        new(CreateService(info));

    private static IContainerService CreateService(SystemInfoResponse info)
    {
        IContainerService service = DispatchProxy.Create<IContainerService, SystemInfoContainerServiceProxy>();
        ((SystemInfoContainerServiceProxy)(object)service).Info = info;
        return service;
    }

    public class SystemInfoContainerServiceProxy : DispatchProxy
    {
        public SystemInfoResponse Info { get; set; } = new();
        public int CallCount { get; private set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == nameof(IContainerService.GetSystemInfoAsync))
            {
                CallCount++;
                return Task.FromResult(Info);
            }

            throw new NotSupportedException(targetMethod?.Name);
        }
    }
}
