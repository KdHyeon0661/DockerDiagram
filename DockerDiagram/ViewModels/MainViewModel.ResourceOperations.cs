using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Docker.DotNet.Models;
using DockerDiagram.ApplicationServices;
using DockerDiagram.Common;
using DockerDiagram.Contracts;
using DockerDiagram.Diagram;
using DockerDiagram.Infrastructure;
using DockerDiagram.Models;

namespace DockerDiagram.ViewModels
{
    public partial class MainViewModel
    {
        // =========================================================
        public async Task AddConnectionAsync(IConnectableItem source, IConnectableItem target, PortDirection sourceDir, PortDirection targetDir)
        {
            if (ActiveSheet is not SheetViewModel sheet || !CanUseConnectionEndpoints(sheet, source, target)) return;

            RelationType? swarmRelation = null;
            bool reverseForSemanticDirection = false;
            if (sheet.RuntimeKind == RuntimeKind.DockerSwarm)
            {
                SwarmConnectionDecision decision = SwarmConnectionPolicy.Resolve(
                    GetEffectiveSwarmKind(source),
                    GetEffectiveSwarmKind(target));
                if (!decision.IsAllowed)
                {
                    _dialogService.ShowMessage(decision.ErrorMessage);
                    return;
                }

                swarmRelation = decision.RelationType;
                reverseForSemanticDirection = decision.ReverseDirection;
            }
            else if (!IsValidConnection(source, target))
            {
                _dialogService.ShowMessage("연결할 수 없는 조합입니다.\n(볼륨끼리 연결하거나, 인터넷과 볼륨은 연결할 수 없습니다.)");
                return;
            }

            IConnectableItem finalSource = source;
            IConnectableItem finalTarget = target;
            PortDirection finalSourceDir = sourceDir;
            PortDirection finalTargetDir = targetDir;

            if (reverseForSemanticDirection)
            {
                (finalSource, finalTarget) = (finalTarget, finalSource);
                (finalSourceDir, finalTargetDir) = (finalTargetDir, finalSourceDir);
            }

            NodeViewModel? volumeContainer = new[] { finalSource, finalTarget }
                .OfType<NodeViewModel>()
                .FirstOrDefault(node => node.Type == NodeType.Container);
            NodeViewModel? storageNode = new[] { finalSource, finalTarget }
                .OfType<NodeViewModel>()
                .FirstOrDefault(node => node.Type is NodeType.Volume or NodeType.HostPath);
            bool isVolumeMount = swarmRelation == RelationType.VolumeMount ||
                (sheet.RuntimeKind == RuntimeKind.DockerEngine && volumeContainer != null && storageNode != null);
            // 연결선 수명 주기는 시트가 관리하며, 동기화 상태에서는 각 리소스 ViewModel이
            // 해당 Docker mount/network 변경을 즉시 반영합니다.

            bool exists = HasConnectionBetween(sheet, finalSource, finalTarget);

            if (exists)
            {
                if (swarmRelation == RelationType.SwarmPublishedPort)
                {
                    _dialogService.ShowInfo(
                        "이 External Traffic과 Service 사이에는 이미 공개 포트 연결이 있습니다.\n" +
                        "같은 Service에 포트를 하나 더 공개하려면 External Traffic 노드를 하나 더 추가해 주세요.",
                        "Swarm Published Port");
                }
                else if (swarmRelation is RelationType.SwarmSecretReference or RelationType.SwarmConfigReference)
                {
                    _dialogService.ShowInfo(
                        "이 Service와 리소스는 이미 연결되어 있습니다.\n" +
                        "Target, UID, GID, Mode는 연결선을 선택해 오른쪽 속성에서 수정할 수 있습니다.",
                        "Swarm Resource Reference");
                }
                return;
            }

            string? appliedMountPath = null;
            bool applyVolumeToExistingContainer =
                isVolumeMount &&
                swarmRelation == null &&
                !sheet.IsRuntimeUnavailable &&
                volumeContainer is
                {
                    IsDockerConnected: true
                } &&
                (volumeContainer.ResourceOwnership == DiagramResourceOwnership.ExternalReference ||
                 (sheet.IsSyncEnabled &&
                  volumeContainer.ResourceOwnership == DiagramResourceOwnership.Managed)) &&
                storageNode is { Type: NodeType.Volume, IsDockerConnected: true } &&
                !string.IsNullOrWhiteSpace(volumeContainer.ContainerId);
            if (applyVolumeToExistingContainer)
            {
                if (!_dialogService.TryShowMountDialog(out string configuredMountPath, out string configuredOwner))
                    return;
                if (!await ConnectVolumeToContainerAsync(
                        volumeContainer!,
                        storageNode!,
                        configuredMountPath,
                        configuredOwner))
                {
                    return;
                }

                if (!CanUseConnectionEndpoints(sheet, finalSource, finalTarget) ||
                    HasConnectionBetween(sheet, finalSource, finalTarget))
                    return;

                appliedMountPath = configuredMountPath;
            }

            {
                var newConnector = new ConnectorViewModel(finalSource, finalTarget, finalSourceDir, finalTargetDir, _dialogService);

                if (swarmRelation.HasValue)
                {
                    newConnector.RelationType = swarmRelation.Value;
                    if (swarmRelation == RelationType.VolumeMount)
                        newConnector.MountPath = volumeContainer == null ? "/data" :
                            DockerGroupConnections.NextMountPath(sheet, volumeContainer);
                    else if (swarmRelation == RelationType.SwarmPublishedPort)
                    {
                        var initialPort = new SwarmPublishedPortOptions(
                            80,
                            8080,
                            SwarmPortProtocol.Tcp,
                            SwarmPublishMode.Ingress);
                        if (!_dialogService.TryShowSwarmPublishedPortDialog(
                                initialPort,
                                out SwarmPublishedPortOptions configuredPort))
                        {
                            return;
                        }

                        newConnector.PublishedPort = configuredPort.PublishedPort?.ToString(
                            System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty;
                        newConnector.TargetPort = configuredPort.TargetPort.ToString(
                            System.Globalization.CultureInfo.InvariantCulture);
                        newConnector.Protocol = configuredPort.Protocol.ToString().ToLowerInvariant();
                        newConnector.PublishMode = configuredPort.PublishMode.ToString().ToLowerInvariant();
                        newConnector.IsBidirectional = false;
                    }
                    else if (swarmRelation is RelationType.SwarmSecretReference or RelationType.SwarmConfigReference)
                    {
                        NodeViewModel? resourceNode = new[] { finalSource, finalTarget }
                            .OfType<NodeViewModel>()
                            .FirstOrDefault(node => node.ResourceKind is RuntimeResourceKind.SwarmSecret or RuntimeResourceKind.SwarmConfig);
                        if (resourceNode == null) return;

                        SwarmDataResourceKind resourceKind = swarmRelation == RelationType.SwarmSecretReference
                            ? SwarmDataResourceKind.Secret
                            : SwarmDataResourceKind.Config;
                        var initialReference = new SwarmResourceTargetOptions(resourceNode.Name);
                        if (!_dialogService.TryShowSwarmResourceReferenceDialog(
                                resourceKind,
                                resourceNode.Name,
                                initialReference,
                                out SwarmResourceTargetOptions configuredReference))
                        {
                            return;
                        }

                        newConnector.SwarmReferenceTarget = configuredReference.FileName;
                        newConnector.SwarmReferenceUid = configuredReference.Uid;
                        newConnector.SwarmReferenceGid = configuredReference.Gid;
                        newConnector.SwarmReferenceMode =
                            SwarmResourceReferenceInputParser.FormatMode(configuredReference.Mode);
                        newConnector.IsBidirectional = false;
                    }
                }
                else if (isVolumeMount)
                {
                    newConnector.RelationType = RelationType.VolumeMount;
                    newConnector.MountKind = storageNode!.Type == NodeType.HostPath ? MountKind.Bind : MountKind.Volume;
                    newConnector.MountPath = appliedMountPath ??
                        DockerGroupConnections.NextMountPath(sheet, volumeContainer!);
                }
                else if (sheet.RuntimeKind == RuntimeKind.DockerEngine)
                {
                    newConnector.RelationType = DockerGroupConnections.Classify(finalSource, finalTarget);
                }
                else if ((finalSource is NodeViewModel sourceNode && sourceNode.Type == NodeType.Internet) ||
                         (finalTarget is NodeViewModel internetTarget && internetTarget.Type == NodeType.Internet))
                {
                    newConnector.RelationType = RelationType.NetworkAttach;
                }
                else
                {
                    newConnector.RelationType = RelationType.Dependency;
                }
                sheet.Connectors.Add(newConnector);
                RecordConnectorAdd(sheet, newConnector);
            }

            IsModified = true;
        }

        private static RuntimeResourceKind GetEffectiveSwarmKind(IConnectableItem item)
        {
            if (item is ConnectableItemViewModel connectable &&
                connectable.ResourceKind != RuntimeResourceKind.Unspecified)
            {
                return connectable.ResourceKind;
            }

            return item switch
            {
                NodeViewModel { IsSwarmService: true } => RuntimeResourceKind.SwarmService,
                NodeViewModel { Type: NodeType.Volume } => RuntimeResourceKind.SwarmVolume,
                NodeViewModel { Type: NodeType.Internet } => RuntimeResourceKind.SwarmExternalTraffic,
                GroupViewModel { Type: GroupType.Network } => RuntimeResourceKind.SwarmOverlayNetwork,
                GroupViewModel => RuntimeResourceKind.SwarmVisualGroup,
                _ => RuntimeResourceKind.Unspecified
            };
        }

        private static bool CanUseConnectionEndpoints(SheetViewModel sheet, IConnectableItem source, IConnectableItem target) =>
            !ReferenceEquals(source, target) && ContainsConnectionItem(sheet, source) && ContainsConnectionItem(sheet, target);

        private static bool ContainsConnectionItem(SheetViewModel sheet, IConnectableItem item) =>
            item switch
            {
                NodeViewModel node => !node.IsCreating && sheet.Nodes.Contains(node),
                GroupViewModel group => sheet.Groups.Contains(group),
                _ => false
            };

        private static bool IsValidConnection(IConnectableItem t1, IConnectableItem t2)
        {
            bool isT1Volume = t1 is NodeViewModel n1 && n1.Type == NodeType.Volume;
            bool isT2Volume = t2 is NodeViewModel n2 && n2.Type == NodeType.Volume;
            bool isT1Internet = t1 is NodeViewModel i1 && i1.Type == NodeType.Internet;
            bool isT2Internet = t2 is NodeViewModel i2 && i2.Type == NodeType.Internet;

            if (isT1Volume && isT2Volume) return false;
            if ((isT1Internet && isT2Volume) || (isT1Volume && isT2Internet)) return false;
            return true;
        }

        internal bool CanConnectAt(IConnectableItem source, IConnectableItem target)
        {
            if (ActiveSheet is not { } sheet || !CanUseConnectionEndpoints(sheet, source, target) ||
                HasConnectionBetween(sheet, source, target))
                return false;

            return sheet.RuntimeKind == RuntimeKind.DockerSwarm
                ? SwarmConnectionPolicy.Resolve(GetEffectiveSwarmKind(source), GetEffectiveSwarmKind(target)).IsAllowed
                : IsValidConnection(source, target);
        }

        internal bool CanReconnectAt(ConnectorViewModel connector, IConnectableItem source, IConnectableItem target) =>
            TryPlanReconnect(connector, source, target, out _, out _);

        private static bool HasConnectionBetween(SheetViewModel sheet, IConnectableItem source, IConnectableItem target,
            ConnectorViewModel? ignored = null) =>
            sheet.ConnectorsFor(source).Any(connector => !ReferenceEquals(connector, ignored) &&
                (ReferenceEquals(connector.Source, target) || ReferenceEquals(connector.Target, target)));

        private bool TryPlanReconnect(ConnectorViewModel connector, IConnectableItem source, IConnectableItem target,
            out RelationType relation, out bool reverse)
        {
            relation = connector.RelationType;
            reverse = false;
            if (ActiveSheet is not { } sheet || !sheet.Connectors.Contains(connector) ||
                !CanUseConnectionEndpoints(sheet, source, target) || HasConnectionBetween(sheet, source, target, connector))
                return false;

            if (sheet.RuntimeKind == RuntimeKind.DockerSwarm)
            {
                SwarmConnectionDecision decision = SwarmConnectionPolicy.Resolve(GetEffectiveSwarmKind(source), GetEffectiveSwarmKind(target));
                reverse = decision.ReverseDirection;
                return decision.IsAllowed && decision.RelationType == relation;
            }

            if (sheet.RuntimeKind != RuntimeKind.DockerEngine)
                return true;

            if (!IsValidConnection(source, target))
                return false;

            relation = DockerGroupConnections.Classify(source, target);
            bool sameEndpoints =
                (ReferenceEquals(source, connector.Source) && ReferenceEquals(target, connector.Target)) ||
                (ReferenceEquals(source, connector.Target) && ReferenceEquals(target, connector.Source));
            if (sameEndpoints || sheet.IsRuntimeUnavailable)
                return true;

            return (connector.RelationType != RelationType.VolumeMount || !UsesImmediateMount(connector.Source, connector.Target)) &&
                   (relation != RelationType.VolumeMount || !UsesImmediateMount(source, target));
        }

        private static bool UsesImmediateMount(IConnectableItem source, IConnectableItem target) =>
            new[] { source, target }.OfType<NodeViewModel>().Any(node =>
                node is { Type: NodeType.Container, IsDraft: false, IsDockerConnected: true,
                    ResourceOwnership: DiagramResourceOwnership.ExternalReference });

        internal bool TryReconnect(
            ConnectorViewModel connector, IConnectableItem source, PortDirection sourceDir,
            IConnectableItem target, PortDirection targetDir)
        {
            if (ActiveSheet is not { } sheet || !TryPlanReconnect(connector, source, target, out RelationType relation, out bool reverse))
                return false;

            if (reverse)
            {
                (source, target) = (target, source);
                (sourceDir, targetDir) = (targetDir, sourceDir);
            }

            ConnectorViewModel.ConnectionEdit before = connector.CaptureConnectionEdit();
            var after = before with { Source = source, SourceDir = sourceDir, Target = target, TargetDir = targetDir, Relation = relation };
            if (before.IsBidirectional && ReferenceEquals(source, before.Target) && ReferenceEquals(target, before.Source))
                after = after with { SourceLabel = before.TargetLabel, TargetLabel = before.SourceLabel };
            if (sheet.RuntimeKind == RuntimeKind.DockerEngine && relation != before.Relation)
            {
                after = after with { MountPath = null, MountKind = MountKind.Volume, MountReadOnly = false, MountOptions = string.Empty };
                if (relation is RelationType.ContainerToGroup or RelationType.GroupVolumeMount)
                    after = after with { IsBidirectional = false };
            }

            if (sheet.RuntimeKind == RuntimeKind.DockerEngine && relation == RelationType.VolumeMount)
            {
                var container = source is NodeViewModel { Type: NodeType.Container } node ? node : (NodeViewModel)target;
                var storage = (NodeViewModel)(ReferenceEquals(source, container) ? target : source);
                MountKind kind = storage.Type == NodeType.HostPath ? MountKind.Bind : MountKind.Volume;
                bool keepTarget = DockerGroupConnections.TryGetDirectMount(connector, out var previous) &&
                                  ReferenceEquals(previous.Container, container);
                after = after with
                {
                    MountPath = keepTarget ? previous.Spec.Target : DockerGroupConnections.NextMountPath(sheet, container, connector),
                    MountKind = kind,
                    MountOptions = kind == before.MountKind ? after.MountOptions : string.Empty
                };
            }

            if (before == after)
                return true;

            void Apply(ConnectorViewModel.ConnectionEdit edit)
            {
                IConnectableItem oldServiceEndpoint = connector.RelationType == RelationType.SwarmPublishedPort
                    ? connector.Target : connector.Source;
                connector.ApplyConnectionEdit(edit);
                if (sheet.RuntimeKind == RuntimeKind.DockerSwarm &&
                    oldServiceEndpoint is NodeViewModel { ResourceKind: RuntimeResourceKind.SwarmService } previousService &&
                    !ReferenceEquals(previousService, edit.Source) && !ReferenceEquals(previousService, edit.Target))
                    sheet.MarkSwarmTopologyChanged(previousService);
            }

            Apply(after);
            History.RecordExecuted(new DelegateHistoryCommand(
                "Reconnect connector",
                affectsDocker: false,
                undo: () =>
                {
                    Apply(before);
                    return Task.CompletedTask;
                },
                redo: () =>
                {
                    Apply(after);
                    return Task.CompletedTask;
                }), sheet);
            return true;
        }

        // =========================================================
        // 🧱 노드(Node) 및 도커 리소스 생성 로직 모음
        // =========================================================

        public async Task CreateNodeAtAsync(object item, double x, double y, SheetViewModel? targetSheet = null)
        {
            SheetViewModel? creationSheet = targetSheet ?? ActiveSheet;
            if (creationSheet == null) return;
            IContainerService containerService = creationSheet.DockerService;
            INetworkService networkService = creationSheet.DockerService;
            var historyBefore = CaptureDiagramState(creationSheet);

            switch (item)
            {
                case DockerContainer container:
                {
                    bool alreadyPlaced = !string.IsNullOrWhiteSpace(container.Id) &&
                        creationSheet.Nodes.Any(node =>
                            node.Type == NodeType.Container &&
                            string.Equals(node.ContainerId, container.Id, StringComparison.OrdinalIgnoreCase));
                    if (alreadyPlaced)
                    {
                        _dialogService.ShowInfo(
                            $"'{container.Name}' 컨테이너는 이미 현재 시트에 배치되어 있습니다.",
                            "리소스 배치");
                        return;
                    }

                    NodeViewModel placedNode = creationSheet.PlaceNodeAt(container, x, y);
                    IsModified = true;
                    Explorer.RegisterTemplateUsage(container.Image);

                    if (container.IsSwarmService)
                    {
                        try
                        {
                            await RestoreExistingSwarmServiceTopologyAsync(creationSheet, placedNode);
                        }
                        catch (Exception ex)
                        {
                            placedNode.IsSwarmDiagramDirty = false;
                            _dialogService.ShowError(
                                $"Service는 배치했지만 현재 ServiceSpec의 관계를 복원하지 못했습니다:\n{ex.GetBaseException().Message}",
                                "Swarm Topology Import");
                        }
                    }

                    if (!container.IsSwarmService && !string.IsNullOrEmpty(container.Id))
                    {
                        try
                        {
                            var info = await containerService.InspectContainerAsync(container.Id);

                            // 네트워크 복구
                            if (info.NetworkSettings != null && info.NetworkSettings.Networks != null)
                            {
                                foreach (var netKvp in info.NetworkSettings.Networks)
                                {
                                    string netName = netKvp.Key;
                                    if (DockerNetworkSafety.IsProtected(netName)) continue;

                                    string networkId = netKvp.Value?.NetworkID ?? string.Empty;
                                    if (string.IsNullOrWhiteSpace(networkId))
                                        continue;

                                    // 이름이 같은 로컬 설계 네트워크를 실제 Docker 네트워크로 오인하지 않습니다.
                                    // 저장된 런타임 ID가 같은 그룹만 재사용합니다.
                                    var existingGroup = creationSheet.Groups.FirstOrDefault(g =>
                                        g.Type == GroupType.Network &&
                                        g.BindingState == RuntimeBindingState.Bound &&
                                        (string.Equals(g.RuntimeResourceId, networkId, StringComparison.OrdinalIgnoreCase) ||
                                         string.Equals(g.Id, networkId, StringComparison.OrdinalIgnoreCase)));

                                    if (existingGroup == null)
                                    {
                                        existingGroup = new GroupViewModel(x - 30, y - 40, 220, 150, networkService, _dialogService, netName, GroupType.Network)
                                        {
                                            Driver = "bridge",
                                            RuntimeKind = RuntimeKind.DockerEngine,
                                            ResourceKind = RuntimeResourceKind.DockerNetwork,
                                            BindingState = RuntimeBindingState.Bound,
                                            RuntimeResourceId = networkId,
                                            ResourceOwnership = DiagramResourceOwnership.ExternalReference,
                                            ResourceSyncState = DiagramResourceSyncState.Synchronized,
                                            HasEverApplied = true,
                                            LastSyncVerifiedAtUtc = DateTime.UtcNow,
                                            External = true,
                                            IsDockerConnected = true,
                                            ParentSheet = creationSheet
                                        };
                                        creationSheet.AddGroup(existingGroup);
                                    }

                                    var newNode = creationSheet.Nodes.LastOrDefault(n => n.ContainerId == container.Id);
                                    if (newNode != null)
                                    {
                                        await existingGroup.AddNodeAsync(newNode, isRestoring: true);
                                    }
                                }
                            }

                            // 저장소 복구: Named volume과 Bind mount를 동일한 inspect 모델에서 동기화합니다.
                            NodeViewModel? inspectedNode = creationSheet.Nodes.LastOrDefault(n => n.ContainerId == container.Id);
                            if (inspectedNode != null)
                            {
                                List<ContainerMountSpec> mounts = ContainerMountMapper.FromInspect(
                                    info.Mounts,
                                    info.HostConfig?.Mounts);
                                creationSheet.SynchronizeContainerMounts(inspectedNode, mounts);
                            }
                        }
                        catch (Exception ex)
                        {
                            _dialogService.ShowError($"연관 정보 로드 실패:\n{ex.Message}", "Docker API Error");
                        }
                    }
                    break;
                }
                case DockerVolume volume:
                {
                    bool alreadyPlaced = creationSheet.Nodes.Any(node =>
                        node.Type == NodeType.Volume &&
                        string.Equals(node.DockerVolumeIdentity, volume.Name, StringComparison.Ordinal));
                    if (alreadyPlaced)
                    {
                        _dialogService.ShowInfo(
                            $"'{volume.Name}' 볼륨은 이미 현재 시트에 배치되어 있습니다.",
                            "리소스 배치");
                        return;
                    }

                    creationSheet.PlaceNodeAt(volume, x, y);
                    IsModified = true;
                    break;
                }
                case DockerInternet internet:
                {
                    creationSheet.PlaceNodeAt(internet, x, y);
                    IsModified = true;
                    break;
                }
                case DockerNetworkGroup network:
                {
                    bool alreadyPlaced = !string.IsNullOrWhiteSpace(network.Id) &&
                        creationSheet.Groups.Any(group =>
                            group.Type == GroupType.Network &&
                            string.Equals(group.DockerNetworkId, network.Id, StringComparison.OrdinalIgnoreCase));
                    if (alreadyPlaced)
                    {
                        _dialogService.ShowInfo(
                            $"'{network.Name}' 네트워크는 이미 현재 시트에 배치되어 있습니다.",
                            "리소스 배치");
                        return;
                    }

                    bool isSwarmOverlay = creationSheet.RuntimeKind == RuntimeKind.DockerSwarm;
                    if (isSwarmOverlay && !SwarmResourceFilter.IsOverlayNetwork(network))
                    {
                        _dialogService.ShowError(
                            $"'{network.Name}' is not a user-managed Swarm overlay network.",
                            "Overlay Network");
                        return;
                    }

                    var groupVm = new GroupViewModel(x, y, 220, 150, networkService, _dialogService, network.Name, GroupType.Network)
                    {
                        Driver = network.Driver,
                        ComposeNetworkName = network.Name,
                        RuntimeKind = isSwarmOverlay ? RuntimeKind.DockerSwarm : RuntimeKind.DockerEngine,
                        ResourceKind = isSwarmOverlay
                            ? RuntimeResourceKind.SwarmOverlayNetwork
                            : RuntimeResourceKind.DockerNetwork,
                        BindingState = RuntimeBindingState.Bound,
                        RuntimeResourceId = network.Id,
                        ResourceOwnership = DiagramResourceOwnership.ExternalReference,
                        ResourceSyncState = DiagramResourceSyncState.Synchronized,
                        HasEverApplied = true,
                        LastSyncVerifiedAtUtc = DateTime.UtcNow,
                        External = true,
                        IsDockerConnected = true,
                        ParentSheet = creationSheet
                    };
                    creationSheet.AddGroup(groupVm);
                    await creationSheet.RefreshGroupContainmentAsync(groupVm);
                    creationSheet.UpdateGroupLayering();
                    IsModified = true;
                    break;
                }
            }

            RecordAdditionsFromSnapshot(creationSheet, historyBefore, "Add diagram item", affectsDocker: false);
        }

        public async Task CreateExistingNetworkGroupAsync(
            DockerNetworkGroup network,
            double x,
            double y,
            double width,
            double height,
            SheetViewModel? targetSheet = null)
        {
            SheetViewModel? creationSheet = targetSheet ?? ActiveSheet;
            if (creationSheet == null) return;
            INetworkService networkService = creationSheet.DockerService;

            bool isSwarmOverlay = creationSheet.RuntimeKind == RuntimeKind.DockerSwarm;
            if (isSwarmOverlay && !SwarmResourceFilter.IsOverlayNetwork(network))
            {
                _dialogService.ShowError(
                    $"'{network.Name}' is not a user-managed Swarm overlay network.",
                    "Overlay Network");
                return;
            }

            var historyBefore = CaptureDiagramState(creationSheet);
            var group = new GroupViewModel(
                x,
                y,
                Math.Max(GroupViewModel.MinimumWidth, width),
                Math.Max(GroupViewModel.MinimumHeight, height),
                networkService,
                _dialogService,
                network.Name,
                GroupType.Network)
            {
                RuntimeResourceId = network.Id,
                Driver = string.IsNullOrWhiteSpace(network.Driver) ? "bridge" : network.Driver,
                ComposeNetworkName = network.Name,
                RuntimeKind = isSwarmOverlay ? RuntimeKind.DockerSwarm : RuntimeKind.DockerEngine,
                ResourceKind = isSwarmOverlay
                    ? RuntimeResourceKind.SwarmOverlayNetwork
                    : RuntimeResourceKind.DockerNetwork,
                BindingState = RuntimeBindingState.Bound,
                External = true,
                IsDockerConnected = true
            };

            creationSheet.AddGroup(group);
            await creationSheet.RefreshGroupContainmentAsync(group);
            creationSheet.UpdateGroupLayering();
            IsModified = true;
            RecordAdditionsFromSnapshot(creationSheet, historyBefore, "Add existing Docker network", affectsDocker: false);
        }

        public Task CreateSwarmDraftNodeAsync(RuntimeResourceKind kind, double x, double y)
        {
            if (ActiveSheet?.RuntimeKind != RuntimeKind.DockerSwarm) return Task.CompletedTask;

            var historyBefore = CaptureDiagramState(ActiveSheet);
            int ordinal = ActiveSheet.Nodes.Count(node => node.ResourceKind == kind) + 1;
            var (name, image, isService) = kind switch
            {
                // 리소스 종류를 배치하는 단계에서는 임의 이미지를 가정하지 않습니다.
                // 실제 service 생성 시 사용자가 이미지를 지정합니다.
                RuntimeResourceKind.SwarmService => ($"Service {ordinal}", string.Empty, true),
                RuntimeResourceKind.SwarmVolume => ($"Volume {ordinal}", "local", false),
                RuntimeResourceKind.SwarmExternalTraffic => ($"External Traffic {ordinal}", "external", false),
                RuntimeResourceKind.SwarmSecret => ($"Secret {ordinal}", "swarm-secret", false),
                RuntimeResourceKind.SwarmConfig => ($"Config {ordinal}", "swarm-config", false),
                _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "지원하지 않는 Swarm 노드 종류입니다.")
            };

            NodeViewModel node = DiagramNodeFactory.CreateSwarmNode(
                _containerService,
                _volumeService,
                _dialogService,
                new SwarmNodeSpec(
                    kind,
                    name,
                    image,
                    x,
                    y,
                    ActiveSheet,
                    RuntimeBindingState.Draft,
                    IsConnected: false));
            node.SwarmMode = isService ? "replicated" : string.Empty;
            node.SwarmDesiredReplicas = isService ? 1UL : 0UL;
            node.TargetSwarmReplicas = isService ? 1UL : 0UL;
            node.DetailStatus = "Draft";
            node.StatusColor = "#7652A8";

            ActiveSheet.Nodes.Add(node);
            IsModified = true;
            RecordAdditionsFromSnapshot(ActiveSheet, historyBefore, $"Add draft {name}", affectsDocker: false);
            return Task.CompletedTask;
        }

