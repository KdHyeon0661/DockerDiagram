using System.Text.RegularExpressions;
using DockerDiagram.Common;
using DockerDiagram.Contracts;
using DockerDiagram.Diagram;
using DockerDiagram.Infrastructure;
using DockerDiagram.Models;
using DockerDiagram.ViewModels;

namespace DockerDiagram.ApplicationServices
{
    public sealed class StackTemplateApplication
    {
        public string OperationId { get; set; } = Guid.NewGuid().ToString("N");
        public string TemplateName { get; set; } = string.Empty;
        public string ProjectName { get; set; } = string.Empty;
        public List<NodeViewModel> Nodes { get; } = [];
        public List<GroupViewModel> Groups { get; } = [];
        public List<ConnectorViewModel> Connectors { get; } = [];
        public List<string> ContainerIds { get; } = [];
        public List<string> VolumeNames { get; } = [];
        public List<string> NetworkIds { get; } = [];
        public List<StackTemplateResourceCreationIntent> CreationIntents { get; } = [];
        internal StackTemplateComposeDeployment? ComposeDeployment { get; set; }
    }

    internal sealed record StackTemplateComposeDeployment(
        string FilePath,
        string FileContents,
        string ProjectName,
        string ConnectionIdentity,
        IReadOnlyDictionary<string, string> Environment);

    public sealed partial class StackTemplateDeploymentService
    {
        private const int CreationReconciliationAttemptCount = 3;
        private static readonly TimeSpan CreationReconciliationPollInterval =
            TimeSpan.FromMilliseconds(500);
        private static readonly Regex PlaceholderRegex =
            MyRegex();

        private readonly IDockerService _dockerService;
        private readonly IDialogService _dialogService;
        private readonly IComposeService _composeService;
        private readonly string _composeProjectsDirectory;

        public StackTemplateDeploymentService(IDockerService dockerService, IDialogService dialogService)
            : this(dockerService, dialogService, new DockerComposeCliService(),
                System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "DockerDiagram", "ComposeProjects"))
        {
        }

        internal StackTemplateDeploymentService(
            IDockerService dockerService,
            IDialogService dialogService,
            IComposeService composeService,
            string composeProjectsDirectory)
        {
            _dockerService = dockerService;
            _dialogService = dialogService;
            _composeService = composeService;
            _composeProjectsDirectory = composeProjectsDirectory;
        }

        public async Task<StackTemplateApplication> ApplyAsync(
            StackTemplateDefinition template,
            StackTemplateDeploymentOptions options,
            SheetViewModel sheet,
            double originX,
            double originY,
            IProgress<StackTemplateDeploymentProgress>? progress = null,
            IProgress<StackTemplateDeploymentLogEntry>? log = null,
            IProgress<StackTemplateCleanupItemResult>? cleanupProgress = null,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(template);
            ArgumentNullException.ThrowIfNull(options);
            ArgumentNullException.ThrowIfNull(sheet);

            var application = new StackTemplateApplication();
            var values = BuildValues(template, options);
            application.TemplateName = template.Name;
            application.ProjectName = values["PROJECT"];
            var networkDefinitions = template.Networks.Where(item => IsEnabled(item.Key, string.Empty, values)).ToList();
            var volumeDefinitions = template.Volumes.Where(item => IsEnabled(item.Key, item.EnabledWhen, values)).ToList();
            var containerDefinitions = template.Containers.Where(item => IsEnabled(item.Key, item.EnabledWhen, values)).ToList();
            var sensitiveVariableKeys = GetSensitiveVariableKeys(template);
            int totalUnits = networkDefinitions.Count + volumeDefinitions.Count +
                             containerDefinitions.Count + 1 + (options.DeployToDocker ? 1 : 0);
            int completedUnits = 0;
            var reporter = new StackTemplateDeploymentReporter(progress, log);

            try
            {
                reporter.Report(
                    StackTemplateDeploymentStage.Preparing,
                    $"'{template.Name}' 템플릿 배포를 준비합니다.",
                    completedUnits,
                    totalUnits,
                    StackTemplateDeploymentResourceKind.Template,
                    template.Name);
                cancellationToken.ThrowIfCancellationRequested();

                reporter.Report(
                    StackTemplateDeploymentStage.Validating,
                    "템플릿 설정과 리소스 충돌을 확인합니다.",
                    completedUnits,
                    totalUnits,
                    StackTemplateDeploymentResourceKind.Template,
                    template.Name);
                application.ProjectName = await AssignProjectNameAndValidateAsync(
                    template,
                    options,
                    sheet,
                    values,
                    networkDefinitions,
                    volumeDefinitions,
                    containerDefinitions,
                    cancellationToken);

                cancellationToken.ThrowIfCancellationRequested();
                reporter.Report(
                    StackTemplateDeploymentStage.Validating,
                    $"프로젝트 이름을 '{application.ProjectName}'(으)로 확정했습니다.",
                    completedUnits,
                    totalUnits,
                    StackTemplateDeploymentResourceKind.Template,
                    template.Name,
                    writeLog: true);
            }
            catch (OperationCanceledException)
            {
                reporter.Report(
                    StackTemplateDeploymentStage.Canceled,
                    "배포 준비가 취소되었습니다.",
                    completedUnits,
                    totalUnits,
                    StackTemplateDeploymentResourceKind.Template,
                    template.Name,
                    isCancellationRequested: true,
                    logLevel: StackTemplateDeploymentLogLevel.Warning);
                throw;
            }
            catch (Exception ex)
            {
                reporter.Report(
                    StackTemplateDeploymentStage.Failed,
                    "템플릿 검증에 실패했습니다.",
                    completedUnits,
                    totalUnits,
                    StackTemplateDeploymentResourceKind.Template,
                    template.Name,
                    ex.GetBaseException().Message,
                    logLevel: StackTemplateDeploymentLogLevel.Error);
                throw;
            }

            string layoutInstanceId = application.OperationId;
            var groupsByKey = new Dictionary<string, GroupViewModel>(StringComparer.OrdinalIgnoreCase);
            var volumeNodesByKey = new Dictionary<string, NodeViewModel>(StringComparer.OrdinalIgnoreCase);
            var containerNodesByKey = new Dictionary<string, NodeViewModel>(StringComparer.OrdinalIgnoreCase);
            var volumeNamesByKey = volumeDefinitions.ToDictionary(
                item => item.Key,
                item => Resolve(item.Name, values),
                StringComparer.OrdinalIgnoreCase);
            string composeProjectIdentity = DockerComposeProject.CreateIdentityKey(
                "Template",
                application.ProjectName,
                string.Empty,
                string.Empty);

            originX = DiagramMetrics.SnapToGrid(originX);
            originY = DiagramMetrics.SnapToGrid(originY);

            try
            {
                foreach (var network in networkDefinitions)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string networkName = Resolve(network.Name, values);
                    string networkBindingId = Guid.NewGuid().ToString("N");
                    reporter.Report(
                        StackTemplateDeploymentStage.CreatingNetworks,
                        $"네트워크 '{networkName}'을(를) 다이어그램에 추가합니다.",
                        completedUnits,
                        totalUnits,
                        StackTemplateDeploymentResourceKind.Network,
                        networkName,
                        currentItemPercent: 0);


                    var group = new GroupViewModel(
                        originX + network.X,
                        originY + network.Y,
                        network.Width,
                        network.Height,
                        _dockerService,
                        _dialogService,
                        networkName,
                        GroupType.Network)
                    {
                        Id = Guid.NewGuid().ToString(),
                        Driver = string.IsNullOrWhiteSpace(network.Driver) ? "bridge" : network.Driver,
                        ComposeNetworkName = networkName,
                        ParentSheet = sheet,
                        RuntimeKind = RuntimeKind.DockerEngine,
                        ResourceKind = RuntimeResourceKind.DockerNetwork,
                        SyncBindingId = networkBindingId,
                        BindingState = RuntimeBindingState.Draft,
                        ResourceOwnership = DiagramResourceOwnership.LocalOnly,
                        ResourceSyncState = DiagramResourceSyncState.LocalOnly,
                        ComposeProjectName = application.ProjectName,
                        ComposeProjectIdentity = composeProjectIdentity,
                        ComposeLayoutInstanceId = layoutInstanceId
                    };

                    sheet.AddGroup(group);
                    groupsByKey[network.Key] = group;
                    application.Groups.Add(group);
                    completedUnits++;
                    reporter.Report(
                        StackTemplateDeploymentStage.CreatingNetworks,
                        $"네트워크 '{networkName}'을(를) 다이어그램에 추가했습니다.",
                        completedUnits,
                        totalUnits,
                        StackTemplateDeploymentResourceKind.Network,
                        networkName);
                }

                foreach (var volume in volumeDefinitions)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string volumeName = volumeNamesByKey[volume.Key];
                    string volumeBindingId = Guid.NewGuid().ToString("N");
                    string driver = string.IsNullOrWhiteSpace(volume.Driver) ? "local" : volume.Driver;
                    reporter.Report(
                        StackTemplateDeploymentStage.CreatingVolumes,
                        $"볼륨 '{volumeName}'을(를) 다이어그램에 추가합니다.",
                        completedUnits,
                        totalUnits,
                        StackTemplateDeploymentResourceKind.Volume,
                        volumeName,
                        currentItemPercent: 0);


                    NodeViewModel node = DiagramNodeFactory.CreateVolume(
                        _dockerService,
                        _dockerService,
                        _dialogService,
                        volumeName,
                        originX + volume.X,
                        originY + volume.Y,
                        isConnected: false);
                    node.ParentSheet = sheet;
                    node.RuntimeKind = RuntimeKind.DockerEngine;
                    node.ResourceKind = RuntimeResourceKind.DockerVolume;
                    node.SyncBindingId = volumeBindingId;
                    node.BindingState = RuntimeBindingState.Draft;
                    node.ResourceOwnership = DiagramResourceOwnership.LocalOnly;
                    node.ResourceSyncState = DiagramResourceSyncState.LocalOnly;
                    node.DockerVolumeName = volumeName;
                    node.ComposeProjectIdentity = composeProjectIdentity;
                    node.ComposeLayoutInstanceId = layoutInstanceId;
                    node.ComposeProjectName = application.ProjectName;
                    node.ComposeServiceName = volume.Key;
                    node.Driver = driver;
                    node.ImageName = driver;
                    node.StatusColor = StatusColors.Unknown;
                    node.DetailStatus = "Template plan";


                    sheet.Nodes.Add(node);
                    volumeNodesByKey[volume.Key] = node;
                    application.Nodes.Add(node);
                    completedUnits++;
                    reporter.Report(
                        StackTemplateDeploymentStage.CreatingVolumes,
                        $"볼륨 '{volumeName}'을(를) 다이어그램에 추가했습니다.",
                        completedUnits,
                        totalUnits,
                        StackTemplateDeploymentResourceKind.Volume,
                        volumeName);
                }

