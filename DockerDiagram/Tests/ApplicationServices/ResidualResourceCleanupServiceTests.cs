using System.Reflection;
using Docker.DotNet.Models;
using DockerDiagram.ApplicationServices;
using DockerDiagram.Contracts;
using DockerDiagram.Infrastructure;
using DockerDiagram.Models;

namespace DockerDiagram.Tests;

public sealed class ResidualResourceCleanupServiceTests
{
    [Fact]
    public async Task RetryVolumeWithMatchingOwnershipRemovesVolume()
    {
        ConnectionProfile profile = LocalProfile("profile-a");
        using IDockerService dockerService =
            DispatchProxy.Create<IDockerService, ResidualCleanupDockerServiceProxy>();
        var docker = (ResidualCleanupDockerServiceProxy)(object)dockerService;
        docker.VolumeLabels[ResidualCleanupOwnership.OperationLabelKey] = "operation-a";
        using var service = new ResidualResourceCleanupService();
        ResidualCleanupOperation operation = service.Register(CreateVolumeOperation(
            profile,
            "operation-a",
            ResidualCleanupState.Failed));

        ResidualCleanupAttemptResult result = await service.RetryAsync(
            operation.OperationId,
            targetIds: null,
            profile,
            dockerService);

        Assert.True(result.AllResolved);
        Assert.Equal("cache-volume", docker.RemovedVolume);
        Assert.Equal(ResidualCleanupState.Removed, operation.Targets.Single().State);
    }

