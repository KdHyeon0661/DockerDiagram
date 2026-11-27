using DockerDiagram.Common;
using DockerDiagram.Models;
using DockerDiagram.ViewModels;

namespace DockerDiagram.ApplicationServices
{
    internal sealed class DockerTopologyCheckpoint
    {
        private readonly Dictionary<DockerSheetResourceKey, ContainerState> _containers = [];
        private readonly HashSet<DockerSheetResourceKey> _volumes;
        private readonly HashSet<DockerSheetResourceKey> _networks;

        private DockerTopologyCheckpoint(DockerRuntimeInventory inventory)
        {
            foreach (DockerContainer container in inventory.Containers!)
            {
                DockerSheetResourceKey key = DockerSheetResourceKey.For(container);
                _containers.TryAdd(key, new ContainerState(container));
            }
            _volumes = inventory.Volumes!.Select(DockerSheetResourceKey.For).Where(key => key.IsValid).ToHashSet();
            _networks = inventory.Networks!.Where(network => !DockerNetworkSafety.IsProtected(network.Name, network.Ingress))
                .Select(DockerSheetResourceKey.For).Where(key => key.IsValid).ToHashSet();
        }

        internal static DockerTopologyCheckpoint? Capture(DockerRuntimeInventory inventory) =>
            inventory is { Containers: not null, Volumes: not null, Networks: not null }
                ? new DockerTopologyCheckpoint(inventory)
                : null;

        internal bool HasSameTopology(DockerTopologyCheckpoint other) =>
            _volumes.SetEquals(other._volumes) && _networks.SetEquals(other._networks) &&
            _containers.Count == other._containers.Count &&
            _containers.Keys.All(key => HasSameContainer(other, key));

        internal bool HasSameAttachments(DockerTopologyCheckpoint other, SheetViewModel sheet)
        {
            foreach (NodeViewModel node in sheet.Nodes)
            {
                DockerSheetResourceKey key = DockerSheetResourceKey.For(node);
                if (key.Kind == RuntimeResourceKind.DockerContainer && !HasSameContainer(other, key))
                    return false;
            }
            return true;
        }

        private bool HasSameContainer(DockerTopologyCheckpoint other, DockerSheetResourceKey key)
        {
            bool exists = _containers.TryGetValue(key, out ContainerState? current);
            bool existed = other._containers.TryGetValue(key, out ContainerState? previous);
            return exists == existed && (!exists || current!.Matches(previous!));
        }

        private sealed class ContainerState(DockerContainer container)
        {
            private readonly VolumeMount[]? _mounts = container.ObservedMounts?
                .Where(mount => mount.Kind == MountKind.Volume).Select(VolumeMount.For).ToArray();
            private readonly DockerSheetResourceKey[]? _networks = container.ObservedNetworks?
                .Where(network => !DockerNetworkSafety.IsProtected(network.Name))
                .Select(network => DockerSheetResourceKey.Network(network.Id)).ToArray();

            internal bool Matches(ContainerState other) =>
                SameSection(_mounts, other._mounts) && SameSection(_networks, other._networks);

            private static bool SameSection<T>(T[]? first, T[]? second) where T : struct, IEquatable<T> =>
                first == null ? second == null : second != null && first.AsSpan().SequenceEqual(second);
        }

        private readonly record struct VolumeMount(string Target, string Source, bool ReadOnly, bool NoCopy)
        {
            internal static VolumeMount For(ContainerMountSpec mount) =>
                new(mount.Target, mount.Source, mount.ReadOnly, mount.VolumeNoCopy);
        }

        internal sealed class SheetState
        {
            private readonly bool _syncEnabled;
            private readonly long _mutationRevision;
            private readonly ItemState[] _items;
            private readonly (GroupViewModel Group, NodeViewModel Node)[] _members;
            private readonly MountConnection[] _connections;
            private readonly (NodeViewModel Node, VolumeMount Mount)[] _mounts;
            private readonly DockerSheetResourceKey[] _pendingDeletions;

            internal SheetState(SheetViewModel sheet)
            {
                _syncEnabled = sheet.IsSyncEnabled;
                _mutationRevision = sheet.RuntimeMutationRevision;
                _items = GetItems(sheet).ToArray();
                _members = GetMembers(sheet).ToArray();
                _connections = GetMountConnections(sheet).ToArray();
                _mounts = GetVolumeMounts(sheet).ToArray();
                _pendingDeletions = GetPendingDeletions(sheet).ToArray();
            }

            internal bool Matches(SheetViewModel sheet) =>
                _syncEnabled == sheet.IsSyncEnabled && _mutationRevision == sheet.RuntimeMutationRevision &&
                _items.SequenceEqual(GetItems(sheet)) && _members.SequenceEqual(GetMembers(sheet)) &&
                _connections.SequenceEqual(GetMountConnections(sheet)) &&
                _mounts.SequenceEqual(GetVolumeMounts(sheet)) &&
                _pendingDeletions.SequenceEqual(GetPendingDeletions(sheet));

            private static IEnumerable<ItemState> GetItems(SheetViewModel sheet) =>
                sheet.Nodes.Cast<ConnectableItemViewModel>().Concat(sheet.Groups)
                    .Select(item => new ItemState(item, DockerSheetResourceKey.For(item), item.HasPendingSyncChange,
                        item.X, item.Y, item.Width, item.Height,
                        item is NodeViewModel node ? node.Type : null,
                        item switch
                        {
                            NodeViewModel { Type: NodeType.Volume } volume => volume.MountVolumeName,
                            NodeViewModel { Type: NodeType.HostPath } path => path.HostPath,
                            _ => string.Empty
                        }));

            private static IEnumerable<(GroupViewModel, NodeViewModel)> GetMembers(SheetViewModel sheet) =>
                sheet.Groups.SelectMany(group => group.ContainedNodes.Select(node => (group, node)));

            private static IEnumerable<MountConnection> GetMountConnections(SheetViewModel sheet) =>
                sheet.Connectors.Where(connector => connector.RelationType == RelationType.VolumeMount)
                    .Select(connector => new MountConnection(connector.Source, connector.Target, connector.MountPath,
                        connector.MountKind, connector.MountReadOnly, connector.MountOptions));

            private static IEnumerable<(NodeViewModel, VolumeMount)> GetVolumeMounts(SheetViewModel sheet) =>
                sheet.Nodes.SelectMany(node => node.MountSpecifications
                    .Where(mount => mount.Kind == MountKind.Volume).Select(mount => (node, VolumeMount.For(mount))));

            private static IEnumerable<DockerSheetResourceKey> GetPendingDeletions(SheetViewModel sheet) =>
                sheet.ResourceBindings.Where(binding => binding.IsPendingDeletion).Select(DockerSheetResourceKey.For);

            private readonly record struct ItemState(
                ConnectableItemViewModel Item, DockerSheetResourceKey Key, bool Pending,
                double X, double Y, double Width, double Height, NodeType? Type, string StorageSource);

            private readonly record struct MountConnection(
                IConnectableItem Source, IConnectableItem Target, string? Path, MountKind Kind, bool ReadOnly, string Options);
        }
    }
}