                var creationOrder = GetContainerCreationOrder(containerDefinitions, template.Dependencies);
                foreach (var container in containerDefinitions)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string containerName = Resolve(container.Name, values);
                    string imageReference = Resolve(container.Image, values);
                    reporter.Report(
                        StackTemplateDeploymentStage.CreatingDiagram,
                        $"컨테이너 '{containerName}' 항목을 다이어그램에 배치합니다.",
                        completedUnits,
                        totalUnits,
                        StackTemplateDeploymentResourceKind.Container,
                        containerName,
                        currentItemPercent: options.DeployToDocker ? null : 0);
                    var ports = container.Ports.Select(port => Resolve(port, values)).Where(value => !string.IsNullOrWhiteSpace(value)).ToList();
                    var environment = BuildEnvironment(container.Environment, values, sensitiveVariableKeys, maskSensitive: true);
                    var enabledNetworks = container.Networks
                        .Where(groupsByKey.ContainsKey)
                        .ToList();

                    NodeViewModel node = DiagramNodeFactory.CreatePendingContainer(
                        _dockerService,
                        _dockerService,
                        _dialogService,
                        options.DeployToDocker ? $"{containerName} (Queued...)" : containerName,
                        imageReference,
                        originX + container.X,
                        originY + container.Y);
                    node.ParentSheet = sheet;
                    node.RuntimeKind = RuntimeKind.DockerEngine;
                    node.ResourceKind = RuntimeResourceKind.DockerContainer;
                    node.BindingState = options.DeployToDocker
                        ? RuntimeBindingState.Applying
                        : RuntimeBindingState.Draft;
                    node.ComposeProjectIdentity = composeProjectIdentity;
                    node.ComposeLayoutInstanceId = layoutInstanceId;
                    node.ComposeProjectName = application.ProjectName;
                    node.ComposeServiceName = container.Key;
                    node.ComposeContainerNumber = 1;
                    node.PortBindings = ports;
                    node.PortInfo = string.Join(", ", ports);
                    node.EnvironmentVariables = environment;
                    node.RestartPolicy = container.RestartPolicy;
                    node.DetailStatus = options.DeployToDocker ? "Queued" : "Template plan";
                    if (!options.DeployToDocker)
                        node.SetLifecycleState(RuntimeLifecycleState.Unknown, "Template plan");

                    sheet.Nodes.Add(node);
                    if (options.DeployToDocker)
                        node.SetCreationProgress(NodeOperationPhase.Preparing, "Queued");
                    containerNodesByKey[container.Key] = node;
                    application.Nodes.Add(node);

                    foreach (string networkKey in enabledNetworks)
                    {
                        if (groupsByKey.TryGetValue(networkKey, out var group))
                            await group.AddNodeAsync(node, isRestoring: true);
                    }

                    foreach (var mount in container.VolumeMounts)
                    {
                        if (!volumeNodesByKey.TryGetValue(mount.Volume, out var volumeNode)) continue;

                        var connector = new ConnectorViewModel(
                            node,
                            volumeNode,
                            PortDirection.Bottom,
                            PortDirection.Top,
                            _dialogService)
                        {
                            RelationType = RelationType.VolumeMount,
                            MountPath = Resolve(mount.Target, values)
                        };
                        sheet.Connectors.Add(connector);
                        application.Connectors.Add(connector);
                    }