        public Task CreateSwarmVolumeDraftNodeAsync(VolumeCreateOptions options, double x, double y)
        {
            ArgumentNullException.ThrowIfNull(options);
            if (ActiveSheet?.RuntimeKind != RuntimeKind.DockerSwarm) return Task.CompletedTask;

            string displayName = options.Name.Trim();
            if (displayName.Length == 0)
                throw new ArgumentException("Volume 이름이 비어 있습니다.", nameof(options));

            string sourceName = options.EffectiveDockerVolumeName.Trim();
            string driver = string.IsNullOrWhiteSpace(options.Driver) ? "local" : options.Driver.Trim();
            var historyBefore = CaptureDiagramState(ActiveSheet);
            var node = DiagramNodeFactory.CreateSwarmNode(
                _containerService,
                _volumeService,
                _dialogService,
                new SwarmNodeSpec(
                    RuntimeResourceKind.SwarmVolume,
                    displayName,
                    driver,
                    x,
                    y,
                    ActiveSheet,
                    RuntimeBindingState.Draft,
                    IsConnected: false));
            node.DockerVolumeName = sourceName;
            node.Driver = driver;
            node.VolumeExternal = options.External;
            node.VolumeLabels = new Dictionary<string, string>(options.Labels);
            node.VolumeDriverOptions = new Dictionary<string, string>(options.DriverOptions);
            node.DetailStatus = options.External
                ? $"Draft · existing {sourceName}"
                : $"Draft · {driver}";
            node.StatusColor = "#7652A8";

            ActiveSheet.Nodes.Add(node);
            IsModified = true;
            RecordAdditionsFromSnapshot(ActiveSheet, historyBefore, $"Add draft volume {displayName}", affectsDocker: false);
            return Task.CompletedTask;
        }

