using DockerDiagram.Common;
using DockerDiagram.Contracts;
using DockerDiagram.Models;
using DockerDiagram.ViewModels;

namespace DockerDiagram.ApplicationServices
{
    public sealed class SwarmStackSheetSynchronizer
    {
        public static async Task<SwarmStackRuntimeSnapshot> SynchronizeAsync(
            SheetViewModel sheet,
            SwarmStackSheetState state,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(sheet);
            ArgumentNullException.ThrowIfNull(state);
            if (sheet.RuntimeKind != RuntimeKind.DockerSwarm || sheet.DockerService is not ISwarmService swarmService)
                throw new InvalidOperationException("활성 Swarm Manager 시트가 아닙니다.");

            string stackName = state.RuntimeStackName;
            DateTimeOffset? deployedAt = state.LastDeployedAt;
            if (!deployedAt.HasValue)
                return new SwarmStackRuntimeSnapshot(stackName, [], 0, 0);

            IReadOnlyList<DockerContainer> allServices = await swarmService
                .GetSwarmServicesAsync()
                .WaitAsync(cancellationToken);
            if (!string.Equals(stackName, state.RuntimeStackName, StringComparison.Ordinal) ||
                deployedAt != state.LastDeployedAt)
                throw new InvalidOperationException("조회하는 동안 Stack 배포 대상이 바뀌었습니다. 다시 조회하세요.");

            IReadOnlyList<DockerContainer> stackServices = SwarmStackServiceSelector.Select(allServices, stackName);
            ReconcileNodes(sheet, stackName, stackServices);

            ulong desired = 0;
            ulong running = 0;
            foreach (DockerContainer service in stackServices)
            {
                desired += service.SwarmDesiredReplicas;
                running += service.SwarmRunningReplicas;
            }
            var snapshot = new SwarmStackRuntimeSnapshot(stackName, stackServices, desired, running);
            state.RuntimeSummary = snapshot.Summary;
            switch (stackServices.Count, state.DeployState)
            {
                case (0, SwarmStackDeployState.Deployed):
                    state.DeployState = SwarmStackDeployState.Missing;
                    break;
                case (> 0, not SwarmStackDeployState.Deploying):
                    state.DeployState = SwarmStackDeployState.Deployed;
                    break;
            }
            return snapshot;
        }

        public static async Task<SwarmStackRuntimeSnapshot> WaitForDeploymentAsync(
            SheetViewModel sheet,
            SwarmStackSheetState state,
            CancellationToken cancellationToken = default)
        {
            SwarmStackRuntimeSnapshot snapshot = new(state.RuntimeStackName, Array.Empty<DockerContainer>(), 0, 0);
            for (int attempt = 0; attempt < 9; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                snapshot = await SynchronizeAsync(sheet, state, cancellationToken);
                if (snapshot.Services.Count > 0) return snapshot;
                if (attempt < 8) await Task.Delay(SwarmOperationTiming.StackSyncRetryDelay, cancellationToken);
            }
            return snapshot;
        }

        public static void MarkRemoved(SheetViewModel sheet, SwarmStackSheetState state)
        {
            foreach (NodeViewModel node in StackNodes(sheet, state.RuntimeStackName))
            {
                node.BindingState = RuntimeBindingState.Missing;
                node.ApplyRuntimeState(
                    RuntimeConnectionState.Disconnected,
                    RuntimeLifecycleState.Unknown);
                node.StatusColor = StatusColors.Unknown;
                node.DetailStatus = "Stack removed";
            }
            state.DeployState = SwarmStackDeployState.Missing;
            state.RuntimeSummary = "Stack removed";
        }

        private static void ReconcileNodes(
            SheetViewModel sheet,
            string stackName,
            IReadOnlyList<DockerContainer> services)
        {
            List<NodeViewModel> existing = StackNodes(sheet, stackName).ToList();
            var byId = existing.Where(node => !string.IsNullOrWhiteSpace(node.ContainerId))
                .ToLookup(node => node.ContainerId, StringComparer.Ordinal);
            var byName = existing.ToLookup(node => node.Name, StringComparer.Ordinal);
            var matched = new HashSet<NodeViewModel>();
            var seenServiceIds = new HashSet<string>(StringComparer.Ordinal);

            for (int index = 0; index < services.Count; index++)
            {
                DockerContainer service = services[index];
                if (string.IsNullOrWhiteSpace(service.Id) || !seenServiceIds.Add(service.Id))
                    continue;

                NodeViewModel? node = byId[service.Id].FirstOrDefault();
                if (node == null)
                {
                    NodeViewModel? previous = byName[service.Name].LastOrDefault();
                    double x = previous == null ? 140 + (index % 4) * 210 : previous.X + previous.Width + 30;
                    double y = previous?.Y ?? 120 + (index / 4) * 130;
                    node = sheet.PlaceNodeAt(service, x, y);
                }

                ApplyService(node, service, stackName);
                matched.Add(node);
            }

            foreach (NodeViewModel stale in existing.Where(node => !matched.Contains(node)))
            {
                stale.BindingState = RuntimeBindingState.Missing;
                stale.ApplyRuntimeState(RuntimeConnectionState.Disconnected, RuntimeLifecycleState.Unknown);
                stale.StatusColor = StatusColors.Unknown;
                stale.DetailStatus = "Service missing from stack namespace";
            }
        }

        private static IEnumerable<NodeViewModel> StackNodes(SheetViewModel sheet, string stackName) =>
            sheet.Nodes.Where(node =>
                node.IsSwarmService &&
                string.Equals(node.ComposeProjectName, stackName, StringComparison.OrdinalIgnoreCase));

        private static void ApplyService(NodeViewModel node, DockerContainer service, string stackName)
        {
            node.Name = service.Name;
            node.ContainerId = service.Id;
            node.RuntimeResourceId = service.Id;
            node.ImageName = service.Image;
            node.ComposeProjectName = stackName;
            node.ComposeServiceName = service.ComposeServiceName;
            node.IsSwarmService = true;
            node.RuntimeKind = RuntimeKind.DockerSwarm;
            node.ResourceKind = RuntimeResourceKind.SwarmService;
            node.BindingState = RuntimeBindingState.Bound;
            node.ApplyRuntimeState(
                RuntimeConnectionState.Connected,
                service.State.Equals("running", StringComparison.OrdinalIgnoreCase)
                    ? RuntimeLifecycleState.Running
                    : RuntimeLifecycleState.Stopped,
                service.Ports);
            node.StatusColor = service.StateColor;
            node.DetailStatus = service.Ports;
            node.PortInfo = service.Ports;
            node.SwarmMode = service.SwarmMode;
            node.SwarmDesiredReplicas = service.SwarmDesiredReplicas;
            node.SwarmRunningReplicas = service.SwarmRunningReplicas;
            node.TargetSwarmReplicas = service.SwarmDesiredReplicas;
        }
    }
}
