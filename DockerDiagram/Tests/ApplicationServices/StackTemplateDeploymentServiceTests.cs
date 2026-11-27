using System.IO;
using System.Reflection;
using Docker.DotNet.Models;
using YamlDotNet.RepresentationModel;
using DockerDiagram.ApplicationServices;
using DockerDiagram.Contracts;
using DockerDiagram.Models;
using DockerDiagram.ViewModels;

namespace DockerDiagram.Tests;

public sealed class StackTemplateDeploymentServiceTests
{
    [Fact]
    public async Task DiagramOnlyDeploymentReportsOrderedStagesAndCompletesAllUnits()
    {
        using IDockerService dockerService = DispatchProxy.Create<IDockerService, StackTemplateDockerServiceProxy>();
        IDialogService dialogService = DispatchProxy.Create<IDialogService, LenientDialogServiceProxy>();
        using var sheet = CreateSheet(dockerService, dialogService);
        var service = new StackTemplateDeploymentService(dockerService, dialogService);
        var progress = new CollectingProgress<StackTemplateDeploymentProgress>();

        StackTemplateApplication application = await service.ApplyAsync(
            CreateTemplate(),
            new StackTemplateDeploymentOptions { ProjectName = "sample", DeployToDocker = false },
            sheet,
            40,
            40,
            progress: progress);

        StackTemplateDeploymentProgress completed = Assert.Single(
            progress.Items,
            item => item.Stage == StackTemplateDeploymentStage.Completed);
        Assert.Equal(4, completed.TotalUnits);
        Assert.Equal(4, completed.CompletedUnits);
        Assert.Equal(100d, completed.OverallPercent);
        AssertStageOrder(
            progress.Items,
            StackTemplateDeploymentStage.Preparing,
            StackTemplateDeploymentStage.Validating,
            StackTemplateDeploymentStage.CreatingNetworks,
            StackTemplateDeploymentStage.CreatingVolumes,
            StackTemplateDeploymentStage.CreatingDiagram,
            StackTemplateDeploymentStage.Synchronizing,
            StackTemplateDeploymentStage.Completed);
        Assert.Single(application.Groups);
        Assert.Equal(2, application.Nodes.Count);
        Assert.Single(application.Connectors);
        string expectedProjectIdentity = DockerComposeProject.CreateIdentityKey(
            "Template",
            "sample",
            string.Empty,
            string.Empty);
        Assert.All(application.Groups, group =>
            Assert.Equal(expectedProjectIdentity, group.ComposeProjectIdentity));
        Assert.All(application.Nodes, node =>
            Assert.Equal(expectedProjectIdentity, node.ComposeProjectIdentity));
    }