    [Fact]
    public async Task RetryVolumeWithDifferentOwnershipBlocksDeletion()
    {
        ConnectionProfile profile = LocalProfile("profile-a");
        using IDockerService dockerService =
            DispatchProxy.Create<IDockerService, ResidualCleanupDockerServiceProxy>();
        var docker = (ResidualCleanupDockerServiceProxy)(object)dockerService;
        docker.VolumeLabels[ResidualCleanupOwnership.OperationLabelKey] = "newer-operation";
        using var service = new ResidualResourceCleanupService();
        ResidualCleanupOperation operation = service.Register(CreateVolumeOperation(
            profile,
            "older-operation",
            ResidualCleanupState.Failed));

        ResidualCleanupAttemptResult result = await service.RetryAsync(
            operation.OperationId,
            targetIds: null,
            profile,
            dockerService);

        Assert.Equal(1, result.BlockedCount);
        Assert.Null(docker.RemovedVolume);
        Assert.Contains("소유권 라벨", operation.Targets.Single().LastError, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RetryNetworkRecoveryUsesOriginalEndpointOptions()
    {
        ConnectionProfile profile = LocalProfile("profile-a");
        using IDockerService dockerService =
            DispatchProxy.Create<IDockerService, ResidualCleanupDockerServiceProxy>();
        var docker = (ResidualCleanupDockerServiceProxy)(object)dockerService;
        using var service = new ResidualResourceCleanupService();
        var expectedOptions = new ContainerNetworkOptions
        {
            StaticIPv4 = "172.20.0.12",
            Aliases = ["api"],
            DriverOptions = new Dictionary<string, string> { ["com.example.mode"] = "fast" }
        };
        ResidualCleanupOperation operation = service.Register(new ResidualCleanupOperation
        {
            Origin = ResidualCleanupOrigin.NetworkOptionUpdate,
            ConnectionProfileId = profile.ProfileId,
            ConnectionIdentity = ResidualCleanupConnectionIdentity.Create(profile),
            ConnectionName = profile.Name,
            ConnectionType = profile.Type,
            Targets =
            [
                new ResidualCleanupTarget
                {
                    ResourceKind = ResidualCleanupResourceKind.Network,
                    Action = ResidualCleanupAction.RestoreNetworkConnection,
                    ResourceId = "network-id",
                    ResourceName = "backend",
                    RelatedResourceId = "container-id",
                    CreatedByOperation = false,
                    NetworkConnectionOptions = expectedOptions,
                    State = ResidualCleanupState.Failed
                }
            ]
        });

        ResidualCleanupAttemptResult result = await service.RetryAsync(
            operation.OperationId,
            targetIds: null,
            profile,
            dockerService);

        Assert.True(result.AllResolved);
        Assert.Equal("network-id", docker.ConnectedNetworkId);
        Assert.Equal("container-id", docker.ConnectedContainerId);
        Assert.NotNull(docker.ConnectedOptions);
        Assert.Equal("172.20.0.12", docker.ConnectedOptions!.StaticIPv4);
        Assert.Equal(["api"], docker.ConnectedOptions.Aliases);
        Assert.Equal("fast", docker.ConnectedOptions.DriverOptions["com.example.mode"]);
    }

    [Fact]
    public void RegisterDeduplicatesTargetAcrossLocalProfileIds()
    {
        ConnectionProfile firstProfile = LocalProfile("profile-a");
        ConnectionProfile secondProfile = LocalProfile("profile-b");
        using var service = new ResidualResourceCleanupService();

        service.Register(CreateContainerOperation(firstProfile, "first-operation"));
        ResidualCleanupOperation latest = service.Register(
            CreateContainerOperation(secondProfile, "second-operation"));

        ResidualCleanupOperation remaining = Assert.Single(service.GetOperations());
        Assert.Same(latest, remaining);
        Assert.Equal("second-operation", remaining.OperationId);
        Assert.Single(remaining.Targets);
    }

    [Fact]
    public void ConnectionIdentityMatchesLocalEngineAcrossProfileIds()
    {
        ConnectionProfile first = LocalProfile("profile-a");
        ConnectionProfile second = LocalProfile("profile-b");
        var operation = new ResidualCleanupOperation
        {
            ConnectionProfileId = first.ProfileId,
            ConnectionIdentity = ResidualCleanupConnectionIdentity.Create(first),
            ConnectionType = first.Type
        };
        var context = new ConnectionProfile
        {
            ProfileId = "context-profile",
            Type = EndpointType.DockerContext,
            DockerContextName = "default",
            DockerEndpoint = "npipe://./pipe/docker_engine"
        };

        Assert.True(ResidualCleanupConnectionIdentity.Matches(operation, second));
        Assert.False(ResidualCleanupConnectionIdentity.Matches(operation, context));
    }

    [Fact]
    public void JsonStorePersistsOnlyUnresolvedTargets()
    {
        string path = Path.Combine(
            Path.GetTempPath(),
            $"dockerdiagram-residual-cleanup-{Guid.NewGuid():N}.json");
        try
        {
            var store = new JsonResidualResourceCleanupStore(path);
            store.Save(
            [
                new ResidualCleanupOperation
                {
                    OperationId = "operation-a",
                    Description = "cleanup",
                    Targets =
                    [
                        new ResidualCleanupTarget
                        {
                            ResourceKind = ResidualCleanupResourceKind.Container,
                            ResourceId = "resolved-container",
                            State = ResidualCleanupState.Removed
                        },
                        new ResidualCleanupTarget
                        {
                            ResourceKind = ResidualCleanupResourceKind.Container,
                            ResourceId = "pending-container",
                            State = ResidualCleanupState.Failed
                        }
                    ]
                }
            ]);

            ResidualCleanupOperation loaded = Assert.Single(store.Load());
            ResidualCleanupTarget target = Assert.Single(loaded.Targets);
            Assert.Equal("pending-container", target.ResourceId);
            Assert.Equal(ResidualCleanupState.Failed, target.State);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
            string temporaryPath = path + ".tmp";
            if (File.Exists(temporaryPath)) File.Delete(temporaryPath);
        }
    }

    [Fact]
    public void CorruptCleanupHistoryIsReportedAndPreserved()
    {
        string path = Path.GetTempFileName();
        const string corruptHistory = "{ truncated cleanup history";
        try
        {
            File.WriteAllText(path, corruptHistory);
            var store = new JsonResidualResourceCleanupStore(path);
            using var service = new ResidualResourceCleanupService(store);

            Assert.Empty(service.GetOperations());
            Assert.NotNull(service.StorageError);
            store.Save([]);
            Assert.Equal(corruptHistory, File.ReadAllText(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static ConnectionProfile LocalProfile(string profileId) => new()
    {
        ProfileId = profileId,
        Name = "Local PC",
        Type = EndpointType.Local,
        RuntimeKind = RuntimeKind.DockerEngine
    };

    private static ResidualCleanupOperation CreateVolumeOperation(
        ConnectionProfile profile,
        string operationId,
        ResidualCleanupState state) =>
        new()
        {
            OperationId = operationId,
            Origin = ResidualCleanupOrigin.VolumeRecreation,
            ConnectionProfileId = profile.ProfileId,
            ConnectionIdentity = ResidualCleanupConnectionIdentity.Create(profile),
            ConnectionName = profile.Name,
            ConnectionType = profile.Type,
            Targets =
            [
                new ResidualCleanupTarget
                {
                    ResourceKind = ResidualCleanupResourceKind.Volume,
                    ResourceId = "cache-volume",
                    ResourceName = "cache-volume",
                    CreatedByOperation = true,
                    OwnershipLabelKey = ResidualCleanupOwnership.OperationLabelKey,
                    OwnershipLabelValue = operationId,
                    State = state
                }
            ]
        };

    private static ResidualCleanupOperation CreateContainerOperation(
        ConnectionProfile profile,
        string operationId) =>
        new()
        {
            OperationId = operationId,
            Origin = ResidualCleanupOrigin.TemporaryDockerOperation,
            ConnectionProfileId = profile.ProfileId,
            ConnectionIdentity = ResidualCleanupConnectionIdentity.Create(profile),
            ConnectionName = profile.Name,
            ConnectionType = profile.Type,
            Targets =
            [
                new ResidualCleanupTarget
                {
                    ResourceKind = ResidualCleanupResourceKind.Container,
                    ResourceId = "container-id",
                    ResourceName = "temporary-container",
                    CreatedByOperation = true,
                    State = ResidualCleanupState.Failed
                }
            ]
        };
}

public class ResidualCleanupDockerServiceProxy : DispatchProxy
{
    public Dictionary<string, string> VolumeLabels { get; } = [];
    public string? RemovedVolume { get; private set; }
    public string? ConnectedNetworkId { get; private set; }
    public string? ConnectedContainerId { get; private set; }
    public ContainerNetworkOptions? ConnectedOptions { get; private set; }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        switch (targetMethod?.Name)
        {
            case nameof(ISystemService.PingAsync):
                return Task.FromResult(true);
            case nameof(IVolumeService.InspectVolumeAsync):
                return Task.FromResult(new VolumeResponse
                {
                    Name = (string)args![0]!,
                    Labels = new Dictionary<string, string>(VolumeLabels)
                });
            case nameof(IVolumeService.GetContainersUsingVolumeAsync):
                return Task.FromResult(new List<string>());
            case nameof(IVolumeService.RemoveVolumeAsync):
                RemovedVolume = (string)args![0]!;
                return Task.CompletedTask;
            case nameof(INetworkService.ConnectNetworkAsync):
                ConnectedNetworkId = (string)args![0]!;
                ConnectedContainerId = (string)args[1]!;
                ConnectedOptions = (args[2] as ContainerNetworkOptions)?.Clone();
                return Task.CompletedTask;
            case nameof(IDisposable.Dispose):
                return null;
            default:
                throw new NotSupportedException($"Unexpected Docker service call: {targetMethod?.Name}");
        }
    }
}
