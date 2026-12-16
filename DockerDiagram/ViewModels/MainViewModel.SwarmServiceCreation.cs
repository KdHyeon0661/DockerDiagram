using DockerDiagram.ApplicationServices;
using DockerDiagram.Common;
using DockerDiagram.Contracts;
using DockerDiagram.Models;

namespace DockerDiagram.ViewModels
{
    public partial class MainViewModel
    {
        public async Task CreateSwarmServiceNodeAsync(
            SwarmServiceCreateOptions options,
            double x,
            double y,
            bool stageOnly = false)
        {
            ArgumentNullException.ThrowIfNull(options);
            options.Validate();

            SheetViewModel? creationSheet = ActiveSheet;
            if (creationSheet?.RuntimeKind != RuntimeKind.DockerSwarm)
            {
                _dialogService.ShowError("Swarm 서비스는 Docker Swarm 시트에서만 생성할 수 있습니다.", "Create Swarm Service");
                return;
            }
            if (creationSheet.IsDiagramInteractionLocked)
                return;
            bool deferDockerMutation = stageOnly || ShouldDeferDiagramResourceMutation(creationSheet);
            var mutationService = creationSheet.DockerService as ISwarmServiceMutationService;
            if (!deferDockerMutation && mutationService == null)
            {
                _dialogService.ShowError(
                    "현재 Swarm Manager 연결에서는 서비스 생성 기능을 사용할 수 없습니다.",
                    "Create Swarm Service");
                return;
            }

            SwarmServiceSpecOptions spec = options.Spec;
            if (deferDockerMutation && creationSheet.Nodes.Any(node => node.IsSwarmService &&
                string.Equals(node.Name, spec.Name, StringComparison.Ordinal)))
            {
                _dialogService.ShowError($"'{spec.Name}' 서비스가 이미 이 시트에 있습니다.", "Create Swarm Service");
                return;
            }

            if (!deferDockerMutation && SwarmIngressNetworkSupport.RequiresIngress(spec) &&
                !await EnsureSwarmIngressNetworkAsync(creationSheet))
            {
                return;
            }

            var historyBefore = CaptureDiagramState(creationSheet);
            ulong desiredReplicas = spec.Replicas ?? 0;
            var node = DiagramNodeFactory.CreateSwarmNode(
                creationSheet.DockerService,
                creationSheet.DockerService,
                _dialogService,
                new SwarmNodeSpec(
                    RuntimeResourceKind.SwarmService,
                    spec.Name,
                    spec.Image,
                    x,
                    y,
                    creationSheet,
                    RuntimeBindingState.Draft,
                    IsConnected: false));

            var managedLabels = new Dictionary<string, string>(spec.Labels)
            {
                ["com.dockerdiagram.managed"] = "true",
                ["com.dockerdiagram.sheet"] = creationSheet.SheetId,
                ["com.dockerdiagram.binding"] = node.SyncBindingId
            };
            spec = CopySwarmSpecWithLabels(spec, managedLabels);
            options = new SwarmServiceCreateOptions
            {
                Spec = spec,
                PlacementConstraints = options.PlacementConstraints,
                Secrets = options.Secrets,
                Configs = options.Configs
            };

            node.SwarmMode = SwarmServiceNodeProjection.ModeText(spec);
            node.SwarmDesiredReplicas = desiredReplicas;
            node.SwarmRunningReplicas = 0;
            node.TargetSwarmReplicas = desiredReplicas;
            node.PortBindings = SwarmServiceNodeProjection.PortBindings(spec);
            node.PortInfo = SwarmServiceNodeProjection.InitialSummary(spec);
            node.EnvironmentVariables = spec.EnvironmentVariables.ToList();
            node.RestartPolicy = SwarmServiceNodeProjection.RestartText(spec.RestartPolicy);
            node.SwarmServiceDesignJson = SwarmServiceDesignSerializer.Serialize(options);
            node.SwarmDesignManagesPlacement = true;
            node.ResourceOwnership = DiagramResourceOwnership.Managed;
            node.ApplyRuntimeState(RuntimeConnectionState.Disconnected, RuntimeLifecycleState.Stopped);
            node.DetailStatus = deferDockerMutation ? "동기화 대기" : "Creating";
            node.StatusColor = "#7652A8";

            creationSheet.Nodes.Add(node);
            IsModified = true;

            if (mutationService == null || deferDockerMutation)
            {
                RecordAdditionsFromSnapshot(creationSheet, historyBefore,
                    $"Add draft Swarm service {spec.Name}", affectsDocker: false);
                return;
            }

            async Task ApplyCreationAsync(bool revalidate)
            {
                if (revalidate && SwarmIngressNetworkSupport.RequiresIngress(spec) &&
                    !await EnsureSwarmIngressNetworkAsync(creationSheet))
                {
                    return;
                }

                node.BindingState = RuntimeBindingState.Applying;
                node.ClearCreationFailure();
                node.SetLifecycleState(RuntimeLifecycleState.Creating);
                node.SetCreationProgress(NodeOperationPhase.Creating, "Creating Swarm service...");

                SwarmServiceMutationResult result;
                try
                {
                    result = await mutationService.CreateSwarmServiceAsync(options);
                }
                catch (Exception ex)
                {
                    node.BindingState = RuntimeBindingState.Error;
                    string message = $"Swarm 서비스 생성 실패:\n{ex.GetBaseException().Message}";
                    node.MarkCreationFailed(
                        message,
                        () => ApplyCreationAsync(revalidate: true),
                        removeBeforeRetry: false);
                    _dialogService.ShowError(message, "Create Swarm Service");
                    return;
                }

                node.ContainerId = result.ServiceId;
                node.RuntimeResourceId = result.ServiceId;
                node.OwnershipLabel = node.SyncBindingId;
                node.ResourceSyncState = DiagramResourceSyncState.Synchronized;
                node.HasEverApplied = true;
                node.LastSyncVerifiedAtUtc = DateTime.UtcNow;
                node.BindingState = RuntimeBindingState.Bound;
                node.ClearCreationFailure();
                node.EndCreating();
                node.SetCreationProgress(NodeOperationPhase.Completed, "Swarm service created", 100);
                node.ApplyRuntimeState(RuntimeConnectionState.Connected, RuntimeLifecycleState.Running);
                node.StatusColor = StatusColors.Running;
                node.DetailStatus = SwarmServiceNodeProjection.InitialSummary(spec);

                RecordAdditionsFromSnapshot(
                    creationSheet,
                    historyBefore,
                    $"Create Swarm service {spec.Name}",
                    affectsDocker: History.IncludeDockerResourceHistory);

                try
                {
                    await RestoreExistingSwarmServiceTopologyAsync(creationSheet, node);
                    await node.RefreshSwarmServiceAsync();
                    if (ReferenceEquals(ActiveSheet, creationSheet))
                        await RefreshRuntimeResourcesAsync();
                }
                catch (Exception ex)
                {
                    _dialogService.ShowError(
                        $"서비스는 생성되었지만 다이어그램 관계 복원 또는 최신 상태 동기화에 실패했습니다:\n{ex.GetBaseException().Message}",
                        "Swarm Sync");
                }

                if (result.Warnings.Count > 0)
                {
                    _dialogService.ShowInfo(
                        $"Swarm 서비스가 생성되었습니다.\n\n경고:\n{string.Join("\n", result.Warnings)}",
                        "Create Swarm Service");
                }
            }

            await ApplyCreationAsync(revalidate: false);
        }