    [Fact]
    public async Task DockerDeploymentBindsOwnedResourcesAndRemovesTheComposeProject()
    {
        using IDockerService dockerService = DispatchProxy.Create<IDockerService, StackTemplateDockerServiceProxy>();
        var docker = (StackTemplateDockerServiceProxy)(object)dockerService;
        IDialogService dialogService = DispatchProxy.Create<IDialogService, LenientDialogServiceProxy>();
        using var sheet = CreateSheet(dockerService, dialogService);
        using var compose = new TemplateComposeStub(docker);
        var service = new StackTemplateDeploymentService(dockerService, dialogService, compose, compose.DirectoryPath);
        StackTemplateDefinition template = CreateTemplate();
        const string password = "sample-password-with-$";
        template.Variables.Add(new StackTemplateVariableDefinition { Key = "PASSWORD", Type = "password" });
        template.Containers[0].Environment["DB_PASSWORD"] = "${PASSWORD}";
        template.Containers[0].Command = "/bin/sh -c \"echo $host\"";

        StackTemplateApplication application = await service.ApplyAsync(
            template,
            new StackTemplateDeploymentOptions
            {
                ProjectName = "sample",
                DeployToDocker = true,
                Variables = new() { ["PASSWORD"] = password }
            },
            sheet,
            40,
            40);

        NodeViewModel container = Assert.Single(
            application.Nodes,
            node => node.ResourceKind == RuntimeResourceKind.DockerContainer);
        NodeViewModel volume = Assert.Single(
            application.Nodes,
            node => node.ResourceKind == RuntimeResourceKind.DockerVolume);
        GroupViewModel network = Assert.Single(application.Groups);

        AssertManagedLabels(
            docker.GetContainerLabels(Assert.Single(application.ContainerIds)),
            sheet.SheetId,
            container.SyncBindingId);
        AssertManagedLabels(
            docker.GetVolumeLabels(Assert.Single(application.VolumeNames)),
            sheet.SheetId,
            volume.SyncBindingId);
        AssertManagedLabels(
            docker.GetNetworkLabels(Assert.Single(application.NetworkIds)),
            sheet.SheetId,
            network.SyncBindingId);

        Assert.Equal(1, compose.CallCount);
        Assert.Equal("sample", compose.ProjectName);
        Assert.DoesNotContain(password, compose.Yaml, StringComparison.Ordinal);
        Assert.Contains(password, compose.Environment.Values);
        Assert.Contains("$$host", compose.Yaml, StringComparison.Ordinal);
        string expectedIdentity = DockerComposeProject.CreateIdentityKey(
            "Compose", "sample", Path.GetDirectoryName(compose.ComposeFile), compose.ComposeFile);
        Assert.All(application.Nodes, node => Assert.Equal(expectedIdentity, node.ComposeProjectIdentity));
        Assert.Equal(expectedIdentity, network.ComposeProjectIdentity);
        Assert.Equal(3, sheet.ResourceBindings.Count);
        Assert.All(sheet.ResourceBindings, binding =>
        {
            Assert.Equal(DiagramResourceOwnership.Managed, binding.Ownership);
            Assert.Equal(DiagramResourceSyncState.Synchronized, binding.SyncState);
            Assert.False(string.IsNullOrWhiteSpace(binding.RuntimeResourceId));
        });

        Assert.Null(await service.RemoveAsync(application, sheet, removeDockerResources: true));
        Assert.Equal(1, compose.DownCount);
        Assert.Empty(docker.ComposeContainers);
        Assert.Empty(docker.ComposeNetworks);
        Assert.Empty(docker.RemovedContainers);
        Assert.Empty(docker.RemovedNetworks);
        Assert.Equal(application.VolumeNames, docker.RemovedVolumes);
    }

    [Fact]
    public async Task RepeatedDeploymentAssignsTheNextUnoccupiedComposeNameToEveryResource()
    {
        using IDockerService dockerService = DispatchProxy.Create<IDockerService, StackTemplateDockerServiceProxy>();
        var docker = (StackTemplateDockerServiceProxy)(object)dockerService;
        IDialogService dialogService = DispatchProxy.Create<IDialogService, LenientDialogServiceProxy>();
        using var sheet = CreateSheet(dockerService, dialogService);
        using var compose = new TemplateComposeStub(docker);
        var service = new StackTemplateDeploymentService(dockerService, dialogService, compose, compose.DirectoryPath);
        var options = new StackTemplateDeploymentOptions { ProjectName = "sample", DeployToDocker = true };
        StackTemplateDefinition template = CreateTemplate();

        docker.RegisterComposeResource(new DockerContainer
        {
            Id = "existing-container",
            Name = "previous-api",
            ComposeProjectName = "sample"
        });
        docker.RegisterComposeResource(new DockerVolume { Id = "sample-2-data", Name = "sample-2-data" });

        StackTemplateApplication first = await service.ApplyAsync(template, options, sheet, 40, 40);
        StackTemplateApplication second = await service.ApplyAsync(template, options, sheet, 640, 40);

        Assert.Equal("sample-3", first.ProjectName);
        Assert.Equal("sample-4", second.ProjectName);
        Assert.Equal("sample-4", compose.ProjectName);
        Assert.Equal("sample-4-api", Assert.Single(second.Nodes, node => node.Type == NodeType.Container).Name);
        Assert.Equal("sample-4-data", Assert.Single(second.VolumeNames));
        Assert.Equal("sample-4-network", Assert.Single(second.Groups).DockerNetworkName);
        Assert.Empty(docker.RemovedContainers);
        Assert.Empty(docker.RemovedVolumes);
        Assert.Empty(docker.RemovedNetworks);

        var foreign = new DockerContainer
        {
            Id = "foreign-container",
            Name = "another-api",
            Labels = new Dictionary<string, string> { ["com.docker.compose.project"] = second.ProjectName }
        };
        docker.RegisterComposeResource(foreign);
        Assert.Null(await service.RemoveAsync(second, sheet, removeDockerResources: true));
        Assert.Equal(0, compose.DownCount);
        Assert.Contains(foreign, docker.ComposeContainers);
        Assert.Equal(second.ContainerIds, docker.RemovedContainers);
    }