        public async Task CreateSwarmDraftGroupAsync(
            RuntimeResourceKind kind,
            double x,
            double y,
            double width,
            double height)
        {
            SheetViewModel? sheet = ActiveSheet;
            if (sheet?.RuntimeKind != RuntimeKind.DockerSwarm) return;
            if (kind != RuntimeResourceKind.SwarmVisualGroup)
                throw new ArgumentOutOfRangeException(nameof(kind), kind, "지원하지 않는 Swarm 그룹 종류입니다.");

            var historyBefore = CaptureDiagramState(sheet);
            int ordinal = sheet.Groups.Count(group => group.ResourceKind == kind) + 1;
            var group = new GroupViewModel(
                x,
                y,
                Math.Max(GroupViewModel.MinimumWidth, width),
                Math.Max(GroupViewModel.MinimumHeight, height),
                sheet.DockerService,
                _dialogService,
                $"Group {ordinal}",
                GroupType.General)
            {
                RuntimeKind = RuntimeKind.DockerSwarm,
                ResourceKind = kind,
                BindingState = RuntimeBindingState.Draft,
                Driver = string.Empty,
                IsDockerConnected = false
            };

            sheet.AddGroup(group);
            await sheet.RefreshGroupContainmentAsync(group);
            sheet.UpdateGroupLayering();
            IsModified = true;
            RecordAdditionsFromSnapshot(sheet, historyBefore, $"Add draft {group.Title}", affectsDocker: false);
        }

