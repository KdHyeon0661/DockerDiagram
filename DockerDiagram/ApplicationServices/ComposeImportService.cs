using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using DockerDiagram.Common;
using DockerDiagram.Contracts;
using DockerDiagram.Diagram;
using DockerDiagram.Models;
using DockerDiagram.ViewModels;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace DockerDiagram.ApplicationServices
{
    /// <summary>
    /// 외부의 docker-compose.yml 파일을 읽어와 다이어그램 화면(Sheet)으로 시각화하고,
    /// 사용자의 선택에 따라 실제 도커 엔진에 배포(docker compose up)까지 수행하는 정적 서비스 클래스입니다.
    /// </summary>
    public static class ComposeImportService
    {
        /// <summary>
        /// 사용자에게 다이얼로그를 띄워 YAML 파일을 선택받고, 이를 분석하여 새로운 시트를 생성합니다.
        /// </summary>
        public static async Task ImportFromCompose(
            MainViewModel mainVm,
            IContainerService containerService,
            IVolumeService volumeService,
            INetworkService networkService,
            IDialogService dialogService,
            IComposeService composeService,
            CancellationToken cancellationToken = default)
        {
            string? selectedFileName = dialogService.ShowOpenFileDialog(
                "Docker Compose File (*.yml;*.yaml)|*.yml;*.yaml|All Files (*.*)|*.*",
                "Import from Docker Compose");

            if (string.IsNullOrEmpty(selectedFileName)) return;

            SheetViewModel? pendingSheet = null;
            bool sheetTransferred = false;
            try
            {
                selectedFileName = Path.GetFullPath(selectedFileName);
                string yamlContent = await File.ReadAllTextAsync(selectedFileName, cancellationToken);

                // YamlDotNet을 사용하여 YAML 문자열을 C# 객체(ComposeFileModel)로 역직렬화(Deserialize)
                var deserializer = new DeserializerBuilder()
                    .WithNamingConvention(UnderscoredNamingConvention.Instance) // container_name -> ContainerName 자동 변환
                    .IgnoreUnmatchedProperties() // 모델에 없는 속성은 무시하여 에러 방지
                    .Build();

                var composeData = deserializer.Deserialize<ComposeFileModel>(yamlContent);
                var rawComposeRoot = ComposeYamlHelper.ParseMapping(yamlContent);

                if (composeData == null || composeData.Services == null || composeData.Services.Count == 0)
                {
                    dialogService.ShowMessage("유효한 Compose 파일이 아니거나 Service가 없습니다.");
                    return;
                }

                // 탭(Sheet) 이름을 Compose 파일명으로 설정하여 시각적 인지 향상
                string sheetName = $"Compose ({Path.GetFileName(selectedFileName)})";

                // 현재 활성 시트의 연결 프로필과 Docker 서비스를 사용합니다.
                ConnectionProfile targetProfile;
                IDockerService targetDockerService;

                if (mainVm.ActiveSheet != null)
                {
                    // 현재 보고 있는 탭이 있다면 그 탭의 접속 정보(로컬이든 SSH든)를 그대로 사용
                    targetProfile = mainVm.ActiveSheet.Profile;
                    targetDockerService = mainVm.ActiveSheet.DockerService;
                }
                else
                {
                    // 열려있는 탭이 하나도 없을 때만 기본 로컬 환경으로 폴백(Fallback)
                    targetProfile = new ConnectionProfile { Name = "Local PC", Type = EndpointType.Local };
                    targetDockerService = (IDockerService)containerService; // 주입받은 기본 로컬 서비스
                }

                string composeWorkingDirectory = Path.GetDirectoryName(selectedFileName) ?? string.Empty;
                pendingSheet = new SheetViewModel(sheetName, targetProfile, targetDockerService, dialogService)
                {
                    ComposeRawYaml = yamlContent,
                    ComposeSourceDirectory = composeWorkingDirectory,
                    FitItemsOnFirstView = true,
                    IsRuntimeUnavailable = mainVm.ActiveSheet?.IsRuntimeUnavailable ?? false,
                    RuntimeStatusMessage = mainVm.ActiveSheet?.RuntimeStatusMessage ?? string.Empty
                };
                SheetViewModel newSheet = pendingSheet;
                string layoutInstanceId = Guid.NewGuid().ToString("N");
                string designProjectName = composeData.Name?.Trim() ?? string.Empty;
                string designIdentity = designProjectName.Length == 0 ? string.Empty :
                    DockerComposeProject.CreateIdentityKey(
                        "Compose", designProjectName, composeWorkingDirectory, selectedFileName);
                // =================================================================

                var currentContainerSvc = (IContainerService)targetDockerService;
                var currentVolumeSvc = (IVolumeService)targetDockerService;
                var currentNetworkSvc = (INetworkService)targetDockerService;

                var nodeMap = new Dictionary<string, NodeViewModel>();
                // =================================================================
                // 1단계: YAML의 Volumes와 Services를 분석하여 시각적 노드 객체 생성
                // =================================================================
                if (composeData.Volumes != null)
                {
                    foreach (var vol in composeData.Volumes)
                    {
                        nodeMap[vol.Key] = AddOwnedNode(
                            newSheet,
                            () =>
                            {
                                NodeViewModel node = DiagramNodeFactory.CreateVolume(
                                    currentContainerSvc,
                                    currentVolumeSvc,
                                    dialogService,
                                    vol.Key,
                                    0,
                                    0,
                                    isConnected: false);
                                node.Id = Guid.NewGuid().ToString();
                                node.Name = vol.Key;
                                node.ParentSheet = newSheet;
                                node.RuntimeKind = RuntimeKind.DockerEngine;
                                node.ResourceKind = RuntimeResourceKind.DockerVolume;
                                node.BindingState = RuntimeBindingState.Draft;
                                node.Width = NodeViewModel.StandardWidth;
                                node.Height = NodeViewModel.StandardHeight;
                                node.ComposeProjectName = designProjectName;
                                node.ComposeProjectIdentity = designIdentity;
                                node.ComposeLayoutInstanceId = layoutInstanceId;
                                return node;
                            });
                        ApplyComposeVolumeSettings(nodeMap[vol.Key], rawComposeRoot, vol.Key);
                    }
                }

                foreach (var svc in composeData.Services)
                {
                    var portBindings = ComposeYamlHelper.ToPortBindingList(svc.Value.Ports);
                    var envVars = ComposeYamlHelper.ToEnvironmentList(svc.Value.Environment);
                    var rawService = ComposeYamlHelper.GetServiceMap(rawComposeRoot, svc.Key);

                    nodeMap[svc.Key] = AddOwnedNode(
                        newSheet,
                        () =>
                        {
                            NodeViewModel node = DiagramNodeFactory.CreateContainer(
                                currentContainerSvc,
                                currentVolumeSvc,
                                dialogService);
                            node.Id = Guid.NewGuid().ToString();
                            node.Name = !string.IsNullOrEmpty(svc.Value.ContainerName) ? svc.Value.ContainerName : svc.Key;
                            node.ParentSheet = newSheet;
                            node.RuntimeKind = RuntimeKind.DockerEngine;
                            node.ResourceKind = RuntimeResourceKind.DockerContainer;
                            node.BindingState = RuntimeBindingState.Draft;
                            node.ImageName = svc.Value.Image ?? ComposeYamlHelper.GetBuildLabel(svc.Value.Build) ?? "unknown-image";
                            node.Width = NodeViewModel.StandardWidth;
                            node.Height = NodeViewModel.StandardHeight;
                            node.RestartPolicy = svc.Value.Restart ?? "no";
                            node.PortBindings = portBindings;
                            node.EnvironmentVariables = envVars;
                            node.ContainerCommand = ComposeYamlHelper.ReadContainerCommand(svc.Value.Command);
                            node.ContainerTty = ComposeYamlHelper.ReadContainerTty(rawService);
                            node.ContainerNetworkMode = ComposeYamlHelper.GetValue(rawService, "network_mode")?.ToString()
                                ?? string.Empty;
                            node.ComposeProjectName = designProjectName;
                            node.ComposeProjectIdentity = designIdentity;
                            node.ComposeLayoutInstanceId = layoutInstanceId;
                            node.ComposeServiceName = svc.Key;
                            node.ComposeRawServiceYaml = ComposeYamlHelper.GetServiceYaml(rawComposeRoot, svc.Key);
                            return node;
                        });
                }

                // =================================================================
                // 2단계: 네트워크 분류 및 의존성/볼륨 선 긋기 로직
                // =================================================================
                var visualGroupMap = new Dictionary<string, List<NodeViewModel>>();
                var dependencyMap = new Dictionary<string, List<string>>(StringComparer.Ordinal);

                if (composeData.Networks != null)
                {
                    foreach (var net in composeData.Networks.Keys)
                        visualGroupMap[net] = [];
                }

                foreach (var svc in composeData.Services)
                {
                    if (!nodeMap.TryGetValue(svc.Key, out var sourceContainer)) continue;

                    var serviceNetworks = ComposeYamlHelper.ToListOrMappingKeys(svc.Value.Networks);

                    if (serviceNetworks.Count > 0)
                    {
                        foreach (var netName in serviceNetworks)
                        {
                            if (!visualGroupMap.ContainsKey(netName)) visualGroupMap[netName] = [];
                            if (!visualGroupMap[netName].Contains(sourceContainer)) visualGroupMap[netName].Add(sourceContainer);

                            var networkOptions = ComposeYamlHelper.GetNetworkOptions(svc.Value.Networks, netName);
                            if (networkOptions.HasAnyOption)
                                sourceContainer.NetworkOptionsMap[netName] = networkOptions;
                            if (!string.IsNullOrWhiteSpace(networkOptions.StaticIPv4))
                                sourceContainer.NetworkIpMap[netName] = networkOptions.StaticIPv4;
                        }
                    }
                    else if (string.IsNullOrWhiteSpace(sourceContainer.ContainerNetworkMode))
                    {
                        const string defaultNetworkName = "default";
                        if (!visualGroupMap.ContainsKey(defaultNetworkName))
                            visualGroupMap[defaultNetworkName] = [];
                        visualGroupMap[defaultNetworkName].Add(sourceContainer);
                    }
                    // 볼륨 마운트 선 연결
                    var composeMounts = ComposeYamlHelper.ToVolumeMounts(svc.Value.Volumes)
                        .Select(mount => new ContainerMountSpec
                        {
                            Kind = mount.Kind,
                            Source = mount.Source,
                            Target = mount.Target,
                            ReadOnly = mount.ReadOnly,
                            BindPropagation = mount.BindPropagation,
                            VolumeNoCopy = mount.VolumeNoCopy,
                            TmpfsSizeBytes = mount.TmpfsSizeBytes,
                            TmpfsMode = mount.TmpfsMode
                        })
                        .Concat(ComposeYamlHelper.ToTmpfsMounts(svc.Value.Tmpfs))
                        .ToList();
                    newSheet.SynchronizeContainerMounts(sourceContainer, composeMounts);

                    // 의존성(depends_on) 선 연결
                    var dependsOn = ComposeYamlHelper.ToListOrMappingKeys(svc.Value.DependsOn);
                    dependencyMap[svc.Key] = dependsOn;
                    if (dependsOn.Count > 0)
                    {
                        foreach (var dep in dependsOn)
                        {
                            if (nodeMap.TryGetValue(dep, out var targetContainer) && targetContainer.Type == NodeType.Container)
                            {
                                newSheet.Connectors.Add(new ConnectorViewModel(sourceContainer, targetContainer, PortDirection.Right, PortDirection.Left, dialogService)
                                {
                                    RelationType = RelationType.Dependency
                                });
                            }
                        }
                    }
                }

                // =================================================================
                // 3단계: depends_on 기반 상단 정렬 트리와 네트워크 영역 배치
                // =================================================================
                foreach (var kvp in visualGroupMap)
                {
                    string netName = kvp.Key;
                    var nodesInGroup = kvp.Value;

                    var groupVm = new GroupViewModel(50, 50, 220, 150, currentNetworkSvc, dialogService, netName, GroupType.Network)
                    {
                        Id = Guid.NewGuid().ToString(),
                        ComposeProjectName = designProjectName,
                        ComposeProjectIdentity = designIdentity,
                        ComposeLayoutInstanceId = layoutInstanceId,
                        ParentSheet = newSheet,
                        RuntimeKind = RuntimeKind.DockerEngine,
                        ResourceKind = RuntimeResourceKind.DockerNetwork,
                        BindingState = RuntimeBindingState.Draft,
                        IsDockerConnected = false
                    };
                    ApplyComposeNetworkSettings(groupVm, rawComposeRoot, netName);

                    newSheet.Groups.Add(groupVm);
                    foreach (NodeViewModel node in nodesInGroup.Distinct())
                    {
                        node.Network.MoveOptions(netName, groupVm.NetworkOptionsKey);
                        await groupVm.AddNodeAsync(node, isRestoring: true);
                    }
                }

                var serviceNodeMap = composeData.Services.Keys.ToDictionary(
                    serviceName => serviceName,
                    serviceName => nodeMap[serviceName],
                    StringComparer.Ordinal);
                ComposeDiagramLayoutService.Arrange(newSheet, serviceNodeMap, dependencyMap, 50, 50);

                // =================================================================
                // 4단계: 실제 도커 엔진에 배포(docker compose up)할지 묻는 프로세스
                // =================================================================
                bool isYes = false;
                if (newSheet.IsRuntimeUnavailable)
                {
                    dialogService.ShowInfo(
                        "Docker가 오프라인이므로 Compose 구성을 시트 설계로만 가져왔습니다.\n연결 후 시트 동기화로 반영하세요.",
                        "Compose 설계 가져오기 완료");
                }
                else
                {
                    isYes = dialogService.ShowConfirm(
                        $"[{sheetName}] 화면 구성을 완료했습니다.\n이 구성대로 실제 도커 엔진에 컨테이너들을 배포(실행)하시겠습니까?",
                        "실제 도커 배포");
                }

                if (isYes)
                {
                    var containerNodes = newSheet.Nodes.Where(n => n.Type == NodeType.Container).ToList();
                    foreach (var node in containerNodes) node.SetLifecycleState(RuntimeLifecycleState.Creating); // UI에 로딩 스피너 표시용

                    try
                    {
                        string composeProjectName = await composeService.ResolveProjectNameAsync(
                            selectedFileName, targetProfile, cancellationToken);
                        var containersBeforeDeployment = currentContainerSvc.GetContainersAsync(cancellationToken);
                        var volumesBeforeDeployment = currentVolumeSvc.GetVolumesAsync(cancellationToken);
                        var networksBeforeDeployment = currentNetworkSvc.GetNetworksAsync(cancellationToken);
                        await Task.WhenAll(containersBeforeDeployment, volumesBeforeDeployment, networksBeforeDeployment);
                        var existingContainers = containersBeforeDeployment.Result
                            .Where(container => container.ComposeProjectName == composeProjectName).ToArray();
                        bool updateExisting = existingContainers.Length != 0 &&
                            existingContainers.All(container => IsSameComposeSource(container, selectedFileName));
                        if (updateExisting)
                        {
                            if (!dialogService.ShowConfirm(
                                    $"기존 Compose 프로젝트 '{composeProjectName}'을(를) 이 파일의 설정으로 갱신하시겠습니까?\n설정이 달라진 서비스의 컨테이너는 중지되고 다시 생성될 수 있습니다.",
                                    "기존 Compose 프로젝트 갱신"))
                            {
                                foreach (var node in containerNodes) node.EndCreating();
                                mainVm.SheetManager.AddExistingSheet(newSheet);
                                mainVm.SheetManager.MarkAsModified();
                                sheetTransferred = true;
                                return;
                            }

                            var confirmedIds = existingContainers.Select(container => container.Id)
                                .ToHashSet(StringComparer.Ordinal);
                            var currentProject = (await currentContainerSvc.GetContainersAsync(cancellationToken))
                                .Where(container => container.ComposeProjectName == composeProjectName).ToArray();
                            if (!confirmedIds.SetEquals(currentProject.Select(container => container.Id)) ||
                                currentProject.Any(container => !IsSameComposeSource(container, selectedFileName)))
                            {
                                throw new InvalidOperationException(
                                    $"'{composeProjectName}' 프로젝트가 갱신 확인 중 변경되었습니다. Compose 파일을 다시 가져오세요.");
                            }
                        }
                        else if (existingContainers.Length != 0 ||
                                 volumesBeforeDeployment.Result.Any(volume => volume.ComposeProjectName == composeProjectName) ||
                                 networksBeforeDeployment.Result.Any(network => network.ComposeProjectName == composeProjectName))
                        {
                            throw new InvalidOperationException(
                                $"Docker에 '{composeProjectName}' 이름을 이미 사용 중인 리소스가 있습니다. 이 Compose 파일의 프로젝트로 확인할 수 없어 배포를 중단했습니다.");
                        }

                        if (!string.Equals(yamlContent, await File.ReadAllTextAsync(selectedFileName, cancellationToken),
                                StringComparison.Ordinal))
                            throw new InvalidOperationException("Compose 파일이 확인 중 변경되었습니다. 파일을 다시 가져오세요.");

                        var composeResult = await composeService.UpAsync(
                            selectedFileName,
                            composeProjectName,
                            targetProfile,
                            updateExisting,
                            cancellationToken);

                        foreach (var node in containerNodes) node.EndCreating();

                        if (composeResult.Success)
                        {
                            ComposeCommandResult projectList = await composeService.ListContainerIdsAsync(
                                selectedFileName, composeProjectName, targetProfile, cancellationToken);
                            if (!projectList.Success)
                                throw new InvalidOperationException(
                                    $"Compose 프로젝트의 컨테이너 목록을 확인하지 못했습니다 (종료 코드 {projectList.ExitCode}).");

                            var projectIds = projectList.StandardOutput
                                .Split(['\r', '\n'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                                .ToHashSet(StringComparer.Ordinal);
                            var containerSvc = (IContainerService)targetDockerService;
                            var allContainers = await containerSvc.GetContainersAsync(cancellationToken);
                            var projectContainers = allContainers
                                .Where(container => projectIds.Contains(container.Id) &&
                                    container.IsComposeManaged && !container.IsComposeOneOff &&
                                    container.ComposeProjectName == composeProjectName &&
                                    ComposeConfigContainsFile(container, selectedFileName))
                                .ToList();
                            if (projectContainers.Count == 0)
                                throw new InvalidOperationException(
                                    "배포는 완료되었지만 Compose 설정 파일과 일치하는 Docker 프로젝트를 확인하지 못했습니다.");
                            DockerContainer runtimeProject = projectContainers[0];
                            var allVolumes = await currentVolumeSvc.GetVolumesAsync(cancellationToken);
                            var allNetworks = await currentNetworkSvc.GetNetworksAsync(cancellationToken);
                            string identity = DockerComposeProject.CreateIdentityKey(
                                "Compose", composeProjectName, runtimeProject.ComposeWorkingDirectory,
                                runtimeProject.ComposeConfigFiles);
                            foreach (ConnectableItemViewModel item in newSheet.Nodes.Cast<ConnectableItemViewModel>().Concat(newSheet.Groups)
                                         .Where(item => item.ComposeLayoutInstanceId == layoutInstanceId))
                            {
                                item.ComposeProjectName = composeProjectName;
                                item.ComposeProjectIdentity = identity;
                            }

                            if (newSheet.Groups.FirstOrDefault(group =>
                                    group.Type == GroupType.Network &&
                                    string.Equals(group.Title, "default", StringComparison.Ordinal)) is GroupViewModel defaultNetwork)
                            {
                                defaultNetwork.ComposeNetworkName = $"{composeProjectName}_default";
                            }

                            var unmatched = new List<string>();
                            foreach (var node in containerNodes)
                            {
                                var matched = projectContainers
                                    .Where(container => string.Equals(container.ComposeServiceName,
                                        node.ComposeServiceName, StringComparison.Ordinal))
                                    .OrderBy(container => container.ComposeContainerNumber)
                                    .FirstOrDefault();

                                if (matched != null)
                                {
                                    node.ContainerId = matched.Id;
                                    node.RuntimeResourceId = matched.Id;
                                    node.RuntimeKind = RuntimeKind.DockerEngine;
                                    node.ResourceKind = RuntimeResourceKind.DockerContainer;
                                    node.BindingState = RuntimeBindingState.Bound;
                                    node.ResourceOwnership = DiagramResourceOwnership.ExternalReference;
                                    node.ResourceSyncState = DiagramResourceSyncState.Synchronized;
                                    node.HasEverApplied = true;
                                    node.LastSyncVerifiedAtUtc = DateTime.UtcNow;
                                    node.SetDockerConnection(true);
                                    node.ComposeProjectName = matched.ComposeProjectName;
                                    node.ComposeServiceName = matched.ComposeServiceName;
                                    node.ComposeContainerNumber = matched.ComposeContainerNumber;
                                    await node.RefreshDetailsAsync(
                                        cancellationToken: cancellationToken); // 실시간 상태(CPU, 메모리 등) 갱신
                                }
                                else
                                {
                                    unmatched.Add(node.ComposeServiceName);
                                }
                            }

                            foreach (NodeViewModel volumeNode in newSheet.Nodes.Where(node => node.Type == NodeType.Volume))
                            {
                                DockerVolume? matched = allVolumes.SingleOrDefault(volume =>
                                    (!string.IsNullOrWhiteSpace(composeProjectName) &&
                                     string.Equals(volume.ComposeProjectName, composeProjectName, StringComparison.Ordinal) &&
                                     string.Equals(volume.ComposeResourceName, volumeNode.Name, StringComparison.Ordinal)) ||
                                    (volumeNode.VolumeExternal &&
                                     string.Equals(volume.Name, volumeNode.EffectiveVolumeName, StringComparison.Ordinal)));
                                if (matched == null)
                                {
                                    unmatched.Add(volumeNode.Name);
                                    continue;
                                }

                                volumeNode.DockerVolumeName = matched.Name;
                                volumeNode.VolumeRuntimeVersion = matched.RuntimeVersion;
                                volumeNode.Driver = string.IsNullOrWhiteSpace(matched.Driver) ? "local" : matched.Driver;
                                volumeNode.VolumeLabels = new Dictionary<string, string>(matched.Labels, StringComparer.OrdinalIgnoreCase);
                                volumeNode.RuntimeResourceId = matched.Name;
                                volumeNode.RuntimeKind = RuntimeKind.DockerEngine;
                                volumeNode.ResourceKind = RuntimeResourceKind.DockerVolume;
                                volumeNode.BindingState = RuntimeBindingState.Bound;
                                volumeNode.ResourceOwnership = DiagramResourceOwnership.ExternalReference;
                                volumeNode.ResourceSyncState = DiagramResourceSyncState.Synchronized;
                                volumeNode.HasEverApplied = true;
                                volumeNode.LastSyncVerifiedAtUtc = DateTime.UtcNow;
                                volumeNode.VolumeExternal = true;
                                volumeNode.SetDockerConnection(true);
                            }

                            foreach (GroupViewModel networkGroup in newSheet.Groups.Where(group => group.Type == GroupType.Network))
                            {
                                DockerNetworkGroup? matched = networkGroup.External
                                    ? DockerNetworkSafety.ResolveSelection(allNetworks, networkGroup.DockerNetworkName)
                                    : allNetworks.SingleOrDefault(network => !string.IsNullOrWhiteSpace(network.Id) &&
                                        string.Equals(network.ComposeProjectName, composeProjectName, StringComparison.Ordinal) &&
                                        string.Equals(network.ComposeResourceName, networkGroup.Title, StringComparison.Ordinal));
                                if (matched == null)
                                {
                                    unmatched.Add(networkGroup.Title);
                                    continue;
                                }

                                networkGroup.ComposeNetworkName = matched.Name;
                                networkGroup.Driver = string.IsNullOrWhiteSpace(matched.Driver) ? "bridge" : matched.Driver;
                                networkGroup.RuntimeResourceId = matched.Id;
                                networkGroup.RuntimeKind = RuntimeKind.DockerEngine;
                                networkGroup.ResourceKind = RuntimeResourceKind.DockerNetwork;
                                networkGroup.BindingState = RuntimeBindingState.Bound;
                                networkGroup.ResourceOwnership = DiagramResourceOwnership.ExternalReference;
                                networkGroup.ResourceSyncState = DiagramResourceSyncState.Synchronized;
                                networkGroup.HasEverApplied = true;
                                networkGroup.LastSyncVerifiedAtUtc = DateTime.UtcNow;
                                networkGroup.External = true;
                                networkGroup.IsDockerConnected = true;
                            }

                            if (unmatched.Count == 0)
                            {
                                dialogService.ShowInfo($"Docker에 '{composeProjectName}' 프로젝트를 배포했습니다.", "배포 완료");
                            }
                            else
                            {
                                newSheet.SyncCondition = SheetSyncCondition.Failed;
                                dialogService.ShowMessage(
                                    $"Compose 배포는 완료되었지만 다음 리소스의 Docker 연결을 확인하지 못했습니다: {string.Join(", ", unmatched)}");
                            }
                        }
                        else
                        {
                            newSheet.SyncCondition = SheetSyncCondition.Failed;
                            dialogService.ShowMessage($"도커 배포 중 오류가 발생했습니다:\n{composeResult.CombinedOutput}");
                        }
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        foreach (var node in containerNodes) node.EndCreating();
                        throw;
                    }
                    catch (Exception ex)
                    {
                        foreach (var node in containerNodes) node.EndCreating();
                        newSheet.SyncCondition = SheetSyncCondition.Failed;
                        dialogService.ShowMessage($"도커 배포 실패 (도커 엔진 상태 및 명령어 확인 필요):\n{ex.Message}");
                    }
                }
                else if (!newSheet.IsRuntimeUnavailable)
                {
                    dialogService.ShowInfo("도커 배포를 취소했습니다. 화면에서 시각적 구성만 확인하실 수 있습니다.", "불러오기 완료");
                }
                mainVm.SheetManager.AddExistingSheet(newSheet);
                mainVm.SheetManager.MarkAsModified();
                sheetTransferred = true;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                AppLog.Info("Compose 가져오기/배포가 애플리케이션 종료로 취소되었습니다.");
            }
            catch (Exception ex)
            {
                dialogService.ShowMessage($"불러오기 실패: {ex.Message}");
            }
            finally
            {
                if (!sheetTransferred)
                    pendingSheet?.Dispose();
            }
        }

        private static NodeViewModel AddOwnedNode(
            SheetViewModel owner,
            Func<NodeViewModel> createNode)
        {
            NodeViewModel? pendingNode = null;
            try
            {
                pendingNode = createNode();
                owner.Nodes.Add(pendingNode);

                NodeViewModel ownedNode = pendingNode;
                pendingNode = null;
                return ownedNode;
            }
            finally
            {
                pendingNode?.Dispose();
            }
        }

        private static bool IsSameComposeSource(DockerContainer container, string composeFilePath)
        {
            // 가져오기는 단일 -f 파일을 배포하므로 여러 설정 파일을 겹친 프로젝트와 구별합니다.
            return container.IsComposeManaged && !container.ComposeConfigFiles.Contains(',') &&
                   ComposeConfigContainsFile(container, composeFilePath);
        }

        private static bool ComposeConfigContainsFile(DockerContainer container, string composeFilePath)
        {
            if (string.IsNullOrWhiteSpace(container.ComposeConfigFiles))
                return false;

            string expectedPath = Path.GetFullPath(composeFilePath);
            foreach (string configFile in container.ComposeConfigFiles.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                string candidatePath = configFile;
                if (!Path.IsPathRooted(candidatePath) && !string.IsNullOrWhiteSpace(container.ComposeWorkingDirectory))
                    candidatePath = Path.Combine(container.ComposeWorkingDirectory, candidatePath);

                try
                {
                    if (Path.GetFullPath(candidatePath).Equals(expectedPath, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
                catch (Exception ex)
                {
                    // 경로가 유효하지 않으면 선택한 Compose 파일의 리소스로 확정하지 않습니다.
                    AppLog.WarningThrottled(
                        "compose-invalid-config-path",
                        $"Compose 컨테이너의 config-file 라벨 경로를 해석하지 못했습니다: {candidatePath}",
                        ex);
                }
            }

            return false;
        }

        private static void ApplyComposeNetworkSettings(GroupViewModel group, Dictionary<object, object>? rawComposeRoot, string networkName)
        {
            var networkMap = ComposeYamlHelper.GetNetworkMap(rawComposeRoot, networkName);
            if (networkMap == null) return;

            group.ComposeRawNetworkYaml = ComposeYamlHelper.GetNetworkYaml(rawComposeRoot, networkName);
            group.Driver = ComposeYamlHelper.GetValue(networkMap, "driver")?.ToString() ?? group.Driver;
            group.Internal = ToBool(ComposeYamlHelper.GetValue(networkMap, "internal"));
            group.Attachable = ToBool(ComposeYamlHelper.GetValue(networkMap, "attachable"));
            group.External = ToBool(ComposeYamlHelper.GetValue(networkMap, "external"));
            group.EnableIPv6 = ToBool(ComposeYamlHelper.GetValue(networkMap, "enable_ipv6"));
            group.ComposeNetworkName = ComposeYamlHelper.GetValue(networkMap, "name")?.ToString() ?? "";
            group.Labels = ComposeYamlHelper.ToStringDictionary(ComposeYamlHelper.GetValue(networkMap, "labels"));
            group.DriverOptions = ComposeYamlHelper.ToStringDictionary(ComposeYamlHelper.GetValue(networkMap, "driver_opts"));

            var externalMap = ComposeYamlHelper.GetMapping(ComposeYamlHelper.GetValue(networkMap, "external"));
            if (externalMap != null)
            {
                group.External = true;
                group.ComposeNetworkName = ComposeYamlHelper.GetValue(externalMap, "name")?.ToString() ?? group.ComposeNetworkName;
            }

            var ipamMap = ComposeYamlHelper.GetMapping(ComposeYamlHelper.GetValue(networkMap, "ipam"));
            var configList = ComposeYamlHelper.GetValue(ipamMap, "config") as System.Collections.IEnumerable;
            var firstConfig = configList?
                .Cast<object>()
                .Select(ComposeYamlHelper.GetMapping)
                .FirstOrDefault(map => map != null);

            if (firstConfig != null)
            {
                group.Subnet = ComposeYamlHelper.GetValue(firstConfig, "subnet")?.ToString() ?? "";
                group.Gateway = ComposeYamlHelper.GetValue(firstConfig, "gateway")?.ToString() ?? "";
                group.IpRange = ComposeYamlHelper.GetValue(firstConfig, "ip_range")?.ToString() ?? "";
                group.AuxAddresses = ComposeYamlHelper.ToStringDictionary(ComposeYamlHelper.GetValue(firstConfig, "aux_addresses"));
            }
        }

        private static void ApplyComposeVolumeSettings(NodeViewModel node, Dictionary<object, object>? rawComposeRoot, string volumeName)
        {
            var volumeMap = ComposeYamlHelper.GetVolumeMap(rawComposeRoot, volumeName);
            if (volumeMap == null) return;

            node.ComposeRawVolumeYaml = ComposeYamlHelper.GetVolumeYaml(rawComposeRoot, volumeName);
            node.Driver = ComposeYamlHelper.GetValue(volumeMap, "driver")?.ToString() ?? node.Driver;
            node.ImageName = string.IsNullOrWhiteSpace(node.Driver) || node.Driver == "-" ? node.ImageName : node.Driver;
            node.VolumeExternal = ToBool(ComposeYamlHelper.GetValue(volumeMap, "external"));
            node.DockerVolumeName = ComposeYamlHelper.GetValue(volumeMap, "name")?.ToString() ?? string.Empty;
            node.VolumeLabels = ComposeYamlHelper.ToStringDictionary(ComposeYamlHelper.GetValue(volumeMap, "labels"));
            node.VolumeDriverOptions = ComposeYamlHelper.ToStringDictionary(ComposeYamlHelper.GetValue(volumeMap, "driver_opts"));

            var externalMap = ComposeYamlHelper.GetMapping(ComposeYamlHelper.GetValue(volumeMap, "external"));
            if (externalMap != null)
            {
                node.VolumeExternal = true;
                node.DockerVolumeName = ComposeYamlHelper.GetValue(externalMap, "name")?.ToString() ?? node.DockerVolumeName;
            }
        }

        private static bool ToBool(object? value)
        {
            if (value is bool boolean) return boolean;
            return bool.TryParse(value?.ToString(), out var parsed) && parsed;
        }
    }
}