    [Fact]
    public async Task CancellationDuringComposeUpRollsBackOwnedResourcesWithIndependentCleanup()
    {
        using IDockerService dockerService = DispatchProxy.Create<IDockerService, StackTemplateDockerServiceProxy>();
        var docker = (StackTemplateDockerServiceProxy)(object)dockerService;
        using var cancellation = new CancellationTokenSource();
        IDialogService dialogService = DispatchProxy.Create<IDialogService, LenientDialogServiceProxy>();
        using var sheet = CreateSheet(dockerService, dialogService);
        using var compose = new TemplateComposeStub(docker, cancellation);
        var service = new StackTemplateDeploymentService(dockerService, dialogService, compose, compose.DirectoryPath);
        var progress = new CollectingProgress<StackTemplateDeploymentProgress>();
        var cleanup = new CollectingProgress<StackTemplateCleanupItemResult>();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.ApplyAsync(
            CreateTemplate(),
            new StackTemplateDeploymentOptions { ProjectName = "sample", DeployToDocker = true },
            sheet,
            40,
            40,
            progress: progress,
            cleanupProgress: cleanup,
            cancellationToken: cancellation.Token));

        Assert.Contains("container-1", docker.RemovedContainers);
        Assert.Contains("sample-data", docker.RemovedVolumes);
        Assert.Contains("network-1", docker.RemovedNetworks);
        Assert.Empty(sheet.Nodes);
        Assert.Empty(sheet.Groups);
        Assert.Empty(sheet.Connectors);
        Assert.Contains(progress.Items, item => item.Stage == StackTemplateDeploymentStage.RollingBack);
        Assert.Contains(progress.Items, item => item.Stage == StackTemplateDeploymentStage.Canceled);
        Assert.Equal(3, cleanup.Items.Count(item => item.Outcome == StackTemplateCleanupOutcome.Pending));
        Assert.Equal(3, cleanup.Items.Count(item => item.Outcome == StackTemplateCleanupOutcome.Removed));
    }

    [Fact]
    public async Task TemplateRemovalReportsAllOutcomesAndReturnsOnlyUnresolvedTargets()
    {
        {
            using IDockerService dockerService = DispatchProxy.Create<IDockerService, StackTemplateDockerServiceProxy>();
            var docker = (StackTemplateDockerServiceProxy)(object)dockerService;
            docker.UseScriptedRemovalOutcomes = true;
            IDialogService dialogService = DispatchProxy.Create<IDialogService, LenientDialogServiceProxy>();
            using var sheet = CreateSheet(dockerService, dialogService);
            var service = new StackTemplateDeploymentService(dockerService, dialogService);
            var cleanup = new CollectingProgress<StackTemplateCleanupItemResult>();
            StackTemplateApplication application = CreateCleanupApplication();
            docker.RegisterOwnership(application);

            StackTemplateCleanupReport report = await service.RemoveWithReportAsync(
                application,
                sheet,
                removeDockerResources: true,
                triggerMessage: "deployment failed",
                cleanupProgress: cleanup);

            Assert.Equal(4, report.TotalCount);
            Assert.Equal(1, report.RemovedCount);
            Assert.Equal(1, report.AlreadyAbsentCount);
            Assert.Equal(1, report.BlockedCount);
            Assert.Equal(1, report.FailedCount);
            Assert.Equal(2, report.UnresolvedCount);
            Assert.NotNull(report.CompletedAtUtc);
            Assert.Equal(8, cleanup.Items.Count);
        }

        {
            using IDockerService dockerService = DispatchProxy.Create<IDockerService, StackTemplateDockerServiceProxy>();
            var docker = (StackTemplateDockerServiceProxy)(object)dockerService;
            docker.UseScriptedRemovalOutcomes = true;
            IDialogService dialogService = DispatchProxy.Create<IDialogService, LenientDialogServiceProxy>();
            using var sheet = CreateSheet(dockerService, dialogService);
            var service = new StackTemplateDeploymentService(dockerService, dialogService);
            StackTemplateApplication application = CreateCleanupApplication();
            docker.RegisterOwnership(application);

            ResidualCleanupOperation? operation = await service.RemoveAsync(
                application,
                sheet,
                removeDockerResources: true,
                initialFailureMessage: "deployment failed");

            ResidualCleanupOperation residual = Assert.IsType<ResidualCleanupOperation>(operation);
            Assert.Equal(2, residual.Targets.Count);
            Assert.Contains(residual.Targets, target =>
                target.ResourceId == "network-conflict" && target.State == ResidualCleanupState.Blocked);
            Assert.Contains(residual.Targets, target =>
                target.ResourceId == "network-fail" && target.State == ResidualCleanupState.Failed);
            Assert.DoesNotContain(residual.Targets, target => target.ResourceId == "container-ok");
            Assert.DoesNotContain(residual.Targets, target => target.ResourceId == "volume-missing");
        }
    }

    [Fact]
    public void TemplateCancellationPreservesTheSourceOfTheRequest()
    {
        {
            using var cancellation = new StackTemplateDeploymentCancellation();

            Assert.True(cancellation.RequestCancellation());
            Assert.False(cancellation.RequestCancellation());
            Assert.True(cancellation.Token.IsCancellationRequested);
            Assert.True(cancellation.WasCanceledByUser);
        }

        {
            using var lifetime = new CancellationTokenSource();
            using var cancellation = new StackTemplateDeploymentCancellation(lifetime.Token);

            lifetime.Cancel();

            Assert.True(cancellation.Token.IsCancellationRequested);
            Assert.False(cancellation.WasCanceledByUser);
        }
    }

    private static SheetViewModel CreateSheet(
        IDockerService dockerService,
        IDialogService dialogService) =>
        new(
            "Stack template test",
            new ConnectionProfile
            {
                Name = "Test",
                Type = EndpointType.DockerContext,
                DockerEndpoint = "npipe://test"
            },
            dockerService,
            dialogService);

    private static void AssertManagedLabels(
        IReadOnlyDictionary<string, string> labels,
        string sheetId,
        string bindingId)
    {
        Assert.Equal("sample", labels["com.docker.compose.project"]);
        Assert.Equal("true", labels["com.dockerdiagram.managed"]);
        Assert.Equal(sheetId, labels["com.dockerdiagram.sheet"]);
        Assert.Equal(bindingId, labels["com.dockerdiagram.binding"]);
    }

    private static StackTemplateDefinition CreateTemplate() =>
        new()
        {
            Id = "test-stack",
            Name = "Test stack",
            Networks =
            [
                new StackTemplateNetworkDefinition
                {
                    Key = "app-network",
                    Name = "${PROJECT}-network",
                    X = 0,
                    Y = 0,
                    Width = 420,
                    Height = 240
                }
            ],
            Volumes =
            [
                new StackTemplateVolumeDefinition
                {
                    Key = "data",
                    Name = "${PROJECT}-data",
                    X = 40,
                    Y = 300
                }
            ],
            Containers =
            [
                new StackTemplateContainerDefinition
                {
                    Key = "api",
                    Name = "${PROJECT}-api",
                    Image = "nginx:alpine",
                    Networks = ["app-network"],
                    VolumeMounts =
                    [
                        new StackTemplateVolumeMountDefinition
                        {
                            Volume = "data",
                            Target = "/data"
                        }
                    ],
                    X = 80,
                    Y = 80
                }
            ]
        };

    private static StackTemplateApplication CreateCleanupApplication()
    {
        var application = new StackTemplateApplication
        {
            OperationId = "operation-1",
            TemplateName = "Test stack",
            ProjectName = "sample"
        };
        application.ContainerIds.Add("container-ok");
        application.VolumeNames.Add("volume-missing");
        application.NetworkIds.Add("network-fail");
        application.NetworkIds.Add("network-conflict");
        application.CreationIntents.Add(ConfirmedIntent(
            StackTemplateDeploymentResourceKind.Container,
            "api",
            "container-ok"));
        application.CreationIntents.Add(ConfirmedIntent(
            StackTemplateDeploymentResourceKind.Volume,
            "data",
            "volume-missing"));
        application.CreationIntents.Add(ConfirmedIntent(
            StackTemplateDeploymentResourceKind.Network,
            "failing-network",
            "network-fail"));
        application.CreationIntents.Add(ConfirmedIntent(
            StackTemplateDeploymentResourceKind.Network,
            "conflicting-network",
            "network-conflict"));
        return application;
    }

    private static StackTemplateResourceCreationIntent ConfirmedIntent(
        StackTemplateDeploymentResourceKind resourceKind,
        string resourceKey,
        string resourceId) =>
        new()
        {
            ResourceKind = resourceKind,
            ResourceKey = resourceKey,
            ResourceName = resourceId,
            ResourceId = resourceId,
            State = StackTemplateResourceCreationState.Confirmed,
            ResolvedAtUtc = DateTimeOffset.UtcNow
        };

    private static void AssertStageOrder(
        IReadOnlyList<StackTemplateDeploymentProgress> progress,
        params StackTemplateDeploymentStage[] stages)
    {
        int previousIndex = -1;
        foreach (StackTemplateDeploymentStage stage in stages)
        {
            int currentIndex = progress
                .Select((item, index) => (item, index))
                .First(pair => pair.item.Stage == stage)
                .index;
            Assert.True(currentIndex > previousIndex, $"{stage} 단계가 예상 순서로 보고되지 않았습니다.");
            previousIndex = currentIndex;
        }
    }
}