        public async Task CreateNewNetworkGroupAsync(string name, string driver, double x, double y, double w, double h)
        {
            await CreateNewNetworkGroupAsync(NetworkCreateOptions.Basic(name, driver), x, y, w, h);
        }

        public async Task CreateNewNetworkGroupAsync(NetworkCreateOptions options, double x, double y, double w, double h, SheetViewModel? targetSheet = null, bool stageOnly = false)
        {
            SheetViewModel? creationSheet = targetSheet ?? ActiveSheet;
            if (string.IsNullOrWhiteSpace(options.Name) || creationSheet == null) return;
            if (creationSheet.IsDiagramInteractionLocked) return;
            if (!EnsureStandaloneDockerDesignSheet(creationSheet, "Docker 네트워크 설계")) return;
            INetworkService networkService = creationSheet.DockerService;

            string requestedNetworkName = options.Name.Trim();
            string externalDockerName = string.IsNullOrWhiteSpace(options.ComposeNetworkName)
                ? requestedNetworkName
                : options.ComposeNetworkName.Trim();
            bool deferDockerMutation = stageOnly || ShouldDeferDiagramResourceMutation(creationSheet);
            string? resolvedName = await _resourceNames.ResolveNetworkNameAsync(
                creationSheet,
                networkService,
                requestedNetworkName,
                options.External,
                queryRuntime: !deferDockerMutation);
            if (resolvedName == null) return;

            options.Name = resolvedName;
            if (options.External &&
                !string.Equals(resolvedName, requestedNetworkName, StringComparison.OrdinalIgnoreCase) &&
                string.IsNullOrWhiteSpace(options.ComposeNetworkName))
            {
                options.ComposeNetworkName = externalDockerName;
            }

            var historyBefore = CaptureDiagramState(creationSheet);
            if (deferDockerMutation)
            {
                await CreateDeferredNetworkGroupAsync(
                    creationSheet,
                    options,
                    x,
                    y,
                    w,
                    h,
                    RuntimeResourceKind.DockerNetwork,
                    historyBefore);
                return;
            }

            try
            {
                string networkBindingId = Guid.NewGuid().ToString("N");
                string networkId;
                if (options.External)
                {
                    var dockerNetworkName = string.IsNullOrWhiteSpace(options.ComposeNetworkName) ? options.Name : options.ComposeNetworkName;
                    var networks = await networkService.GetNetworksAsync();
                    var existingNetwork = DockerNetworkSafety.ResolveSelection(networks, dockerNetworkName);
                    if (existingNetwork == null)
                    {
                        _dialogService.ShowError($"외부 네트워크 '{dockerNetworkName}'을(를) Docker에서 찾을 수 없습니다.\n먼저 Docker에 해당 네트워크를 만든 뒤 다시 시도하세요.", "External Network");
                        return;
                    }

                    networkId = existingNetwork.Id;
                                        options.Driver = existingNetwork.Driver;
                    options.ComposeNetworkName = existingNetwork.Name;
                }
                else
                {
                    options.Labels["com.dockerdiagram.managed"] = "true";
                    options.Labels["com.dockerdiagram.sheet"] = creationSheet.SheetId;
                    options.Labels["com.dockerdiagram.binding"] = networkBindingId;
                    networkId = await networkService.CreateNetworkAsync(options);
                }

                var newNetworkGroup = new GroupViewModel(x, y, w, h, networkService, _dialogService, options.Name, GroupType.Network)
                {
                    Driver = options.Driver,
                    Subnet = options.Subnet,
                    Gateway = options.Gateway,
                    IpRange = options.IpRange,
                    Internal = options.Internal,
                    Attachable = options.Attachable,
                    EnableIPv6 = options.EnableIPv6,
                    External = options.External,
                    ComposeNetworkName = options.ComposeNetworkName,
                    ComposeRawNetworkYaml = options.ComposeRawNetworkYaml,
                    Labels = new Dictionary<string, string>(options.Labels),
                    DriverOptions = new Dictionary<string, string>(options.DriverOptions),
                    AuxAddresses = new Dictionary<string, string>(options.AuxAddresses),
                    IsDockerConnected = true,
                    ParentSheet = creationSheet,
                    RuntimeKind = RuntimeKind.DockerEngine,
                    ResourceKind = RuntimeResourceKind.DockerNetwork,
                    SyncBindingId = networkBindingId,
                    BindingState = RuntimeBindingState.Bound,
                    RuntimeResourceId = networkId,
                    ResourceOwnership = options.External
                        ? DiagramResourceOwnership.ExternalReference
                        : DiagramResourceOwnership.Managed,
                    OwnershipLabel = options.External ? string.Empty : networkBindingId,
                    ResourceSyncState = DiagramResourceSyncState.Synchronized,
                    HasEverApplied = true,
                    LastSyncVerifiedAtUtc = DateTime.UtcNow
                };

                creationSheet.Groups.Add(newNetworkGroup);
                creationSheet.UpdateGroupLayering();

                await creationSheet.RefreshGroupContainmentAsync(newNetworkGroup);

                IsModified = true;
                RecordAdditionsFromSnapshot(creationSheet, historyBefore, $"Create network {options.Name}", !options.External && History.IncludeDockerResourceHistory);
            }
            catch (Exception ex)
            {
                _dialogService.ShowError($"'{options.Name}' 네트워크 생성에 실패했습니다:\n{ex.Message}", "Network Create Error");
            }
        }