                    completedUnits++;
                    reporter.Report(
                        StackTemplateDeploymentStage.CreatingDiagram,
                        $"컨테이너 '{containerName}' 항목을 다이어그램에 배치했습니다.",
                        completedUnits,
                        totalUnits,
                        StackTemplateDeploymentResourceKind.Container,
                        containerName);
                }

                foreach (var dependency in template.Dependencies)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!containerNodesByKey.TryGetValue(dependency.Source, out var source) ||
                        !containerNodesByKey.TryGetValue(dependency.Target, out var target))
                    {
                        continue;
                    }

                    var connector = new ConnectorViewModel(
                        source,
                        target,
                        PortDirection.Right,
                        PortDirection.Left,
                        _dialogService)
                    {
                        RelationType = RelationType.Dependency
                    };
                    sheet.Connectors.Add(connector);
                    application.Connectors.Add(connector);
                }

                if (options.DeployToDocker)
                {
                    reporter.Report(
                        StackTemplateDeploymentStage.CreatingContainers,
                        $"Compose 프로젝트 '{application.ProjectName}'의 리소스를 생성하고 시작합니다.",
                        completedUnits,
                        totalUnits,
                        StackTemplateDeploymentResourceKind.Template,
                        template.Name);
                    await DeployComposeProjectAsync(template, sheet, application, values, sensitiveVariableKeys,
                        creationOrder, groupsByKey, volumeNodesByKey, containerNodesByKey, cancellationToken);
                    completedUnits++;
                }


                reporter.Report(
                    StackTemplateDeploymentStage.Synchronizing,
                    "다이어그램 배치와 Docker 상태를 동기화합니다.",
                    completedUnits,
                    totalUnits,
                    StackTemplateDeploymentResourceKind.Template,
                    template.Name,
                    currentItemPercent: 0);
                cancellationToken.ThrowIfCancellationRequested();
                sheet.MapWidth = Math.Max(
                    sheet.MapWidth,
                    application.Nodes.Select(node => node.X + node.Width).Concat(
                        application.Groups.Select(group => group.X + group.Width)).DefaultIfEmpty(originX).Max() + 120);
                sheet.MapHeight = Math.Max(
                    sheet.MapHeight,
                    application.Nodes.Select(node => node.Y + node.Height).Concat(
                        application.Groups.Select(group => group.Y + group.Height)).DefaultIfEmpty(originY).Max() + 120);
                sheet.UpdateGroupLayering();
                completedUnits++;
                reporter.Report(
                    StackTemplateDeploymentStage.Completed,
                    options.DeployToDocker
                        ? $"'{application.ProjectName}' Compose 프로젝트를 생성하고 실행했습니다."
                        : $"'{application.ProjectName}' 스택을 다이어그램에 추가했습니다.",
                    completedUnits,
                    totalUnits,
                    StackTemplateDeploymentResourceKind.Template,
                    template.Name);
                return application;
            }
            catch (Exception deploymentException)
            {
                bool wasCanceled = deploymentException is OperationCanceledException;
                foreach (var node in application.Nodes.Where(node => node.Type == NodeType.Container))
                {
                    node.Name = node.Name.Replace(" (Queued...)", string.Empty)
                        .Replace(" (Pulling...)", string.Empty)
                        .Replace(" (Creating...)", string.Empty);
                    node.SetLifecycleState(
                        RuntimeLifecycleState.Failed,
                        wasCanceled ? "Canceled - rolling back" : "Failed - rolling back");
                }

                reporter.Report(
                    StackTemplateDeploymentStage.RollingBack,
                    wasCanceled
                        ? "취소 요청을 확인했습니다. 생성된 리소스를 안전하게 정리합니다."
                        : "배포에 실패했습니다. 생성된 리소스를 안전하게 정리합니다.",
                    completedUnits,
                    totalUnits,
                    StackTemplateDeploymentResourceKind.Template,
                    template.Name,
                    deploymentException.GetBaseException().Message,
                    isCancellationRequested: wasCanceled,
                    logLevel: wasCanceled
                        ? StackTemplateDeploymentLogLevel.Warning
                        : StackTemplateDeploymentLogLevel.Error);

                await ReconcileUncertainResourcesAsync(
                    application,
                    reporter,
                    completedUnits,
                    totalUnits,
                    template.Name);

                // 취소된 배포 토큰을 롤백에 전달하지 않습니다. 사용자가 취소해도 정리는 끝까지 시도합니다.
                StackTemplateCleanupReport cleanupReport = await RemoveWithReportAsync(
                    application,
                    sheet,
                    options.DeployToDocker,
                    deploymentException.GetBaseException().Message,
                    cleanupProgress);
                ResidualCleanupOperation? cleanupOperation = CreateResidualCleanupOperation(
                    application,
                    sheet,
                    cleanupReport,
                    deploymentException.GetBaseException().Message);
                if (cleanupOperation != null)
                {
                    reporter.Report(
                        wasCanceled
                            ? StackTemplateDeploymentStage.Canceled
                            : StackTemplateDeploymentStage.Failed,
                        $"자동 롤백 후 {cleanupOperation.UnresolvedCount}개 리소스가 남았습니다.",
                        completedUnits,
                        totalUnits,
                        StackTemplateDeploymentResourceKind.Template,
                        template.Name,
                        CreateCleanupSummary(cleanupReport),
                        isCancellationRequested: wasCanceled,
                        logLevel: StackTemplateDeploymentLogLevel.Error);
                    throw new ResidualCleanupRequiredException(
                        $"{deploymentException.GetBaseException().Message}{Environment.NewLine}" +
                        $"자동 롤백에서 {cleanupOperation.UnresolvedCount}개 리소스를 정리하지 못했습니다.",
                        cleanupOperation,
                        deploymentException);
                }

                reporter.Report(
                    wasCanceled
                        ? StackTemplateDeploymentStage.Canceled
                        : StackTemplateDeploymentStage.Failed,
                    wasCanceled
                        ? "배포를 취소하고 생성된 리소스를 정리했습니다."
                        : "배포 실패 후 생성된 리소스를 정리했습니다.",
                    completedUnits,
                    totalUnits,
                    StackTemplateDeploymentResourceKind.Template,
                    template.Name,
                    CreateCleanupSummary(cleanupReport),
                    isCancellationRequested: wasCanceled,
                    logLevel: wasCanceled
                        ? StackTemplateDeploymentLogLevel.Warning
                        : StackTemplateDeploymentLogLevel.Error);
                throw;
            }
        }

        private async Task ReconcileUncertainResourcesAsync(
            StackTemplateApplication application,
            StackTemplateDeploymentReporter reporter,
            int completedUnits,
            int totalUnits,
            string templateName)
        {
            if (!application.CreationIntents.Any(intent =>
                    intent.State == StackTemplateResourceCreationState.Uncertain))
            {
                return;
            }

            reporter.Report(
                StackTemplateDeploymentStage.RollingBack,
                "응답이 끊긴 생성 요청의 실제 Docker 상태를 다시 확인합니다.",
                completedUnits,
                totalUnits,
                StackTemplateDeploymentResourceKind.Template,
                templateName);

            await ReconcileUncertainKindAsync(
                application,
                StackTemplateDeploymentResourceKind.Container,
                async cancellationToken => (await _dockerService.GetContainersAsync(cancellationToken))
                    .Select(resource => new OwnedResourceSnapshot(
                        resource.Id,
                        resource.Name,
                        resource.Labels))
                    .ToList(),
                reporter,
                completedUnits,
                totalUnits);
            await ReconcileUncertainKindAsync(
                application,
                StackTemplateDeploymentResourceKind.Volume,
                async cancellationToken => (await _dockerService.GetVolumesAsync(cancellationToken))
                    .Select(resource => new OwnedResourceSnapshot(
                        resource.Name,
                        resource.Name,
                        resource.Labels))
                    .ToList(),
                reporter,
                completedUnits,
                totalUnits);
            await ReconcileUncertainKindAsync(
                application,
                StackTemplateDeploymentResourceKind.Network,
                async cancellationToken => (await _dockerService.GetNetworksAsync(cancellationToken))
                    .Select(resource => new OwnedResourceSnapshot(
                        resource.Id,
                        resource.Name,
                        resource.Labels))
                    .ToList(),
                reporter,
                completedUnits,
                totalUnits);
        }

        private static async Task ReconcileUncertainKindAsync(
            StackTemplateApplication application,
            StackTemplateDeploymentResourceKind resourceKind,
            Func<CancellationToken, Task<List<OwnedResourceSnapshot>>> queryAsync,
            StackTemplateDeploymentReporter reporter,
            int completedUnits,
            int totalUnits)
        {
            List<StackTemplateResourceCreationIntent> uncertainIntents = application.CreationIntents
                .Where(intent =>
                    intent.ResourceKind == resourceKind &&
                    intent.State == StackTemplateResourceCreationState.Uncertain)
                .ToList();
            if (uncertainIntents.Count == 0)
                return;

            using var reconciliationTimeout =
                new CancellationTokenSource(DockerConnectionTiming.ContextQueryTimeout);
            for (int attempt = 1; attempt <= CreationReconciliationAttemptCount; attempt++)
            {
                List<OwnedResourceSnapshot> resources;
                try
                {
                    resources = await queryAsync(reconciliationTimeout.Token);
                }
                catch (Exception ex)
                {
                    string error = ex is OperationCanceledException
                        ? "Docker 리소스 재탐색 제한 시간을 초과했습니다."
                        : ex.GetBaseException().Message;
                    foreach (StackTemplateResourceCreationIntent intent in uncertainIntents.Where(
                                 intent => intent.State == StackTemplateResourceCreationState.Uncertain))
                    {
                        intent.LastError = error;
                    }

                    if (attempt < CreationReconciliationAttemptCount &&
                        !reconciliationTimeout.IsCancellationRequested)
                    {
                        try
                        {
                            await Task.Delay(
                                CreationReconciliationPollInterval,
                                reconciliationTimeout.Token);
                            continue;
                        }
                        catch (OperationCanceledException)
                        {
                            error = "Docker 리소스 재탐색 제한 시간을 초과했습니다.";
                        }
                    }

                    reporter.Report(
                        StackTemplateDeploymentStage.RollingBack,
                        $"{GetCleanupResourceKindText(resourceKind)} 생성 여부를 확인하지 못했습니다.",
                        completedUnits,
                        totalUnits,
                        resourceKind,
                        uncertainIntents[0].ResourceName,
                        error,
                        logLevel: StackTemplateDeploymentLogLevel.Warning);
                    return;
                }

                foreach (StackTemplateResourceCreationIntent intent in uncertainIntents.Where(
                             intent => intent.State == StackTemplateResourceCreationState.Uncertain))
                {
                    OwnedResourceSnapshot? recovered = resources.FirstOrDefault(resource =>
                        HasCreationOwnership(resource.Labels, application.OperationId, intent));
                    if (recovered == null)
                        continue;

                    intent.ResourceId = recovered.Id;
                    intent.ResourceName = string.IsNullOrWhiteSpace(recovered.Name)
                        ? intent.ResourceName
                        : recovered.Name;
                    intent.State = StackTemplateResourceCreationState.Recovered;
                    intent.LastError = string.Empty;
                    intent.ResolvedAtUtc = DateTimeOffset.UtcNow;
                    AddRecoveredResource(application, intent);
                    reporter.Report(
                        StackTemplateDeploymentStage.RollingBack,
                        $"소유권 라벨로 {GetCleanupResourceKindText(resourceKind)} '{intent.ResourceName}'을(를) 찾아 롤백 대상에 복구했습니다.",
                        completedUnits,
                        totalUnits,
                        resourceKind,
                        intent.ResourceName,
                        recovered.Id,
                        logLevel: StackTemplateDeploymentLogLevel.Warning);
                }

                List<StackTemplateResourceCreationIntent> remaining = uncertainIntents
                    .Where(intent => intent.State == StackTemplateResourceCreationState.Uncertain)
                    .ToList();
                if (remaining.Count == 0)
                    return;

                if (attempt < CreationReconciliationAttemptCount)
                {
                    try
                    {
                        await Task.Delay(
                            CreationReconciliationPollInterval,
                            reconciliationTimeout.Token);
                        continue;
                    }
                    catch (OperationCanceledException)
                    {
                        foreach (StackTemplateResourceCreationIntent intent in remaining)
                            intent.LastError = "Docker 리소스 재탐색 제한 시간을 초과했습니다.";
                        reporter.Report(
                            StackTemplateDeploymentStage.RollingBack,
                            $"{GetCleanupResourceKindText(resourceKind)} 생성 여부 확인 시간이 초과되었습니다.",
                            completedUnits,
                            totalUnits,
                            resourceKind,
                            remaining[0].ResourceName,
                            "소유권 확인 대상으로 보관합니다.",
                            logLevel: StackTemplateDeploymentLogLevel.Warning);
                        return;
                    }
                }

                foreach (StackTemplateResourceCreationIntent intent in remaining)
                {
                    intent.LastError =
                        $"{CreationReconciliationAttemptCount}회 확인했지만 생성 여부를 확정하지 못했습니다.";
                    intent.ResolvedAtUtc = null;
                    reporter.Report(
                        StackTemplateDeploymentStage.RollingBack,
                        $"{GetCleanupResourceKindText(resourceKind)} '{intent.ResourceName}'의 생성 여부를 확정하지 못했습니다.",
                        completedUnits,
                        totalUnits,
                        resourceKind,
                        intent.ResourceName,
                        "늦게 생성되는 경우를 놓치지 않도록 소유권 확인 대상으로 보관합니다.",
                        logLevel: StackTemplateDeploymentLogLevel.Warning);
                }
            }
        }

        private static bool HasCreationOwnership(
            IReadOnlyDictionary<string, string> labels,
            string operationId,
            StackTemplateResourceCreationIntent intent)
        {
            return labels.TryGetValue(ResidualCleanupOwnership.OperationLabelKey, out string? actualOperationId) &&
                   string.Equals(actualOperationId, operationId, StringComparison.Ordinal) &&
                   labels.TryGetValue("com.dockerdiagram.resource", out string? actualResourceKey) &&
                   string.Equals(actualResourceKey, intent.ResourceKey, StringComparison.OrdinalIgnoreCase) &&
                   labels.TryGetValue("com.dockerdiagram.resource-type", out string? actualResourceType) &&
                   string.Equals(
                       actualResourceType,
                       GetCreationResourceType(intent.ResourceKind),
                       StringComparison.OrdinalIgnoreCase);
        }

        private static string GetCreationResourceType(
            StackTemplateDeploymentResourceKind resourceKind) =>
            resourceKind switch
            {
                StackTemplateDeploymentResourceKind.Container => "container",
                StackTemplateDeploymentResourceKind.Volume => "volume",
                StackTemplateDeploymentResourceKind.Network => "network",
                _ => string.Empty
            };

        private static StackTemplateResourceCreationIntent BeginCreationIntent(
            StackTemplateApplication application,
            StackTemplateDeploymentResourceKind resourceKind,
            string resourceKey,
            string resourceName)
        {
            var intent = new StackTemplateResourceCreationIntent
            {
                ResourceKind = resourceKind,
                ResourceKey = resourceKey,
                ResourceName = resourceName,
                State = StackTemplateResourceCreationState.Pending
            };
            application.CreationIntents.Add(intent);
            return intent;
        }

        private static void ConfirmCreationIntent(
            StackTemplateResourceCreationIntent intent,
            string resourceId)
        {
            intent.ResourceId = resourceId;
            intent.State = StackTemplateResourceCreationState.Confirmed;
            intent.LastError = string.Empty;
            intent.ResolvedAtUtc = DateTimeOffset.UtcNow;
        }

        private static void MarkCreationIntentUncertain(
            StackTemplateResourceCreationIntent intent,
            Exception exception)
        {
            intent.State = StackTemplateResourceCreationState.Uncertain;
            intent.LastError = exception.GetBaseException().Message;
            intent.ResolvedAtUtc = null;
        }

        private static void AddRecoveredResource(
            StackTemplateApplication application,
            StackTemplateResourceCreationIntent intent)
        {
            switch (intent.ResourceKind)
            {
                case StackTemplateDeploymentResourceKind.Container:
                    AddUnique(application.ContainerIds, intent.ResourceId);
                    break;
                case StackTemplateDeploymentResourceKind.Volume:
                    AddUnique(application.VolumeNames, intent.ResourceId);
                    break;
                case StackTemplateDeploymentResourceKind.Network:
                    AddUnique(application.NetworkIds, intent.ResourceId);
                    break;
            }
        }

        private static void AddUnique(List<string> values, string value)
        {
            if (!string.IsNullOrWhiteSpace(value) &&
                !values.Contains(value, StringComparer.OrdinalIgnoreCase))
            {
                values.Add(value);
            }
        }

        private sealed record OwnedResourceSnapshot(
            string Id,
            string Name,
            IReadOnlyDictionary<string, string> Labels);

        public async Task<ResidualCleanupOperation?> RemoveAsync(
            StackTemplateApplication application,
            SheetViewModel sheet,
            bool removeDockerResources,
            string initialFailureMessage = "",
            IProgress<StackTemplateCleanupItemResult>? cleanupProgress = null)
        {
            StackTemplateCleanupReport cleanupReport = await RemoveWithReportAsync(
                application,
                sheet,
                removeDockerResources,
                initialFailureMessage,
                cleanupProgress);
            return CreateResidualCleanupOperation(
                application,
                sheet,
                cleanupReport,
                initialFailureMessage);
        }

        public async Task<StackTemplateCleanupReport> RemoveWithReportAsync(
            StackTemplateApplication application,
            SheetViewModel sheet,
            bool removeDockerResources,
            string triggerMessage = "",
            IProgress<StackTemplateCleanupItemResult>? cleanupProgress = null)
        {
            ArgumentNullException.ThrowIfNull(application);
            ArgumentNullException.ThrowIfNull(sheet);

            Dictionary<string, string> containerNamesById = application.Nodes
                .Where(node => node.Type == NodeType.Container && !string.IsNullOrWhiteSpace(node.ContainerId))
                .GroupBy(node => node.ContainerId, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.First().Name, StringComparer.OrdinalIgnoreCase);
            Dictionary<string, string> networkNamesById = application.Groups
                .Where(group => !string.IsNullOrWhiteSpace(group.Id))
                .GroupBy(group => group.Id, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(
                    group => group.Key,
                    group => group.First().DockerNetworkName,
                    StringComparer.OrdinalIgnoreCase);

            var cleanupReport = new StackTemplateCleanupReport
            {
                StartedAtUtc = DateTimeOffset.UtcNow,
                TriggerMessage = triggerMessage
            };

            if (removeDockerResources)
            {
                int cleanupOrder = 0;
                foreach (string containerId in application.ContainerIds.AsEnumerable().Reverse())
                {
                    cleanupReport.Items.Add(CreatePendingCleanupItem(
                        StackTemplateDeploymentResourceKind.Container,
                        containerId,
                        GetTrackedResourceName(
                            application,
                            StackTemplateDeploymentResourceKind.Container,
                            containerId,
                            containerNamesById.GetValueOrDefault(containerId, string.Empty)),
                        ++cleanupOrder,
                        ownershipResourceKey: GetTrackedResourceKey(
                            application,
                            StackTemplateDeploymentResourceKind.Container,
                            containerId)));
                }

                AddUncertainCleanupItems(
                    cleanupReport,
                    application,
                    StackTemplateDeploymentResourceKind.Container,
                    ref cleanupOrder);

                foreach (string volumeName in application.VolumeNames.AsEnumerable().Reverse())
                {
                    cleanupReport.Items.Add(CreatePendingCleanupItem(
                        StackTemplateDeploymentResourceKind.Volume,
                        volumeName,
                        volumeName,
                        ++cleanupOrder,
                        ownershipResourceKey: GetTrackedResourceKey(
                            application,
                            StackTemplateDeploymentResourceKind.Volume,
                            volumeName)));
                }

                AddUncertainCleanupItems(
                    cleanupReport,
                    application,
                    StackTemplateDeploymentResourceKind.Volume,
                    ref cleanupOrder);

                foreach (string networkId in application.NetworkIds.AsEnumerable().Reverse())
                {
                    cleanupReport.Items.Add(CreatePendingCleanupItem(
                        StackTemplateDeploymentResourceKind.Network,
                        networkId,
                        GetTrackedResourceName(
                            application,
                            StackTemplateDeploymentResourceKind.Network,
                            networkId,
                            networkNamesById.GetValueOrDefault(networkId, string.Empty)),
                        ++cleanupOrder,
                        ownershipResourceKey: GetTrackedResourceKey(
                            application,
                            StackTemplateDeploymentResourceKind.Network,
                            networkId)));
                }

                AddUncertainCleanupItems(
                    cleanupReport,
                    application,
                    StackTemplateDeploymentResourceKind.Network,
                    ref cleanupOrder);

                foreach (StackTemplateCleanupItemResult item in cleanupReport.Items)
                    cleanupProgress?.Report(CloneCleanupItem(item));
            }

            foreach (var connector in application.Connectors.ToList())
                sheet.Connectors.Remove(connector);

            foreach (var group in application.Groups)
                group.ContainedNodes.Clear();

            if (removeDockerResources && cleanupReport.AllResolved)
            {
                foreach (ConnectableItemViewModel item in application.Nodes
                             .Cast<ConnectableItemViewModel>()
                             .Concat(application.Groups))
                {
                    sheet.ForgetSynchronizationBinding(item);
                }
            }

            foreach (var node in application.Nodes.ToList())
            {
                if (sheet.Nodes.Remove(node))
                {
                    try
                    {
                        node.Dispose();
                    }
                    catch (Exception ex)
                    {
                        AppLog.Warning($"Stack template 다이어그램 노드 정리 실패: {node.Name}", ex);
                    }
                }
            }

            foreach (var group in application.Groups.ToList())
                sheet.Groups.Remove(group);

            if (!removeDockerResources)
            {
                sheet.UpdateGroupLayering();
                cleanupReport.CompletedAtUtc = DateTimeOffset.UtcNow;
                return cleanupReport;
            }

            bool projectRemoved = await TryRemoveComposeProjectAsync(application, sheet);
            foreach (StackTemplateCleanupItemResult item in cleanupReport.Items)
            {
                if (!item.AttemptAutomatically)
                    continue;

                item.AttemptedAtUtc = DateTimeOffset.UtcNow;
                try
                {
                    using var cleanupTimeout =
                        new CancellationTokenSource(DockerConnectionTiming.CleanupTimeout);
                    await RemoveCleanupItemAsync(
                        item,
                        application.OperationId,
                        cleanupTimeout.Token);
                    item.Outcome = StackTemplateCleanupOutcome.Removed;
                    item.Message = $"{GetCleanupResourceKindText(item.ResourceKind)}을(를) 삭제했습니다.";
                }
                catch (OperationCanceledException)
                {
                    item.Outcome = StackTemplateCleanupOutcome.Failed;
                    item.Message =
                        $"{GetCleanupResourceKindText(item.ResourceKind)} 정리 제한 시간을 초과했습니다.";
                    AppLog.Warning(
                        $"Stack template {GetCleanupResourceKindText(item.ResourceKind)} 롤백 시간 초과: " +
                        $"{GetCleanupDisplayName(item)}");
                }
                catch (Exception ex) when (DockerErrorClassifier.IsNotFound(ex))
                {
                    bool removedByCompose = projectRemoved &&
                        item.ResourceKind is StackTemplateDeploymentResourceKind.Container or
                            StackTemplateDeploymentResourceKind.Network;
                    item.Outcome = removedByCompose
                        ? StackTemplateCleanupOutcome.Removed
                        : StackTemplateCleanupOutcome.AlreadyAbsent;
                    item.Message = removedByCompose
                        ? "Compose 프로젝트 정리 후 리소스가 없는 것을 확인했습니다."
                        : $"{GetCleanupResourceKindText(item.ResourceKind)}이(가) 이미 없습니다.";
                    AppLog.Info(
                        $"Stack template {GetCleanupResourceKindText(item.ResourceKind)}이(가) 이미 정리되었습니다: " +
                        $"{GetCleanupDisplayName(item)}");
                }
                catch (StackTemplateCleanupOwnershipException ex)
                {
                    item.Outcome = StackTemplateCleanupOutcome.Blocked;
                    item.Message = ex.Message;
                    AppLog.Warning(
                        $"Stack template {GetCleanupResourceKindText(item.ResourceKind)} 소유권 확인 실패: " +
                        $"{GetCleanupDisplayName(item)}");
                }
                catch (Exception ex)
                {
                    item.Outcome = DockerErrorClassifier.IsConflict(ex)
                        ? StackTemplateCleanupOutcome.Blocked
                        : StackTemplateCleanupOutcome.Failed;
                    item.Message = ex.GetBaseException().Message;
                    AppLog.Warning(
                        $"Stack template {GetCleanupResourceKindText(item.ResourceKind)} 롤백 실패: " +
                        $"{GetCleanupDisplayName(item)}",
                        ex);
                }

                cleanupProgress?.Report(CloneCleanupItem(item));
            }

            sheet.UpdateGroupLayering();
            cleanupReport.CompletedAtUtc = DateTimeOffset.UtcNow;
            return cleanupReport;
        }

        private async Task RemoveCleanupItemAsync(
            StackTemplateCleanupItemResult item,
            string operationId,
            CancellationToken cancellationToken)
        {
            await EnsureCleanupOwnershipAsync(item, operationId, cancellationToken);

            switch (item.ResourceKind)
            {
                case StackTemplateDeploymentResourceKind.Container:
                    await _dockerService.RemoveContainerAsync(item.ResourceId, cancellationToken);
                    break;
                case StackTemplateDeploymentResourceKind.Volume:
                    await _dockerService.RemoveVolumeAsync(
                        item.ResourceId,
                        cancellationToken: cancellationToken);
                    break;
                case StackTemplateDeploymentResourceKind.Network:
                    await _dockerService.RemoveNetworkAsync(item.ResourceId, cancellationToken);
                    break;
                default:
                    throw new InvalidOperationException($"지원하지 않는 롤백 리소스 종류입니다: {item.ResourceKind}");
            }
        }

        private async Task EnsureCleanupOwnershipAsync(
            StackTemplateCleanupItemResult item,
            string operationId,
            CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(operationId) ||
                string.IsNullOrWhiteSpace(item.OwnershipResourceKey))
            {
                throw new StackTemplateCleanupOwnershipException(
                    "이 배포에서 생성한 리소스임을 확인할 소유권 정보가 없어 자동 삭제하지 않았습니다.");
            }

            IDictionary<string, string>? labels = item.ResourceKind switch
            {
                StackTemplateDeploymentResourceKind.Container =>
                    (await _dockerService.InspectContainerAsync(
                        item.ResourceId,
                        cancellationToken)).Config?.Labels,
                StackTemplateDeploymentResourceKind.Volume =>
                    (await _dockerService.InspectVolumeAsync(
                        item.ResourceId,
                        cancellationToken)).Labels,
                StackTemplateDeploymentResourceKind.Network =>
                    (await _dockerService.InspectNetworkAsync(
                        item.ResourceId,
                        cancellationToken)).Labels,
                _ => null
            };

            bool matches = labels != null &&
                           labels.TryGetValue(
                               ResidualCleanupOwnership.OperationLabelKey,
                               out string? actualOperationId) &&
                           string.Equals(
                               actualOperationId,
                               operationId,
                               StringComparison.Ordinal) &&
                           labels.TryGetValue(
                               "com.dockerdiagram.resource",
                               out string? actualResourceKey) &&
                           string.Equals(
                               actualResourceKey,
                               item.OwnershipResourceKey,
                               StringComparison.OrdinalIgnoreCase) &&
                           labels.TryGetValue(
                               "com.dockerdiagram.resource-type",
                               out string? actualResourceType) &&
                           string.Equals(
                               actualResourceType,
                               GetCreationResourceType(item.ResourceKind),
                               StringComparison.OrdinalIgnoreCase);
            if (!matches)
            {
                throw new StackTemplateCleanupOwnershipException(
                    "현재 리소스의 소유권 라벨이 원래 스택 배포와 일치하지 않아 삭제하지 않았습니다.");
            }
        }

        private sealed class StackTemplateCleanupOwnershipException : InvalidOperationException
        {
            public StackTemplateCleanupOwnershipException(string message)
                : base(message)
            {
            }
        }

        private static ResidualCleanupOperation? CreateResidualCleanupOperation(
            StackTemplateApplication application,
            SheetViewModel sheet,
            StackTemplateCleanupReport cleanupReport,
            string initialFailureMessage)
        {
            List<ResidualCleanupTarget> failedTargets = cleanupReport.Items
                .Where(item => item.RequiresUserAction)
                .Select(item => CreateFailedCleanupTarget(item, application.OperationId))
                .ToList();
            if (failedTargets.Count == 0) return null;

            DateTimeOffset now = DateTimeOffset.UtcNow;
            return new ResidualCleanupOperation
            {
                OperationId = application.OperationId,
                Origin = ResidualCleanupOrigin.StackTemplateDeployment,
                Description = CreateCleanupDescription(application),
                InitialFailureMessage = initialFailureMessage,
                CreatedAtUtc = now,
                UpdatedAtUtc = now,
                ConnectionProfileId = sheet.Profile.ProfileId,
                ConnectionIdentity = ResidualCleanupConnectionIdentity.Create(sheet.Profile),
                ConnectionName = sheet.Profile.Name,
                ConnectionType = sheet.Profile.Type,
                RuntimeKind = sheet.Profile.RuntimeKind,
                SheetTitle = sheet.Title,
                Targets = failedTargets
            };
        }

        private static ResidualCleanupTarget CreateFailedCleanupTarget(
            StackTemplateCleanupItemResult item,
            string operationId) =>
            new()
            {
                ResourceKind = item.ResourceKind switch
                {
                    StackTemplateDeploymentResourceKind.Container => ResidualCleanupResourceKind.Container,
                    StackTemplateDeploymentResourceKind.Volume => ResidualCleanupResourceKind.Volume,
                    StackTemplateDeploymentResourceKind.Network => ResidualCleanupResourceKind.Network,
                    _ => throw new InvalidOperationException(
                        $"지원하지 않는 잔여 리소스 종류입니다: {item.ResourceKind}")
                },
                ResourceId = item.ResourceId,
                ResourceName = item.ResourceName,
                CleanupOrder = item.CleanupOrder,
                CreatedByOperation = true,
                OwnershipLabelKey = string.IsNullOrWhiteSpace(operationId)
                    ? string.Empty
                    : ResidualCleanupOwnership.OperationLabelKey,
                OwnershipLabelValue = operationId,
                OwnershipResourceKey = item.OwnershipResourceKey,
                RequiresOwnershipVerification = item.RequiresOwnershipVerification,
                State = item.Outcome switch
                {
                    StackTemplateCleanupOutcome.Pending => ResidualCleanupState.Pending,
                    StackTemplateCleanupOutcome.Blocked => ResidualCleanupState.Blocked,
                    _ => ResidualCleanupState.Failed
                },
                AttemptCount = item.Outcome == StackTemplateCleanupOutcome.Pending ? 0 : 1,
                LastError = item.Message,
                LastAttemptedAtUtc = item.Outcome == StackTemplateCleanupOutcome.Pending
                    ? null
                    : item.AttemptedAtUtc
            };

        private static void AddUncertainCleanupItems(
            StackTemplateCleanupReport cleanupReport,
            StackTemplateApplication application,
            StackTemplateDeploymentResourceKind resourceKind,
            ref int cleanupOrder)
        {
            foreach (StackTemplateResourceCreationIntent intent in application.CreationIntents
                         .Where(intent =>
                             intent.ResourceKind == resourceKind &&
                             intent.State == StackTemplateResourceCreationState.Uncertain)
                         .Reverse())
            {
                bool alreadyTracked = cleanupReport.Items.Any(item =>
                    item.ResourceKind == resourceKind &&
                    ((!string.IsNullOrWhiteSpace(intent.ResourceId) &&
                      item.ResourceId.Equals(intent.ResourceId, StringComparison.OrdinalIgnoreCase)) ||
                     (!string.IsNullOrWhiteSpace(intent.ResourceName) &&
                      item.ResourceName.Equals(intent.ResourceName, StringComparison.OrdinalIgnoreCase))));
                if (alreadyTracked)
                    continue;

                cleanupReport.Items.Add(CreatePendingCleanupItem(
                    resourceKind,
                    intent.ResourceId,
                    intent.ResourceName,
                    ++cleanupOrder,
                    attemptAutomatically: false,
                    ownershipResourceKey: intent.ResourceKey));
            }
        }

        private static string GetTrackedResourceName(
            StackTemplateApplication application,
            StackTemplateDeploymentResourceKind resourceKind,
            string resourceId,
            string fallbackName)
        {
            string? trackedName = application.CreationIntents
                .Where(intent => intent.ResourceKind == resourceKind)
                .FirstOrDefault(intent =>
                    intent.ResourceId.Equals(resourceId, StringComparison.OrdinalIgnoreCase))
                ?.ResourceName;
            return string.IsNullOrWhiteSpace(trackedName) ? fallbackName : trackedName;
        }

        private static string GetTrackedResourceKey(
            StackTemplateApplication application,
            StackTemplateDeploymentResourceKind resourceKind,
            string resourceId) =>
            application.CreationIntents
                .Where(intent => intent.ResourceKind == resourceKind)
                .FirstOrDefault(intent =>
                    intent.ResourceId.Equals(resourceId, StringComparison.OrdinalIgnoreCase))
                ?.ResourceKey ?? string.Empty;

        private static StackTemplateCleanupItemResult CreatePendingCleanupItem(
            StackTemplateDeploymentResourceKind resourceKind,
            string resourceId,
            string resourceName,
            int cleanupOrder,
            bool attemptAutomatically = true,
            string ownershipResourceKey = "") =>
            new()
            {
                ResourceKind = resourceKind,
                ResourceId = resourceId,
                ResourceName = resourceName,
                OwnershipResourceKey = ownershipResourceKey,
                CleanupOrder = cleanupOrder,
                Outcome = StackTemplateCleanupOutcome.Pending,
                Message = attemptAutomatically
                    ? "정리 대기 중"
                    : "생성 여부를 확인하지 못했습니다. 소유권 확인 후 다시 정리해야 합니다.",
                AttemptAutomatically = attemptAutomatically
            };

        private static StackTemplateCleanupItemResult CloneCleanupItem(
            StackTemplateCleanupItemResult item) =>
            new()
            {
                ItemId = item.ItemId,
                ResourceKind = item.ResourceKind,
                ResourceId = item.ResourceId,
                ResourceName = item.ResourceName,
                OwnershipResourceKey = item.OwnershipResourceKey,
                CleanupOrder = item.CleanupOrder,
                Outcome = item.Outcome,
                Message = item.Message,
                AttemptedAtUtc = item.AttemptedAtUtc,
                AttemptAutomatically = item.AttemptAutomatically
            };

        private static string GetCleanupDisplayName(StackTemplateCleanupItemResult item) =>
            string.IsNullOrWhiteSpace(item.ResourceName) ? item.ResourceId : item.ResourceName;

        private static string GetCleanupResourceKindText(StackTemplateDeploymentResourceKind resourceKind) =>
            resourceKind switch
            {
                StackTemplateDeploymentResourceKind.Container => "컨테이너",
                StackTemplateDeploymentResourceKind.Volume => "볼륨",
                StackTemplateDeploymentResourceKind.Network => "네트워크",
                _ => "리소스"
            };

        private static string CreateCleanupSummary(StackTemplateCleanupReport report) =>
            report.TotalCount == 0
                ? "정리할 Docker 리소스가 없습니다."
                : $"롤백 {report.TotalCount}개 · 삭제 {report.RemovedCount}개 · " +
                  $"이미 없음 {report.AlreadyAbsentCount}개 · 차단 {report.BlockedCount}개 · " +
                  $"실패 {report.FailedCount}개 · 확인 필요 {report.PendingCount}개";

        private static string CreateCleanupDescription(StackTemplateApplication application)
        {
            string template = string.IsNullOrWhiteSpace(application.TemplateName)
                ? "Stack template"
                : $"Stack template '{application.TemplateName}'";
            return string.IsNullOrWhiteSpace(application.ProjectName)
                ? $"{template} 리소스 정리"
                : $"{template} 프로젝트 '{application.ProjectName}' 리소스 정리";
        }

        private static void AllocateHostPorts(
            StackTemplateDefinition template,
            StackTemplateDeploymentOptions options,
            Dictionary<string, string> values,
            List<StackTemplateContainerDefinition> containerDefinitions,
            HashSet<string> usedPorts)
        {
            var hostPortVariableKeys = GetHostPortVariableKeys(containerDefinitions);
            foreach (var variable in template.Variables.Where(variable => hostPortVariableKeys.Contains(variable.Key)))
            {
                if (!values.TryGetValue(variable.Key, out string? value) ||
                    !int.TryParse(value, out int desiredPort) ||
                    desiredPort is < 1 or > 65535)
                {
                    continue;
                }

                string desired = desiredPort.ToString(System.Globalization.CultureInfo.InvariantCulture);
                if (usedPorts.Add(desired))
                {
                    continue;
                }

                int availablePort = FindAvailablePort(desiredPort, usedPorts);
                string adjusted = availablePort.ToString(System.Globalization.CultureInfo.InvariantCulture);
                values[variable.Key] = adjusted;
                options.Variables[variable.Key] = adjusted;
                usedPorts.Add(adjusted);
            }
        }

        private async Task<string> AssignProjectNameAndValidateAsync(
            StackTemplateDefinition template,
            StackTemplateDeploymentOptions options,
            SheetViewModel sheet,
            Dictionary<string, string> values,
            IReadOnlyCollection<StackTemplateNetworkDefinition> networkDefinitions,
            IReadOnlyCollection<StackTemplateVolumeDefinition> volumeDefinitions,
            List<StackTemplateContainerDefinition> containerDefinitions,
            CancellationToken cancellationToken)
        {
            foreach (var variable in template.Variables)
            {
                values.TryGetValue(variable.Key, out string? value);
                if (variable.Required && string.IsNullOrWhiteSpace(value))
                    throw new InvalidOperationException($"'{variable.Label}' 값을 입력해 주세요.");

                if (variable.Type.Equals("port", StringComparison.OrdinalIgnoreCase) &&
                    (!int.TryParse(value, out int port) || port is < 1 or > 65535))
                {
                    throw new InvalidOperationException($"'{variable.Label}' 포트는 1~65535 사이여야 합니다.");
                }
            }

            List<DockerContainer> existingContainers = [];
            List<DockerVolume> existingVolumes = [];
            List<DockerNetworkGroup> existingNetworks = [];
            if (options.DeployToDocker)
            {
                if (containerDefinitions.Count == 0)
                    throw new InvalidOperationException("Compose 프로젝트에 활성화된 서비스가 하나 이상 필요합니다.");

                existingContainers = await _dockerService.GetContainersAsync(cancellationToken);
                existingVolumes = await _dockerService.GetVolumesAsync(cancellationToken);
                existingNetworks = await _dockerService.GetNetworksAsync(cancellationToken);
            }

            var projectNames = sheet.Nodes.Select(node => node.ComposeProjectName)
                .Concat(existingContainers.Select(container => container.ComposeProjectName))
                .Concat(existingVolumes.Select(volume => volume.ComposeProjectName))
                .Concat(existingNetworks.Select(network => network.ComposeProjectName))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var containerNames = sheet.Nodes
                .Where(node => node.Type == NodeType.Container)
                .Select(node => node.Name)
                .Concat(existingContainers.Select(container => container.Name.TrimStart('/')))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var volumeNames = sheet.Nodes
                .Where(node => node.Type == NodeType.Volume)
                .Select(node => node.EffectiveVolumeName)
                .Concat(existingVolumes.Select(volume => volume.Name))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var networkNames = sheet.Groups
                .Where(group => group.Type == GroupType.Network)
                .Select(group => group.DockerNetworkName)
                .Concat(existingNetworks.Select(network => network.Name))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var occupiedPorts = GetDiagramHostPorts(sheet);
            occupiedPorts.UnionWith(GetPublishedDockerPorts(existingContainers));
            AllocateHostPorts(template, options, values, containerDefinitions,
                new HashSet<string>(occupiedPorts, StringComparer.OrdinalIgnoreCase));

            string baseName = values["PROJECT"];
            for (int number = 1; number <= 9999; number++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string candidate = number == 1 ? baseName : $"{baseName}-{number}";
                if (projectNames.Contains(candidate))
                    continue;

                values["PROJECT"] = candidate;
                var requestedContainers = containerDefinitions.Select(item => Resolve(item.Name, values)).ToList();
                var requestedVolumes = volumeDefinitions.Select(item => Resolve(item.Name, values)).ToList();
                var requestedNetworks = networkDefinitions.Select(item => Resolve(item.Name, values)).ToList();
                if (requestedContainers.Any(containerNames.Contains) ||
                    requestedVolumes.Any(volumeNames.Contains) ||
                    requestedNetworks.Any(networkNames.Contains))
                {
                    continue;
                }

                EnsureUnique(requestedContainers, "컨테이너 이름");
                EnsureUnique(requestedVolumes, "볼륨 이름");
                EnsureUnique(requestedNetworks, "네트워크 이름");
                var requestedPorts = containerDefinitions
                    .SelectMany(item => item.Ports)
                    .Select(port => ExtractHostPort(Resolve(port, values)))
                    .Where(port => !string.IsNullOrWhiteSpace(port))
                    .ToList();
                EnsureUnique(requestedPorts, "호스트 포트");
                ThrowOnConflict(requestedPorts, occupiedPorts, "호스트 포트");
                return candidate;
            }

            throw new InvalidOperationException($"'{baseName}'에 사용할 수 있는 프로젝트 이름을 찾지 못했습니다.");
        }


        private static HashSet<string> GetSensitiveVariableKeys(StackTemplateDefinition template)
        {
            return template.Variables
                .Where(variable => variable.Type.Equals("password", StringComparison.OrdinalIgnoreCase))
                .Select(variable => variable.Key)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        }

        private static List<string> BuildEnvironment(
            IReadOnlyDictionary<string, string> environment,
            IReadOnlyDictionary<string, string> values,
            ISet<string> sensitiveVariableKeys,
            bool maskSensitive)
        {
            var result = new List<string>();

            foreach (var item in environment)
            {
                string resolvedValue = Resolve(item.Value, values);
                if (maskSensitive &&
                    (ContainsSensitivePlaceholder(item.Value, sensitiveVariableKeys) ||
                     LooksSensitiveEnvironmentName(item.Key)))
                {
                    resolvedValue = "<secret>";
                }

                result.Add($"{item.Key}={resolvedValue}");
            }

            return result;
        }

        private static bool ContainsSensitivePlaceholder(string value, ISet<string> sensitiveVariableKeys)
        {
            if (sensitiveVariableKeys.Count == 0 || string.IsNullOrWhiteSpace(value))
                return false;

            return PlaceholderRegex.Matches(value)
                .Any(match => sensitiveVariableKeys.Contains(match.Groups[1].Value));
        }

        private static bool LooksSensitiveEnvironmentName(string name)
        {
            return name.Contains("PASSWORD", StringComparison.OrdinalIgnoreCase) ||
                   name.Contains("SECRET", StringComparison.OrdinalIgnoreCase) ||
                   name.Contains("TOKEN", StringComparison.OrdinalIgnoreCase);
        }

        private static HashSet<string> GetHostPortVariableKeys(
            IReadOnlyCollection<StackTemplateContainerDefinition> containerDefinitions)
        {
            var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var portMapping in containerDefinitions.SelectMany(container => container.Ports))
            {
                string hostPart = ExtractHostPort(portMapping);
                if (string.IsNullOrWhiteSpace(hostPart))
                    continue;

                foreach (Match match in PlaceholderRegex.Matches(hostPart))
                    keys.Add(match.Groups[1].Value);
            }

            return keys;
        }

        private static HashSet<string> GetDiagramHostPorts(SheetViewModel sheet)
        {
            return sheet.Nodes
                .Where(node => node.Type == NodeType.Container)
                .SelectMany(node => node.PortBindings)
                .Select(ExtractHostPort)
                .Where(port => !string.IsNullOrWhiteSpace(port))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        }

        private static HashSet<string> GetPublishedDockerPorts(IEnumerable<DockerContainer> containers)
        {
            return containers
                .SelectMany(container => PublishedPortRegex().Matches(container.Ports ?? string.Empty)
                    .Select(match => match.Groups[1].Value))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        }

        private static string ExtractHostPort(string portMapping)
        {
            if (string.IsNullOrWhiteSpace(portMapping))
                return string.Empty;

            string mapping = portMapping.Trim();
            int slashIndex = mapping.IndexOf('/');
            if (slashIndex >= 0)
                mapping = mapping[..slashIndex];

            string[] parts = mapping.Split(':', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts.Length < 2)
                return string.Empty;

            return parts[^2];
        }

        private static int FindAvailablePort(int preferredPort, HashSet<string> usedPorts)
        {
            for (int port = Math.Max(1, preferredPort); port <= 65535; port++)
            {
                if (!usedPorts.Contains(port.ToString(System.Globalization.CultureInfo.InvariantCulture)))
                    return port;
            }

            for (int port = 1024; port < Math.Max(1024, preferredPort); port++)
            {
                if (!usedPorts.Contains(port.ToString(System.Globalization.CultureInfo.InvariantCulture)))
                    return port;
            }

            throw new InvalidOperationException("사용 가능한 호스트 포트를 찾지 못했습니다.");
        }

        private static Dictionary<string, string> BuildValues(
            StackTemplateDefinition template,
            StackTemplateDeploymentOptions options)
        {
            string projectName = NormalizeProjectName(options.ProjectName);
            if (string.IsNullOrWhiteSpace(projectName))
                throw new InvalidOperationException("프로젝트 이름을 입력해 주세요.");

            options.ProjectName = projectName;
            var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["PROJECT"] = projectName
            };

            foreach (var variable in template.Variables)
            {
                values[variable.Key] = options.Variables.TryGetValue(variable.Key, out string? value)
                    ? value.Trim()
                    : variable.DefaultValue;
            }

            return values;
        }

        private static string Resolve(string? value, IReadOnlyDictionary<string, string> values)
        {
            if (string.IsNullOrEmpty(value)) return string.Empty;

            string resolved = value;
            for (int depth = 0; depth < 10; depth++)
            {
                string next = PlaceholderRegex.Replace(resolved, match =>
                {
                    string key = match.Groups[1].Value;
                    if (!values.TryGetValue(key, out string? replacement))
                        throw new InvalidOperationException($"템플릿 변수 '{key}'가 정의되어 있지 않습니다.");
                    return replacement;
                });

                if (next == resolved) return next;
                resolved = next;
            }

            throw new InvalidOperationException("템플릿 변수 치환이 순환 참조로 끝나지 않았습니다.");
        }

        private static bool IsEnabled(
            string key,
            string enabledWhen,
            Dictionary<string, string> values)
        {
            if (string.IsNullOrWhiteSpace(enabledWhen)) return true;
            return values.TryGetValue(enabledWhen, out string? value) &&
                   bool.TryParse(value, out bool enabled) &&
                   enabled;
        }

        private static string NormalizeProjectName(string value)
        {
            string normalized = InvalidProjectNameCharacterRegex()
                .Replace(value.Trim().ToLowerInvariant(), "-");
            return normalized.Trim('-', '_');
        }

        private static Dictionary<string, string> CreateTemplateLabels(
            StackTemplateDefinition template,
            string projectName,
            string resourceName,
            string resourceType,
            string operationId,
            string sheetId,
            string bindingId,
            IEnumerable<string>? dependsOn = null)
        {
            var labels = new Dictionary<string, string>
            {
                ["com.dockerdiagram.managed"] = "true",
                ["com.dockerdiagram.template"] = template.Id,
                ["com.dockerdiagram.project"] = projectName,
                ["com.dockerdiagram.resource"] = resourceName,
                ["com.dockerdiagram.resource-type"] = resourceType,
                ["com.dockerdiagram.sheet"] = sheetId,
                ["com.dockerdiagram.binding"] = bindingId,
                [ResidualCleanupOwnership.OperationLabelKey] = operationId
            };

            string dependsOnValue = string.Join(",", dependsOn ?? Enumerable.Empty<string>());
            if (!string.IsNullOrWhiteSpace(dependsOnValue))
                labels["com.dockerdiagram.depends_on"] = dependsOnValue;

            return labels;
        }

        private static void EnsureUnique(IEnumerable<string> values, string label)
        {
            var duplicate = values
                .GroupBy(value => value, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault(group => group.Count() > 1);
            if (duplicate != null)
                throw new InvalidOperationException($"{label} '{duplicate.Key}' 값이 템플릿 안에서 중복됩니다.");
        }

        private static void ThrowOnConflict(
            IEnumerable<string> candidates,
            ISet<string> existing,
            string label)
        {
            string? conflict = candidates.FirstOrDefault(existing.Contains);
            if (!string.IsNullOrWhiteSpace(conflict))
                throw new InvalidOperationException($"{label} '{conflict}'이(가) 이미 존재합니다.");
        }

        private static List<StackTemplateContainerDefinition> GetContainerCreationOrder(
            List<StackTemplateContainerDefinition> containers,
            IReadOnlyCollection<StackTemplateDependencyDefinition> dependencies)
        {
            var byKey = containers.ToDictionary(item => item.Key, StringComparer.OrdinalIgnoreCase);
            var inDegree = containers.ToDictionary(item => item.Key, _ => 0, StringComparer.OrdinalIgnoreCase);
            var dependents = containers.ToDictionary(
                item => item.Key,
                _ => new List<string>(),
                StringComparer.OrdinalIgnoreCase);

            foreach (var dependency in dependencies)
            {
                if (!byKey.ContainsKey(dependency.Source) || !byKey.ContainsKey(dependency.Target))
                    continue;

                inDegree[dependency.Source]++;
                dependents[dependency.Target].Add(dependency.Source);
            }

            var queue = new Queue<string>(
                containers.Where(item => inDegree[item.Key] == 0).Select(item => item.Key));
            var ordered = new List<StackTemplateContainerDefinition>();

            while (queue.Count > 0)
            {
                string key = queue.Dequeue();
                ordered.Add(byKey[key]);

                foreach (string dependent in dependents[key])
                {
                    inDegree[dependent]--;
                    if (inDegree[dependent] == 0)
                        queue.Enqueue(dependent);
                }
            }

            if (ordered.Count != containers.Count)
                throw new InvalidOperationException("템플릿 컨테이너 의존성에 순환이 있습니다.");

            return ordered;
        }

        [GeneratedRegex(@"\$\{([A-Z0-9_]+)\}", RegexOptions.IgnoreCase | RegexOptions.Compiled, "ko-KR")]
        private static partial Regex MyRegex();

        [GeneratedRegex(@"(?<!\d)(\d+)->", RegexOptions.CultureInvariant)]
        private static partial Regex PublishedPortRegex();

        [GeneratedRegex(@"[^a-z0-9_-]+", RegexOptions.CultureInvariant)]
        private static partial Regex InvalidProjectNameCharacterRegex();
    }
}