        private static SwarmServiceSpecOptions CopySwarmSpecWithLabels(
            SwarmServiceSpecOptions source,
            IReadOnlyDictionary<string, string> labels) =>
            new()
            {
                Name = source.Name,
                Image = source.Image,
                Mode = source.Mode,
                Replicas = source.Replicas,
                Command = source.Command,
                Arguments = source.Arguments,
                EnvironmentVariables = source.EnvironmentVariables,
                Labels = labels,
                PublishedPorts = source.PublishedPorts,
                Mounts = source.Mounts,
                Networks = source.Networks,
                RestartPolicy = source.RestartPolicy,
                UpdatePolicy = source.UpdatePolicy,
                RollbackPolicy = source.RollbackPolicy
            };

        private async Task<bool> EnsureSwarmIngressNetworkAsync(SheetViewModel sheet)
        {
            var networkService = (INetworkService)sheet.DockerService;
            List<DockerNetworkGroup> networks;
            try
            {
                networks = await networkService.GetNetworksAsync();
            }
            catch (Exception ex)
            {
                _dialogService.ShowError(
                    $"Swarm ingress 네트워크 상태를 확인할 수 없어 서비스를 생성하지 않았습니다.\n\n{ex.GetBaseException().Message}",
                    "Ingress Check Failed");
                return false;
            }

            if (SwarmIngressNetworkSupport.HasIngressNetwork(networks))
                return true;

            if (!_dialogService.ShowConfirm(
                    "이 서비스는 ingress publish mode를 사용하지만 Docker가 관리하는 ingress 네트워크가 없습니다.\n\n" +
                    "지금 routing mesh용 ingress 네트워크를 다시 생성할까요?",
                    "Repair Swarm Ingress"))
            {
                return false;
            }

            try
            {
                await networkService.CreateNetworkAsync(new NetworkCreateOptions
                {
                    Name = "ingress",
                    Driver = "overlay",
                    Ingress = true
                });
                networks = await networkService.GetNetworksAsync();
                if (!SwarmIngressNetworkSupport.HasIngressNetwork(networks))
                    throw new InvalidOperationException("Docker API가 ingress 네트워크 생성을 완료하지 못했습니다.");
                return true;
            }
            catch (Exception ex)
            {
                _dialogService.ShowError(
                    $"ingress 네트워크 복구에 실패하여 서비스를 생성하지 않았습니다.\n\n{ex.GetBaseException().Message}",
                    "Ingress Repair Failed");
                return false;
            }
        }
    }
}