        public async Task CreateSwarmOverlayNetworkGroupAsync(
            NetworkCreateOptions options,
            double x,
            double y,
            double width,
            double height,
            SheetViewModel? targetSheet = null,
            bool stageOnly = false)
        {
            SheetViewModel? creationSheet = targetSheet ?? ActiveSheet;
            if (creationSheet?.RuntimeKind != RuntimeKind.DockerSwarm ||
                string.IsNullOrWhiteSpace(options.Name))
            {
                return;
            }
            if (creationSheet.IsDiagramInteractionLocked) return;
            INetworkService networkService = creationSheet.DockerService;

            string requestedNetworkName = options.Name.Trim();
            if (DockerNetworkSafety.IsIngress(requestedNetworkName))
            {
                _dialogService.ShowError(
                    "'ingress' is the Swarm routing-mesh network and cannot be created or managed here.",
                    "Overlay Network");
                return;
            }

            string externalDockerName = string.IsNullOrWhiteSpace(options.ComposeNetworkName)
                ? requestedNetworkName
                : options.ComposeNetworkName.Trim();
            bool deferDockerMutation = stageOnly || ShouldDeferDiagramResourceMutation(creationSheet);
            string? resolvedName = await _resourceNames.ResolveNetworkNameAsync(
                creationSheet,
                networkService,
                requestedNetworkName,
                options.External,
                queryRuntime: !deferDockerMutation);
            if (resolvedName == null) return;

            options.Name = resolvedName;
            if (options.External &&
                !string.Equals(resolvedName, requestedNetworkName, StringComparison.OrdinalIgnoreCase) &&
                string.IsNullOrWhiteSpace(options.ComposeNetworkName))
            {
                options.ComposeNetworkName = externalDockerName;
            }

            var historyBefore = CaptureDiagramState(creationSheet);
            if (deferDockerMutation)
            {
                options.Driver = "overlay";
                await CreateDeferredNetworkGroupAsync(
                    creationSheet,
                    options,
                    x,
                    y,
                    width,
                    height,
                    RuntimeResourceKind.SwarmOverlayNetwork,
                    historyBefore);
                return;
            }

            try
            {
                string networkBindingId = Guid.NewGuid().ToString("N");
                string networkId;
                if (options.External)
                {
                    string dockerNetworkName = string.IsNullOrWhiteSpace(options.ComposeNetworkName)
                        ? options.Name
                        : options.ComposeNetworkName.Trim();
                    List<DockerNetworkGroup> networks = await networkService.GetNetworksAsync();
                    DockerNetworkGroup? existingNetwork = DockerNetworkSafety.ResolveSelection(networks, dockerNetworkName);
                    if (existingNetwork == null)
                    {
                        _dialogService.ShowError(
                            $"Existing overlay network '{dockerNetworkName}' was not found on the Swarm manager.",
                            "External Overlay Network");
                        return;
                    }

                    if (!SwarmResourceFilter.IsOverlayNetwork(existingNetwork))
                    {
                        _dialogService.ShowError(
                            $"'{dockerNetworkName}' is not a user-managed overlay network. " +
                            "Select an overlay network other than the built-in ingress network.",
                            "External Overlay Network");
                        return;
                    }

                    networkId = existingNetwork.Id;
                    options.Driver = existingNetwork.Driver;
                    options.ComposeNetworkName = existingNetwork.Name;
                }
                else
                {
                    options.Driver = "overlay";
                    options.Labels["com.dockerdiagram.managed"] = "true";
                    options.Labels["com.dockerdiagram.sheet"] = creationSheet.SheetId;
                    options.Labels["com.dockerdiagram.binding"] = networkBindingId;
                    networkId = await networkService.CreateNetworkAsync(options);
                }

                var group = new GroupViewModel(
                    x,
                    y,
                    Math.Max(GroupViewModel.MinimumWidth, width),
                    Math.Max(GroupViewModel.MinimumHeight, height),
                    networkService,
                    _dialogService,
                    options.Name,
                    GroupType.Network)
                {
                    Driver = "overlay",
                    Subnet = options.Subnet,
                    Gateway = options.Gateway,
                    IpRange = options.IpRange,
                    Internal = options.Internal,
                    Attachable = options.Attachable,
                    EnableIPv6 = options.EnableIPv6,
                    External = options.External,
                    ComposeNetworkName = options.ComposeNetworkName,
                    ComposeRawNetworkYaml = options.ComposeRawNetworkYaml,
                    Labels = new Dictionary<string, string>(options.Labels),
                    DriverOptions = new Dictionary<string, string>(options.DriverOptions),
                    AuxAddresses = new Dictionary<string, string>(options.AuxAddresses),
                    RuntimeKind = RuntimeKind.DockerSwarm,
                    ResourceKind = RuntimeResourceKind.SwarmOverlayNetwork,
                    SyncBindingId = networkBindingId,
                    BindingState = RuntimeBindingState.Bound,
                    RuntimeResourceId = networkId,
                    ResourceOwnership = options.External
                        ? DiagramResourceOwnership.ExternalReference
                        : DiagramResourceOwnership.Managed,
                    OwnershipLabel = options.External ? string.Empty : networkBindingId,
                    ResourceSyncState = DiagramResourceSyncState.Synchronized,
                    HasEverApplied = true,
                    LastSyncVerifiedAtUtc = DateTime.UtcNow,
                    IsDockerConnected = true,
                    ParentSheet = creationSheet
                };

                creationSheet.AddGroup(group);
                await creationSheet.RefreshGroupContainmentAsync(group);
                creationSheet.UpdateGroupLayering();
                IsModified = true;
                RecordAdditionsFromSnapshot(
                    creationSheet,
                    historyBefore,
                    options.External
                        ? $"Add overlay network {options.Name}"
                        : $"Create overlay network {options.Name}",
                    affectsDocker: false);
                if (ReferenceEquals(ActiveSheet, creationSheet))
                    await RefreshRuntimeResourcesAsync();
            }
            catch (Exception ex)
            {
                _dialogService.ShowError(
                    $"Failed to create overlay network '{options.Name}':\n{ex.GetBaseException().Message}",
                    "Overlay Network Create Error");
            }
        }