public sealed class CollectingProgress<T> : IProgress<T>
{
    public List<T> Items { get; } = [];

    public void Report(T value) => Items.Add(value);
}

internal sealed class TemplateComposeStub(
    StackTemplateDockerServiceProxy docker,
    CancellationTokenSource? cancel = null) : IComposeService, IDisposable
{
    public Task<ComposeCommandResult> ListContainerIdsAsync(string composeFilePath, ConnectionProfile profile,
        CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public Task<ComposeCommandResult> DownTemplateAsync(string composeFilePath, string projectName,
        ConnectionProfile profile, IReadOnlyDictionary<string, string> environment,
        CancellationToken cancellationToken = default)
    {
        Assert.Equal(ComposeFile, composeFilePath);
        Assert.Equal(ProjectName, projectName);
        Assert.Same(Environment, environment);
        DownCount++;
        docker.RemoveComposeProjectMembers(projectName);
        return Task.FromResult(new ComposeCommandResult { Success = true });
    }

    public string DirectoryPath { get; } = Directory.CreateTempSubdirectory("DockerDiagramComposeTests-").FullName;
    public string ComposeFile { get; private set; } = string.Empty;
    public string Yaml { get; private set; } = string.Empty;
    public string ProjectName { get; private set; } = string.Empty;
    public IReadOnlyDictionary<string, string> Environment { get; private set; } =
        new Dictionary<string, string>();
    public int CallCount { get; private set; }
    public int DownCount { get; private set; }

    public Task<ComposeCommandResult> UpAsync(string composeFilePath, ConnectionProfile profile,
        CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public Task<ComposeCommandResult> UpTemplateAsync(string composeFilePath, string projectName,
        ConnectionProfile profile, IReadOnlyDictionary<string, string> environment,
        CancellationToken cancellationToken = default)
    {
        ComposeFile = composeFilePath;
        Yaml = File.ReadAllText(composeFilePath);
        ProjectName = projectName;
        Environment = environment;
        CallCount++;

        var yaml = new YamlStream();
        yaml.Load(new StringReader(Yaml));
        var model = (YamlMappingNode)Assert.Single(yaml.Documents).RootNode;
        Assert.Equal(projectName, model["name"].ToString());

        int id = docker.ComposeContainers.Count;
        foreach (var (key, value) in ((YamlMappingNode)model["services"]).Children)
        {
            var service = (YamlMappingNode)value;
            var container = new DockerContainer
            {
                Name = service["container_name"].ToString(),
                Id = $"container-{++id}",
                State = "running",
                ComposeContainerNumber = 1,
                ComposeServiceName = key.ToString(),
                ComposeWorkingDirectory = Path.GetDirectoryName(composeFilePath)!,
                ComposeConfigFiles = composeFilePath
            };
            Register(container, service);
        }

        id = docker.ComposeNetworks.Count;
        foreach (YamlMappingNode resource in ((YamlMappingNode)model["networks"]).Children.Values)
        {
            Register(new DockerNetworkGroup
            {
                Id = $"network-{++id}",
                Name = resource["name"].ToString()
            }, resource);
        }

        foreach (YamlMappingNode resource in ((YamlMappingNode)model["volumes"]).Children.Values)
        {
            string name = resource["name"].ToString();
            Register(new DockerVolume { Id = name, Name = name }, resource);
        }

        void Register(DockerResource resource, YamlMappingNode definition)
        {
            resource.ComposeProjectName = projectName;
            resource.ProjectSource = "Compose";
            resource.Labels = ((YamlMappingNode)definition["labels"]).Children
                .ToDictionary(entry => entry.Key.ToString(), entry => entry.Value.ToString());
            resource.Labels.Add("com.docker.compose.project", projectName);
            docker.RegisterComposeResource(resource);
        }

        cancel?.Cancel();
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(new ComposeCommandResult { Success = true });
    }

    public void Dispose() => Directory.Delete(DirectoryPath, recursive: true);
}

public class StackTemplateDockerServiceProxy : DispatchProxy
{
    private readonly Dictionary<string, Dictionary<string, string>> _containerLabels =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Dictionary<string, string>> _volumeLabels =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Dictionary<string, string>> _networkLabels =
        new(StringComparer.OrdinalIgnoreCase);

    public List<DockerContainer> ComposeContainers { get; } = [];
    public List<DockerVolume> ComposeVolumes { get; } = [];
    public List<DockerNetworkGroup> ComposeNetworks { get; } = [];
    public bool UseScriptedRemovalOutcomes { get; set; }
    public List<string> RemovedContainers { get; } = [];
    public List<string> RemovedVolumes { get; } = [];
    public List<string> RemovedNetworks { get; } = [];
    private readonly HashSet<string> _removedComposeMembers = new(StringComparer.Ordinal);

    public IReadOnlyDictionary<string, string> GetContainerLabels(string resourceId) =>
        GetLabels(_containerLabels, resourceId);

    public IReadOnlyDictionary<string, string> GetVolumeLabels(string resourceId) =>
        GetLabels(_volumeLabels, resourceId);

    public IReadOnlyDictionary<string, string> GetNetworkLabels(string resourceId) =>
        GetLabels(_networkLabels, resourceId);

    public void RegisterOwnership(StackTemplateApplication application)
    {
        foreach (StackTemplateResourceCreationIntent intent in application.CreationIntents)
        {
            Dictionary<string, string> labels = CreateOwnershipLabels(
                application.OperationId,
                intent.ResourceKey,
                intent.ResourceKind);
            switch (intent.ResourceKind)
            {
                case StackTemplateDeploymentResourceKind.Container:
                    _containerLabels[intent.ResourceId] = labels;
                    break;
                case StackTemplateDeploymentResourceKind.Volume:
                    _volumeLabels[intent.ResourceId] = labels;
                    break;
                case StackTemplateDeploymentResourceKind.Network:
                    _networkLabels[intent.ResourceId] = labels;
                    break;
            }
        }
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        switch (targetMethod?.Name)
        {
            case nameof(IContainerService.GetContainersAsync):
                return Task.FromResult(ComposeContainers.ToList());
            case nameof(IVolumeService.GetVolumesAsync):
                return Task.FromResult(ComposeVolumes.ToList());
            case nameof(INetworkService.GetNetworksAsync):
                return Task.FromResult(ComposeNetworks.ToList());
            case nameof(INetworkService.InspectNetworkAsync):
                if (_removedComposeMembers.Contains((string)args![0]!))
                    return Task.FromException<NetworkResponse>(new InvalidOperationException("network not found"));
                return Task.FromResult(new NetworkResponse
                {
                    ID = (string)args![0]!,
                    Name = (string)args[0]!,
                    Labels = GetLabels(_networkLabels, (string)args[0]!)
                });
            case nameof(IVolumeService.InspectVolumeAsync):
                return Task.FromResult(new VolumeResponse
                {
                    Name = (string)args![0]!,
                    Labels = GetLabels(_volumeLabels, (string)args[0]!)
                });
            case nameof(IContainerService.InspectContainerAsync):
                if (_removedComposeMembers.Contains((string)args![0]!))
                    return Task.FromException<ContainerInspectResponse>(new InvalidOperationException("container not found"));
                return Task.FromResult(new ContainerInspectResponse
                {
                    ID = (string)args![0]!,
                    Name = (string)args[0]!,
                    Config = new Config
                    {
                        Labels = GetLabels(_containerLabels, (string)args[0]!)
                    }
                });
            case nameof(IContainerService.RemoveContainerAsync):
                return RemoveContainerAsync((string)args![0]!);
            case nameof(IVolumeService.RemoveVolumeAsync):
                return RemoveVolumeAsync((string)args![0]!);
            case nameof(INetworkService.RemoveNetworkAsync):
                return RemoveNetworkAsync((string)args![0]!);
            case nameof(INetworkService.ConnectNetworkAsync):
                return Task.CompletedTask;
            case nameof(IDisposable.Dispose):
                return null;
            default:
                throw new NotSupportedException($"Unexpected Docker service call: {targetMethod?.Name}");
        }
    }

    internal void RegisterComposeResource(DockerResource resource)
    {
        switch (resource)
        {
            case DockerContainer container:
                ComposeContainers.Add(container);
                _containerLabels[container.Id] = container.Labels;
                break;
            case DockerVolume volume:
                ComposeVolumes.Add(volume);
                _volumeLabels[volume.Id] = volume.Labels;
                break;
            case DockerNetworkGroup network:
                ComposeNetworks.Add(network);
                _networkLabels[network.Id] = network.Labels;
                break;
        }
    }

    internal void RemoveComposeProjectMembers(string projectName)
    {
        foreach (DockerResource resource in ComposeContainers.Cast<DockerResource>().Concat(ComposeNetworks)
                     .Where(resource => resource.Labels.GetValueOrDefault("com.docker.compose.project") == projectName))
            _removedComposeMembers.Add(resource.Id);
        ComposeContainers.RemoveAll(container => _removedComposeMembers.Contains(container.Id));
        ComposeNetworks.RemoveAll(network => _removedComposeMembers.Contains(network.Id));
    }


    private static Dictionary<string, string> GetLabels(
        Dictionary<string, Dictionary<string, string>> labelsById,
        string resourceId) =>
        labelsById.TryGetValue(resourceId, out Dictionary<string, string>? labels)
            ? new Dictionary<string, string>(labels)
            : [];

    private static Dictionary<string, string> CreateOwnershipLabels(
        string operationId,
        string resourceKey,
        StackTemplateDeploymentResourceKind resourceKind) =>
        new(StringComparer.OrdinalIgnoreCase)
        {
            [ResidualCleanupOwnership.OperationLabelKey] = operationId,
            ["com.dockerdiagram.resource"] = resourceKey,
            ["com.dockerdiagram.resource-type"] = resourceKind switch
            {
                StackTemplateDeploymentResourceKind.Container => "container",
                StackTemplateDeploymentResourceKind.Volume => "volume",
                StackTemplateDeploymentResourceKind.Network => "network",
                _ => string.Empty
            }
        };


    private Task RemoveContainerAsync(string containerId)
    {
        RemovedContainers.Add(containerId);
        return Task.CompletedTask;
    }

    private Task RemoveVolumeAsync(string volumeName)
    {
        RemovedVolumes.Add(volumeName);
        if (UseScriptedRemovalOutcomes && volumeName == "volume-missing")
            return Task.FromException(new InvalidOperationException("volume not found"));
        return Task.CompletedTask;
    }

    private Task RemoveNetworkAsync(string networkId)
    {
        RemovedNetworks.Add(networkId);
        if (!UseScriptedRemovalOutcomes) return Task.CompletedTask;
        return networkId switch
        {
            "network-conflict" => Task.FromException(
                new InvalidOperationException("network already connected")),
            "network-fail" => Task.FromException(
                new InvalidOperationException("daemon unavailable")),
            _ => Task.CompletedTask
        };
    }
}
