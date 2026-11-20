using System.Reflection;
using System.Diagnostics.CodeAnalysis;
using DockerDiagram.Contracts;
using DockerDiagram.Infrastructure;
using DockerDiagram.Models;

namespace DockerDiagram.Tests;

public sealed class DockerServiceFactoryTests
{
    [Fact]
    [SuppressMessage(
        "Reliability",
        "CA2000:Dispose objects before losing scope",
        Justification = "이 테스트는 생성된 서비스의 소유권을 DockerServiceFactory에 넘기고 팩토리의 Dispose 동작을 검증합니다.")]
    public void FactoryDisposesEachRegisteredServiceOnceIncludingRejectedCreation()
    {
        IDockerService service = CreateFactoryOwnedService();
        var tracker = (TrackingDockerServiceProxy)(object)service;
        using (var factory = new DockerServiceFactory(_ => service))
        {
            Assert.Same(service, factory.Create(new ConnectionProfile()));
            factory.Register(service);
            factory.Register(service);
            factory.ReleaseAll();

            Assert.Equal(1, tracker.DisposeCount);
            Assert.False(factory.Release(service));
        }

        IDockerService rejectedService = CreateFactoryOwnedService();
        var rejectedTracker = (TrackingDockerServiceProxy)(object)rejectedService;
        DockerServiceFactory? rejectedFactory = null;
        try
        {
            rejectedFactory = new DockerServiceFactory(_ =>
            {
                rejectedFactory!.Dispose();
                return rejectedService;
            });

            Assert.Throws<ObjectDisposedException>(() =>
                rejectedFactory.Create(new ConnectionProfile()));
            Assert.Equal(1, rejectedTracker.DisposeCount);
        }
        finally
        {
            rejectedFactory?.Dispose();
        }
    }

    private static IDockerService CreateFactoryOwnedService() =>
        DispatchProxy.Create<IDockerService, TrackingDockerServiceProxy>();
}

public class TrackingDockerServiceProxy : DispatchProxy
{
    public int DisposeCount { get; private set; }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        if (targetMethod?.Name == nameof(IDisposable.Dispose))
        {
            DisposeCount++;
            return null;
        }

        throw new NotSupportedException($"Unexpected Docker service call: {targetMethod?.Name}");
    }
}