        private async Task CreateDeferredNetworkGroupAsync(
            SheetViewModel sheet,
            NetworkCreateOptions options,
            double x,
            double y,
            double width,
            double height,
            RuntimeResourceKind resourceKind,
            DiagramHistoryService.DiagramState historyBefore)
        {
            bool isSwarmOverlay = resourceKind == RuntimeResourceKind.SwarmOverlayNetwork;
            var group = new GroupViewModel(
                x,
                y,
                Math.Max(GroupViewModel.MinimumWidth, width),
                Math.Max(GroupViewModel.MinimumHeight, height),
                sheet.DockerService,
                _dialogService,
                options.Name,
                GroupType.Network)
            {
                ParentSheet = sheet,
                RuntimeKind = isSwarmOverlay ? RuntimeKind.DockerSwarm : RuntimeKind.DockerEngine,
                ResourceKind = resourceKind,
                BindingState = RuntimeBindingState.Draft,
                Driver = isSwarmOverlay
                    ? "overlay"
                    : string.IsNullOrWhiteSpace(options.Driver) ? "bridge" : options.Driver,
                Subnet = options.Subnet,
                Gateway = options.Gateway,
                IpRange = options.IpRange,
                Internal = options.Internal,
                Attachable = isSwarmOverlay || options.Attachable,
                EnableIPv6 = options.EnableIPv6,
                External = options.External,
                ComposeNetworkName = options.ComposeNetworkName,
                ComposeRawNetworkYaml = options.ComposeRawNetworkYaml,
                Labels = new Dictionary<string, string>(options.Labels),
                DriverOptions = new Dictionary<string, string>(options.DriverOptions),
                AuxAddresses = new Dictionary<string, string>(options.AuxAddresses),
                IsDockerConnected = false
            };

            sheet.AddGroup(group);
            await sheet.RefreshGroupContainmentAsync(group);
            sheet.UpdateGroupLayering();
            IsModified = true;
            RecordAdditionsFromSnapshot(
                sheet,
                historyBefore,
                $"Add deferred network {group.DockerNetworkName}",
                affectsDocker: false);
        }

        public async Task CreateNewVolumeNodeAsync(string name, string driver, double x, double y)
        {
            await CreateNewVolumeNodeAsync(VolumeCreateOptions.Basic(name, driver), x, y);
        }

