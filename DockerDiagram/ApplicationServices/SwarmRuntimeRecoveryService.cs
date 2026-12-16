using DockerDiagram.Common;
using DockerDiagram.Diagram;
using DockerDiagram.Models;
using DockerDiagram.ViewModels;

namespace DockerDiagram.ApplicationServices
{
    internal static class SwarmRuntimeRecoveryService
    {
        public static void Reconcile(SheetViewModel sheet, DockerRuntimeInventory observed)
        {
            if (sheet.IsRuntimeMutationInProgress || sheet.SyncCondition == SheetSyncCondition.Applying)
                return;

            using IDisposable trackingSuppression = sheet.SuppressSynchronizationTracking();
            if (observed.Containers != null)
                ReconcileServices(sheet, observed.Containers);
            if (observed.Networks != null)
                ReconcileNetworks(sheet, observed.Networks);
            if (observed.Secrets != null)
                ReconcileDataResources(sheet, SwarmDataResourceKind.Secret, observed.Secrets);
            if (observed.Configs != null)
                ReconcileDataResources(sheet, SwarmDataResourceKind.Config, observed.Configs);
        }

        private static void ReconcileServices(
            SheetViewModel sheet,
            IReadOnlyList<DockerContainer> services)
        {
            foreach (NodeViewModel node in sheet.Nodes.Where(IsSwarmServiceNode))
            {
                if (node.BindingState is RuntimeBindingState.Draft or RuntimeBindingState.Applying or RuntimeBindingState.Error)
                    continue;

                SwarmIdentityMatch<DockerContainer> match = SwarmRuntimeIdentityMatcher.Match(
                    services,
                    node.ContainerId,
                    node.Name,
                    service => service.Id,
                    service => service.Name);

                if (match.Resource == null || match.ReboundByName)
                {
                    MarkMissing(
                        node,
                        match.ReboundByName
                            ? "Service ID changed; synchronization plan confirmation required"
                            : "Service missing from manager snapshot");
                    continue;
                }

                DockerContainer service = match.Resource;
                bool preserveDesiredState = ShouldPreserveDesiredState(node);
                node.ContainerId = service.Id;
                node.BindingState = RuntimeBindingState.Bound;
                node.ApplyRuntimeState(
                    RuntimeConnectionState.Connected,
                    service.State.Equals("running", StringComparison.OrdinalIgnoreCase)
                        ? RuntimeLifecycleState.Running
                        : RuntimeLifecycleState.Stopped,
                    service.Ports);
                node.StatusColor = service.StateColor;
                node.DetailStatus = service.Ports;
                node.SwarmDesiredReplicas = service.SwarmDesiredReplicas;
                node.SwarmRunningReplicas = service.SwarmRunningReplicas;
                if (!preserveDesiredState)
                {
                    node.SwarmMode = service.SwarmMode;
                    node.TargetSwarmReplicas = service.SwarmDesiredReplicas;
                }
            }
        }

        private static void ReconcileNetworks(
            SheetViewModel sheet,
            IReadOnlyList<DockerNetworkGroup> networks)
        {
            foreach (GroupViewModel group in sheet.Groups.Where(IsSwarmOverlayGroup))
            {
                if (group.BindingState is RuntimeBindingState.Draft or RuntimeBindingState.Applying or RuntimeBindingState.Error)
                    continue;

                SwarmIdentityMatch<DockerNetworkGroup> match = SwarmRuntimeIdentityMatcher.Match(
                    networks,
                    group.DockerNetworkId,
                    group.DockerNetworkName,
                    network => network.Id,
                    network => network.Name);

                if (match.Resource == null ||
                    (match.ReboundByName && group.ResourceOwnership == DiagramResourceOwnership.Managed))
                {
                    group.BindingState = RuntimeBindingState.Missing;
                    group.IsDockerConnected = false;
                    continue;
                }

                group.RuntimeResourceId = match.Resource.Id;
                group.BindingState = RuntimeBindingState.Bound;
                group.IsDockerConnected = true;
                if (!ShouldPreserveDesiredState(group))
                    group.Driver = match.Resource.Driver;
            }
        }

        private static void ReconcileDataResources(
            SheetViewModel sheet,
            SwarmDataResourceKind kind,
            IReadOnlyList<SwarmDataResourceSnapshot> resources)
        {
            RuntimeResourceKind resourceKind = kind == SwarmDataResourceKind.Secret
                ? RuntimeResourceKind.SwarmSecret
                : RuntimeResourceKind.SwarmConfig;
            List<NodeViewModel> nodes = sheet.Nodes
                .Where(node => node.ResourceKind == resourceKind)
                .ToList();
            if (nodes.Count == 0) return;

            foreach (NodeViewModel node in nodes)
            {
                if (node.BindingState is RuntimeBindingState.Draft or RuntimeBindingState.Applying or RuntimeBindingState.Error)
                    continue;

                SwarmIdentityMatch<SwarmDataResourceSnapshot> match = SwarmRuntimeIdentityMatcher.Match(
                    resources,
                    node.ContainerId,
                    node.Name,
                    resource => resource.Id,
                    resource => resource.Name);

                if (match.Resource == null ||
                    (match.ReboundByName && node.ResourceOwnership == DiagramResourceOwnership.Managed))
                {
                    MarkMissing(
                        node,
                        match.ReboundByName
                            ? $"Swarm {kind} ID changed; synchronization plan confirmation required"
                            : $"Swarm {kind} missing from manager snapshot");
                    continue;
                }

                node.ContainerId = match.Resource.Id;
                node.BindingState = RuntimeBindingState.Bound;
                node.SetDockerConnection(true);
                node.StatusColor = kind == SwarmDataResourceKind.Secret ? "#C08A00" : "#4D7C6F";
                node.DetailStatus = $"Bound · {DockerIdFormatter.Shorten(match.Resource.Id)} · v{match.Resource.Version}";
            }
        }

        private static void MarkMissing(NodeViewModel node, string detail)
        {
            node.BindingState = RuntimeBindingState.Missing;
            node.ApplyRuntimeState(
                RuntimeConnectionState.Disconnected,
                RuntimeLifecycleState.Unknown);
            node.StatusColor = StatusColors.Unknown;
            node.DetailStatus = detail;
        }

        private static bool ShouldPreserveDesiredState(ConnectableItemViewModel item) =>
            item.BindingState == RuntimeBindingState.Draft ||
            item.ResourceOwnership == DiagramResourceOwnership.Managed ||
            item.ResourceSyncState is
                DiagramResourceSyncState.CreatePending or
                DiagramResourceSyncState.UpdatePending or
                DiagramResourceSyncState.Applying or
                DiagramResourceSyncState.Conflict or
                DiagramResourceSyncState.Failed;

        private static bool IsSwarmServiceNode(NodeViewModel node) =>
            node.IsSwarmService || node.ResourceKind == RuntimeResourceKind.SwarmService;

        private static bool IsSwarmOverlayGroup(GroupViewModel group) =>
            group.ResourceKind == RuntimeResourceKind.SwarmOverlayNetwork;
    }
}