        public async Task CreateNewVolumeNodeAsync(VolumeCreateOptions options, double x, double y, SheetViewModel? targetSheet = null, bool stageOnly = false)
        {
            SheetViewModel? creationSheet = targetSheet ?? ActiveSheet;
            if (creationSheet == null) return;
            if (creationSheet.IsDiagramInteractionLocked) return;
            if (!EnsureStandaloneDockerDesignSheet(creationSheet, "Docker 볼륨 설계")) return;
            IContainerService containerService = creationSheet.DockerService;
            IVolumeService volumeService = creationSheet.DockerService;
            var historyBefore = CaptureDiagramState(creationSheet);
            string displayName = options.Name.Trim();
            string dockerVolumeName = options.EffectiveDockerVolumeName.Trim();
            string driver = string.IsNullOrWhiteSpace(options.Driver) ? "local" : options.Driver.Trim();
            options.Name = displayName;
            options.DockerVolumeName = dockerVolumeName;
            options.Driver = driver;

            bool deferDockerMutation = stageOnly || ShouldDeferDiagramResourceMutation(creationSheet);
            var resolvedNames = await _resourceNames.ResolveVolumeNamesAsync(
                creationSheet,
                volumeService,
                displayName,
                dockerVolumeName,
                options.External,
                queryRuntime: !deferDockerMutation);
            if (resolvedNames == null) return;
            displayName = resolvedNames.Value.DisplayName;
            dockerVolumeName = resolvedNames.Value.DockerName;
            options.Name = displayName;
            options.DockerVolumeName = dockerVolumeName;

            if (deferDockerMutation)
            {
                NodeViewModel deferred = DiagramNodeFactory.CreateVolume(
                    containerService,
                    volumeService,
                    _dialogService,
                    displayName,
                    x,
                    y,
                    isConnected: false);
                deferred.ParentSheet = creationSheet;
                deferred.RuntimeKind = RuntimeKind.DockerEngine;
                deferred.ResourceKind = RuntimeResourceKind.DockerVolume;
                deferred.BindingState = RuntimeBindingState.Draft;
                deferred.DockerVolumeName = dockerVolumeName;
                deferred.Driver = driver;
                deferred.ImageName = driver;
                deferred.VolumeExternal = options.External;
                deferred.VolumeLabels = new Dictionary<string, string>(options.Labels);
                deferred.VolumeDriverOptions = new Dictionary<string, string>(options.DriverOptions);
                deferred.DetailStatus = options.External
                    ? "외부 볼륨 확인 대기"
                    : "Docker 반영 대기";
                deferred.StatusColor = StatusColors.Pending;
                creationSheet.Nodes.Add(deferred);
                IsModified = true;
                RecordAdditionsFromSnapshot(
                    creationSheet,
                    historyBefore,
                    $"Add deferred volume {dockerVolumeName}",
                    affectsDocker: false);
                return;
            }

            NodeViewModel node = DiagramNodeFactory.CreateVolume(
                containerService,
                volumeService,
                _dialogService,
                $"{displayName} (Creating...)",
                x,
                y,
                isConnected: false);
            node.ParentSheet = creationSheet;
            node.RuntimeKind = RuntimeKind.DockerEngine;
            node.ResourceKind = RuntimeResourceKind.DockerVolume;
            node.BindingState = RuntimeBindingState.Applying;
            node.ImageName = driver;
            node.SetLifecycleState(RuntimeLifecycleState.Creating);
            creationSheet.Nodes.Add(node);
            if (!options.External)
            {
                options.Labels["com.dockerdiagram.managed"] = "true";
                options.Labels["com.dockerdiagram.sheet"] = creationSheet.SheetId;
                options.Labels["com.dockerdiagram.binding"] = node.SyncBindingId;
            }
            Func<Task> retryVolumeCreation = async () =>
            {
                await CreateNewVolumeNodeAsync(options, x, y, creationSheet);
            };

            try
            {
                if (options.External)
                {
                    var existing = await volumeService.InspectVolumeAsync(dockerVolumeName);
                    driver = string.IsNullOrWhiteSpace(existing.Driver) ? driver : existing.Driver;
                    node.VolumeRuntimeVersion = DiagramSynchronizationOwnership.CreateVolumeVersion(existing.CreatedAt, existing.Labels);
                }
                else
                {
                    await volumeService.CreateVolumeAsync(options);
                    node.VolumeRuntimeVersion = await DiagramSynchronizationOwnership.TryReadVolumeVersionAsync(
                        volumeService, dockerVolumeName);
                }

                node.Name = displayName;
                node.DockerVolumeName = dockerVolumeName;
                node.RuntimeResourceId = dockerVolumeName;
                node.BindingState = RuntimeBindingState.Bound;
                node.ResourceOwnership = options.External
                    ? DiagramResourceOwnership.ExternalReference
                    : DiagramResourceOwnership.Managed;
                node.OwnershipLabel = options.External ? string.Empty : node.SyncBindingId;
                node.ResourceSyncState = DiagramResourceSyncState.Synchronized;
                node.HasEverApplied = true;
                node.LastSyncVerifiedAtUtc = DateTime.UtcNow;
                node.VolumeExternal = options.External;
                node.VolumeLabels = new Dictionary<string, string>(options.Labels);
                node.VolumeDriverOptions = new Dictionary<string, string>(options.DriverOptions);
                node.ContainerId = "";
                node.Driver = driver;
                node.ImageName = driver;
                node.SetDockerConnection(true);

                node.ClearCreationFailure();
                node.EndCreating();
                node.StatusColor = "#E67E22";
                RecordAdditionsFromSnapshot(
                    creationSheet,
                    historyBefore,
                    options.External ? $"Add external volume {dockerVolumeName}" : $"Create volume {dockerVolumeName}",
                    !options.External && History.IncludeDockerResourceHistory);
            }
            catch (Exception ex)
            {
                node.MarkCreationFailed($"볼륨 생성 실패:\n{ex.Message}", retryVolumeCreation);
                _dialogService.ShowMessage($"볼륨 생성 실패: {ex.Message}");
            }
        }

        public async Task<bool> ConnectVolumeToContainerAsync(
            NodeViewModel containerNode,
            NodeViewModel volumeNode,
            string? requestedMountPath = null,
            string? requestedOwner = null)
        {
            string mountPath;
            string owner;
            if (string.IsNullOrWhiteSpace(requestedMountPath))
            {
                if (!_dialogService.TryShowMountDialog(out mountPath, out owner)) return false;
            }
            else
            {
                mountPath = requestedMountPath.Trim();
                owner = requestedOwner ?? string.Empty;
            }

            IContainerService containerService = containerNode.ParentSheet?.DockerService
                                                 ?? ActiveSheet?.DockerService
                                                 ?? _defaultDockerService;
            var mount = new ContainerMountSpec
            {
                Source = volumeNode.MountVolumeName,
                Target = mountPath
            };
            return await ChangeContainerMountAsync(
                containerNode, containerService, mount, _dialogService, attach: true, owner: owner);
        }

        internal async Task<bool> ChangeContainerMountAsync(
            NodeViewModel containerNode,
            IContainerService containerService,
            ContainerMountSpec mount,
            IDialogService dialogService,
            bool attach,
            string owner = "")
        {
            using IDisposable? runtimeMutation = containerNode.ParentSheet?.BeginRuntimeMutation();
            string containerId = containerNode.ContainerId;
            string mountPath = ContainerMountParser.NormalizeMountTarget(mount.Target);
            bool changeOwner = attach && !string.IsNullOrWhiteSpace(owner);

            bool keepBackup = false;
            bool originalRemoved = false;
            bool wasRunning = false;
            bool hasMountBackup = false;
            string? snapshotImageId = null;
            string? replacementId = null;
            ContainerInspectResponse? inspect = null;
            string tempHostPath = Path.Combine(Path.GetTempPath(), "docker_backup_" + Guid.NewGuid());

            dialogService.SetBusyCursor(true);

            try
            {
                inspect = await containerService.InspectContainerAsync(containerId);
                if (inspect.HostConfig?.AutoRemove == true)
                {
                    throw new InvalidOperationException(
                        attach
                            ? "--rm(AutoRemove) 컨테이너는 중지 시 즉시 삭제되므로 안전한 볼륨 연결을 지원하지 않습니다."
                            : "--rm(AutoRemove) 컨테이너는 중지 시 즉시 삭제되므로 안전한 마운트 해제를 지원하지 않습니다.");
                }

                if (attach && inspect.Mounts?.FirstOrDefault(existing =>
                        existing.Destination != null &&
                        ContainerMountParser.MountTargetsEqual(existing.Destination, mountPath)) is { } existingTarget)
                {
                    if (MatchesObservedMount(existingTarget, mount))
                        return true;

                    throw new InvalidOperationException(
                        $"컨테이너 경로 '{mountPath}'에는 이미 다른 마운트가 연결되어 있습니다.");
                }

                wasRunning = inspect.State?.Running == true;
                if (!attach && inspect.Mounts?.Any(existing => MatchesObservedMount(existing, mount)) != true)
                {
                    dialogService.ShowError(
                        $"컨테이너에서 '{mount.Source} → {mountPath}' 마운트를 찾을 수 없습니다.",
                        "마운트 연결 해제");
                    return false;
                }

                if (wasRunning)
                    await containerService.StopContainerAsync(containerId);
                if (!Directory.Exists(tempHostPath))
                    Directory.CreateDirectory(tempHostPath);

                try
                {
                    await containerService.CopyFromContainerAsync(
                        containerId,
                        mountPath,
                        tempHostPath,
                        LifetimeToken);
                    hasMountBackup = true;
                }
                catch (Exception ex) when (
                    attach && (ex is not OperationCanceledException || !LifetimeToken.IsCancellationRequested))
                {
                    if (DockerErrorClassifier.IsNotFound(ex))
                    {
                        AppLog.Info($"'{mountPath}' 경로가 컨테이너에 아직 없어 마운트 백업을 생략했습니다.");
                    }
                    else
                    {
                        bool proceed = dialogService.ShowConfirm(
                            $"기존 데이터 백업 중 예상치 못한 오류가 발생했습니다.\n" +
                            $"이대로 진행하면 컨테이너 내부의 기존 데이터가 유실될 위험이 있습니다.\n\n" +
                            $"[오류 내용]\n{ex.Message}\n\n" +
                            $"위험을 감수하고 데이터 없이 마운트를 강행하시겠습니까?",
                            "⚠️ 데이터 백업 실패 경고"
                        );

                        if (!proceed)
                        {
                            if (wasRunning)
                                await containerService.StartContainerAsync(containerId);
                            return false;
                        }
                    }
                }

                var binds = inspect.HostConfig?.Binds?.ToList() ?? [];
                List<Mount>? mounts = null;
                if (attach)
                {
                    binds.Add($"{mount.Source}:{mountPath}");
                }
                else
                {
                    binds.RemoveAll(bind => IsMatchingLegacyMount(bind, mount));
                    mounts = inspect.HostConfig?.Mounts?
                        .Where(existing => !MatchesConfiguredMount(mount, ContainerMountMapper.ParseKind(existing.Type),
                            existing.Source, existing.Target))
                        .ToList();
                }

                snapshotImageId = await ContainerReplacementRecovery.CaptureWritableLayerAsync(
                    containerService, containerId, inspect, LifetimeToken);
                LifetimeToken.ThrowIfCancellationRequested();
                await containerService.RemoveContainerAsync(containerId);
                originalRemoved = true;

                replacementId = await containerService.RecreateContainerFromInspectAsync(
                    inspect.Name,
                    inspect,
                    binds,
                    startContainer: wasRunning || changeOwner,
                    mounts: mounts);

                if (hasMountBackup)
                {
                    string folderName = Path.GetFileName(mountPath.TrimEnd('/'));
                    string actualSourcePath = Path.Combine(tempHostPath, folderName);
                    await containerService.CopyToContainerAsync(
                        replacementId,
                        Directory.Exists(actualSourcePath) ? actualSourcePath : tempHostPath,
                        mountPath,
                        LifetimeToken);
                }

                if (changeOwner)
                {
                    string quotedPath = "'" + mountPath.Replace("'", "'\"'\"'") + "'";
                    ExecCommandResult result = await containerService.ExecuteCommandWithOutputAsync(
                        replacementId,
                        $"chown -R {owner} {quotedPath}",
                        LifetimeToken);
                    if (result.ExitCode != 0)
                        throw new InvalidOperationException($"볼륨 소유권 변경 실패: {result.Stderr}");

                    if (!wasRunning)
                        await containerService.StopContainerAsync(replacementId);
                }

                ContainerReplacementRecovery.UpdateContainerIdentity(containerNode, containerId, replacementId);
                await containerNode.RefreshDetailsAsync();

                dialogService.ShowMessage(attach
                    ? "볼륨 연결 완료!"
                    : "마운트 연결 해제 및 컨테이너 재생성이 완료되었습니다.");
                return true;
            }
            catch (Exception ex)
            {
                ContainerRecoveryResult recovery = await ContainerReplacementRecovery.RecoverAsync(
                    containerNode,
                    containerService,
                    containerId,
                    inspect,
                    originalRemoved,
                    wasRunning,
                    replacementId);
                keepBackup = recovery.KeepBackup;
                if (recovery.CleanupOperation != null && containerNode.ParentSheet != null)
                {
                    RegisterAndShowResidualCleanup(
                        recovery.CleanupOperation,
                        containerNode.ParentSheet);
                }

                string backupMessage = keepBackup && Directory.Exists(tempHostPath)
                    ? $"\n\n백업: {tempHostPath}"
                    : string.Empty;
                if (keepBackup && originalRemoved && snapshotImageId != null)
                    backupMessage += $"\n컨테이너 백업 이미지: {snapshotImageId}";
                string errorPrefix = attach ? "오류 발생" : "해제 중 오류 발생";
                dialogService.ShowMessage(
                    $"{errorPrefix}: {ex.GetBaseException().Message}{recovery.UserMessage}{backupMessage}");
                return false;
            }
            finally
            {
                if (!originalRemoved)
                    await ContainerReplacementRecovery.RemoveUnusedSnapshotAsync(
                        containerService, containerId, snapshotImageId);
                dialogService.SetBusyCursor(false);
                if (!keepBackup)
                    ContainerReplacementRecovery.DeleteTemporaryDirectory(tempHostPath);
            }
        }

        private static bool MatchesObservedMount(MountPoint observed, ContainerMountSpec mount)
        {
            MountKind? kind = ContainerMountMapper.ParseKind(observed.Type);
            string source = kind == MountKind.Volume ? observed.Name : observed.Source;
            return MatchesMount(mount, kind, source, observed.Destination);
        }

        private static bool MatchesMount(ContainerMountSpec mount, MountKind? kind, string? source, string? target) =>
            mount.Kind == kind &&
            target != null && ContainerMountParser.MountTargetsEqual(mount.Target, target) &&
            !string.IsNullOrWhiteSpace(source) &&
            (kind == MountKind.Bind
                ? ContainerMountParser.HostPathsEqual(mount.Source, source)
                : string.Equals(mount.Source, source, StringComparison.Ordinal));

        private static bool MatchesConfiguredMount(ContainerMountSpec mount, MountKind? kind, string? source, string? target) =>
            MatchesMount(mount, kind, source, target) ||
            // inspect가 실제 볼륨 이름을 확인한 뒤에는 익명 볼륨 선언의 빈 source도 해제할 수 있습니다.
            (mount.Kind == MountKind.Volume && kind == MountKind.Volume && string.IsNullOrWhiteSpace(source) &&
             target != null && ContainerMountParser.MountTargetsEqual(mount.Target, target));

        private static bool IsMatchingLegacyMount(string value, ContainerMountSpec mount)
        {
            try
            {
                ContainerMountSpec parsed = ContainerMountParser.ParseLegacy(value);
                return MatchesConfiguredMount(mount, parsed.Kind, parsed.Source, parsed.Target);
            }
            catch (FormatException)
            {
                return false;
            }
        }
    }
}
