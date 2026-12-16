using System.Windows;
using DockerDiagram.Common;
using DockerDiagram.Diagram;
using DockerDiagram.Models;
using DockerDiagram.ViewModels;

namespace DockerDiagram.ApplicationServices
{
    internal readonly record struct DockerSheetResourceKey(RuntimeResourceKind Kind, string Id)
    {
        internal static DockerSheetResourceKey For(DockerResource resource) => resource switch
        {
            DockerContainer => Container(resource.Id),
            DockerVolume => Volume(resource.Name),
            DockerNetworkGroup => Network(resource.Id),
            _ => default
        };

        internal static DockerSheetResourceKey For(ConnectableItemViewModel item) => item switch
        {
            NodeViewModel { Type: NodeType.Container, IsSwarmService: false, IsKubernetesResource: false }
                node when !node.IsDraft => Container(node.ContainerId),
            NodeViewModel { Type: NodeType.Volume } volume
                when !volume.IsDraft && (!string.IsNullOrWhiteSpace(volume.RuntimeResourceId) ||
                                        volume.IsDockerConnected || volume.HasEverApplied)
                => Volume(volume.DockerVolumeIdentity),
            GroupViewModel { Type: GroupType.Network } group when !group.IsDraft &&
                (group.IsDockerConnected || group.HasEverApplied || !string.IsNullOrWhiteSpace(group.RuntimeResourceId)) &&
                !DockerNetworkSafety.IsProtected(group.DockerNetworkName, group.NetworkIngress) => Network(group.DockerNetworkId),
            _ => default
        };

        internal bool IsValid => !string.IsNullOrWhiteSpace(Id);
        internal static DockerSheetResourceKey Container(string id) => new(RuntimeResourceKind.DockerContainer, Normalize(id));
        internal static DockerSheetResourceKey Volume(string name) => new(RuntimeResourceKind.DockerVolume, name);
        internal static DockerSheetResourceKey Network(string id) => new(RuntimeResourceKind.DockerNetwork, Normalize(id));
        private static string Normalize(string value) => value.Trim().ToUpperInvariant();

        internal static DockerSheetResourceKey For(DiagramResourceBinding binding) => binding.ResourceKind switch
        {
            RuntimeResourceKind.DockerContainer => Container(binding.RuntimeResourceId),
            RuntimeResourceKind.DockerVolume => Volume(string.IsNullOrWhiteSpace(binding.RuntimeResourceId)
                ? binding.RuntimeResourceName : binding.RuntimeResourceId),
            RuntimeResourceKind.DockerNetwork => Network(binding.RuntimeResourceId),
            _ => default
        };
    }

    internal sealed class DockerSheetTopologyService
    {
        internal sealed record SheetBeforeRead(
            long Revision, Dictionary<ConnectableItemViewModel, DockerSheetResourceKey> Items);

        private HashSet<DockerSheetResourceKey> _classified = [];
        private HashSet<DockerSheetResourceKey> _deferred = [];
        private HashSet<(DockerSheetResourceKey Key, SheetViewModel Sheet)> _placed = [];
        private readonly Dictionary<DockerSheetResourceKey, HashSet<DockerSheetResourceKey>> _knownRelations = [];
        private readonly HashSet<DockerSheetResourceKey> _observedResources = [];
        private DockerTopologyCheckpoint? _lastRuntimeTopology;
        private Dictionary<SheetViewModel, DockerTopologyCheckpoint.SheetState> _lastSheets = [];

        internal static Dictionary<SheetViewModel, SheetBeforeRead> Capture(IEnumerable<SheetViewModel> sheets) =>
            sheets.Where(CanApply).ToDictionary(sheet => sheet, sheet => new SheetBeforeRead(
                sheet.RuntimeMutationRevision, Items(sheet).ToDictionary(item => item, DockerSheetResourceKey.For)));

        internal DockerRuntimeInventory VisibleInventory(DockerRuntimeInventory inventory) => inventory with
        {
            Containers = inventory.Containers?.Where(IsClassified).ToList(),
            Volumes = inventory.Volumes?.Where(IsClassified).ToList(),
            Networks = inventory.Networks?.Where(IsClassified).ToList()
        };

        private bool IsClassified(DockerResource resource) => _classified.Contains(DockerSheetResourceKey.For(resource));

        internal bool Reconcile(
            IEnumerable<SheetViewModel> sheets,
            Dictionary<SheetViewModel, SheetBeforeRead> before,
            DockerRuntimeInventory observed,
            DockerRuntimeInventory retained)
        {
            SheetViewModel[] workspaceSheets = sheets.ToArray();
            var eligible = workspaceSheets.Where(sheet => CanApply(sheet) &&
                    before.TryGetValue(sheet, out SheetBeforeRead? captured) &&
                    captured.Revision == sheet.RuntimeMutationRevision)
                .ToHashSet();
            var runtimeTopology = DockerTopologyCheckpoint.Capture(observed);
            bool canCache = runtimeTopology != null &&
                workspaceSheets.All(sheet => !sheet.IsSyncEnabled || eligible.Contains(sheet));
            HashSet<SheetViewModel> unchangedSheets = _lastRuntimeTopology == null || runtimeTopology == null
                ? []
                : workspaceSheets.Where(sheet => _lastSheets.TryGetValue(sheet, out var stored) && stored.Matches(sheet))
                    .ToHashSet();
            if (canCache && _deferred.Count == 0 && _lastRuntimeTopology is { } previous &&
                _lastSheets.Count == unchangedSheets.Count && unchangedSheets.Count == workspaceSheets.Length &&
                runtimeTopology!.HasSameTopology(previous))
            {
                return false;
            }

            var topology = new ObservedTopology(observed, retained);
            var removals = new Dictionary<SheetViewModel, List<ConnectableItemViewModel>>();
            bool needsFreshSheetCapture = false;
            foreach (SheetViewModel sheet in eligible)
            {
                var found = new List<ConnectableItemViewModel>();
                removals.Add(sheet, found);
                foreach (ConnectableItemViewModel item in Items(sheet))
                {
                    DockerSheetResourceKey key = DockerSheetResourceKey.For(item);
                    if (!key.IsValid || !_observedResources.Contains(key) || item.HasPendingSyncChange ||
                        !topology.IsMissingFromSuccessfulRead(key))
                        continue;

                    if (before[sheet].Items.TryGetValue(item, out var previousKey) && previousKey == key)
                        found.Add(item);
                    else
                        needsFreshSheetCapture = true;
                }
            }
            var removed = removals.Values.SelectMany(items => items).ToHashSet();

            var owners = workspaceSheets.SelectMany(sheet => Items(sheet)
                    .Where(item => !removed.Contains(item))
                    .Select(item => (Key: DockerSheetResourceKey.For(item), Sheet: sheet)))
                .Where(pair => pair.Key.IsValid)
                .ToLookup(pair => pair.Key, pair => pair.Sheet);
            var pendingDeletion = workspaceSheets.SelectMany(sheet => sheet.ResourceBindings)
                .Where(binding => binding.IsPendingDeletion).Select(DockerSheetResourceKey.For).ToHashSet();

            bool hasAnchors = owners.Count > 0;
            var assignments = eligible.ToDictionary(sheet => sheet, _ => new List<DockerSheetResourceKey>());
            var classified = new HashSet<DockerSheetResourceKey>();
            var deferred = new HashSet<DockerSheetResourceKey>();
            foreach (DockerSheetResourceKey deleted in _knownRelations.Keys.Where(topology.IsMissingFromSuccessfulRead).ToArray())
                _knownRelations.Remove(deleted);

            foreach (List<DockerSheetResourceKey> component in topology.Components())
            {
                SheetViewModel[] related = component.SelectMany(key => owners[key]).Distinct().ToArray();
                bool known = topology.RelationsAreKnown(component);
                bool changed = known && component.Any(key => !_knownRelations.TryGetValue(key, out var neighbors) ||
                                                             !neighbors.SetEquals(topology.Neighbors(key)));
                bool newAnchor = component.Any(key => owners[key].Any(sheet => !_placed.Contains((key, sheet))));

                foreach (DockerSheetResourceKey key in component)
                {
                    if (known)
                        _knownRelations[key] = topology.Neighbors(key).ToHashSet();
                    if (pendingDeletion.Contains(key))
                        continue;
                    if (owners.Contains(key))
                    {
                        classified.Add(key);
                        continue;
                    }

                    if (related.Length == 1 && (changed || newAnchor || _deferred.Contains(key)))
                    {
                        if (known && assignments.TryGetValue(related[0], out var assigned) && topology.IsFresh(key))
                            assigned.Add(key);
                        else
                            deferred.Add(key);
                    }
                    else if (!hasAnchors || known || _classified.Contains(key))
                    {
                        classified.Add(key);
                    }
                }
            }

            foreach (SheetViewModel sheet in eligible)
            {
                if (removals[sheet].Count == 0 && assignments[sheet].Count == 0 &&
                    unchangedSheets.Contains(sheet) && runtimeTopology != null &&
                    runtimeTopology.HasSameAttachments(_lastRuntimeTopology!, sheet))
                    continue;

                ApplySheet(sheet, removals[sheet], assignments[sheet], topology);
                unchangedSheets.Remove(sheet);
            }

            _placed = workspaceSheets.SelectMany(sheet => Items(sheet)
                    .Select(item => (Key: DockerSheetResourceKey.For(item), Sheet: sheet)))
                .Where(pair => pair.Key.IsValid).ToHashSet();
            _observedResources.UnionWith(topology.FreshKeys);
            var placedKeys = _placed.Select(placement => placement.Key).ToHashSet();
            // Keep evidence for attached items even when their sheet could not be
            // changed during this refresh (for example, a local Docker mutation).
            _observedResources.RemoveWhere(key => !placedKeys.Contains(key) && topology.IsMissingFromSuccessfulRead(key));

            foreach (var (sheet, planned) in assignments)
            {
                foreach (DockerSheetResourceKey key in planned)
                {
                    if (_placed.Contains((key, sheet)))
                        classified.Add(key);
                    else
                        deferred.Add(key);
                }
            }
            _classified = classified;
            _deferred = deferred;
            // A replacement placed during the Docker read was not eligible for deletion.
            // The next read must reconsider it even if Docker returns the same inventory.
            bool recordCheckpoint = canCache && !needsFreshSheetCapture;
            _lastSheets = recordCheckpoint ? workspaceSheets.ToDictionary(sheet => sheet,
                sheet => unchangedSheets.Contains(sheet) ? _lastSheets[sheet] : new DockerTopologyCheckpoint.SheetState(sheet)) : [];
            _lastRuntimeTopology = recordCheckpoint ? runtimeTopology : null;
            return true;
        }

        private static bool CanApply(SheetViewModel sheet) =>
            sheet is { RuntimeKind: RuntimeKind.DockerEngine, IsSyncEnabled: true, IsRuntimeMutationInProgress: false } &&
            sheet.SyncCondition != SheetSyncCondition.Applying &&
            !sheet.Nodes.Any(node => node.IsBusyCreating);

        private static IEnumerable<ConnectableItemViewModel> Items(SheetViewModel sheet) =>
            sheet.Nodes.Cast<ConnectableItemViewModel>().Concat(sheet.Groups);

        private static void ApplySheet(
            SheetViewModel sheet,
            IReadOnlyList<ConnectableItemViewModel> removals,
            List<DockerSheetResourceKey> assignments,
            ObservedTopology topology)
        {
            var previousMounts = MountNeighbors(sheet);
            var toArrange = new HashSet<NodeViewModel>();
            var detached = new HashSet<NodeViewModel>();
            var toCompact = new HashSet<GroupViewModel>();
            var items = Items(sheet).Where(item => !removals.Contains(item))
                .Select(item => (Key: DockerSheetResourceKey.For(item), Item: item))
                .Where(pair => pair.Key.IsValid)
                .GroupBy(pair => pair.Key).ToDictionary(group => group.Key, group => group.First().Item);
            var layout = new DockerTopologyLayout(sheet);

            using IDisposable tracking = sheet.SuppressSynchronizationTracking();
            IDisposable? layoutScope = null;
            try
            {
                if (removals.Count > 0 || assignments.Count > 0)
                    layoutScope = sheet.BeginLayoutUpdate();
                foreach (ConnectableItemViewModel item in removals)
                    Remove(sheet, item, toArrange, detached, toCompact);

                var added = new HashSet<NodeViewModel>();
                PlaceResources(sheet, assignments, topology, items, layout, added);
                var groups = items.Where(pair => pair.Value is GroupViewModel)
                    .ToDictionary(pair => pair.Key, pair => (GroupViewModel)pair.Value);
                GroupViewModel[] addedNetworks = assignments.Where(groups.ContainsKey)
                    .Select(key => groups[key]).ToArray();

                var groupOrder = groups.Keys.Select((key, index) => (key, index))
                    .ToDictionary(entry => entry.key, entry => entry.index);
                var networkKeysByNode = groups
                    .SelectMany(pair => pair.Value.ContainedNodes.Select(node => (Node: node, Key: pair.Key)))
                    .ToLookup(entry => entry.Node, entry => entry.Key);

                bool changed = removals.Count > 0 || assignments.Count > 0;
                foreach (var (key, item) in items)
                {
                    if (item is not NodeViewModel { Type: NodeType.Container, HasPendingSyncChange: false } node ||
                        !topology.Containers.TryGetValue(key, out DockerContainer? container))
                        continue;

                    if (topology.TryGetNetworkMembership(key, out var actual))
                    {
                        var changedMembership = networkKeysByNode[node].ToHashSet();
                        changedMembership.SymmetricExceptWith(actual.Where(groups.ContainsKey));
                        foreach (DockerSheetResourceKey networkKey in changedMembership.OrderBy(key => groupOrder[key]))
                        {
                            GroupViewModel group = groups[networkKey];
                            if (group.HasPendingSyncChange)
                                continue;

                            layoutScope ??= sheet.BeginLayoutUpdate();
                            if (actual.Contains(networkKey))
                                group.ContainedNodes.Add(node);
                            else
                            {
                                group.ContainedNodes.Remove(node);
                                toCompact.Add(group);
                                detached.Add(node);
                            }
                            toArrange.Add(node);
                            changed = true;
                        }

                        if (addedNetworks.Any(group => !group.ContainedNodes.Contains(node) &&
                            DockerTopologyLayout.Bounds(group).IntersectsWith(DockerTopologyLayout.Bounds(node))))
                            toArrange.Add(node);
                    }

                    if (container.ObservedMounts == null ||
                        !PrepareMountUpdate(sheet, node, container.ObservedMounts, items, out var mounts))
                        continue;

                    layoutScope ??= sheet.BeginLayoutUpdate();
                    sheet.SynchronizeContainerMounts(node, mounts, existingStorageOnly: true);
                    changed = true;
                }

                if (!changed)
                    return;

                CompactMounts(sheet, previousMounts);
                var unarranged = toArrange.Where(sheet.Nodes.Contains)
                    .OrderBy(node => added.Contains(node)).ThenBy(node => node.Y).ThenBy(node => node.X)
                    .Where(node => !layout.ArrangeNetworkMember(node, preferSide: detached.Contains(node))).ToArray();
                foreach (NodeViewModel node in unarranged)
                {
                    if (!layout.ArrangeNetworkMember(node, preferSide: detached.Contains(node)))
                        AppLog.WarningThrottled("docker-network-layout",
                            "현재 네트워크 사각형에서 일부 노드의 멤버십을 겹침 없이 배치할 수 없습니다.");
                }
                CompactNetworkMembers(sheet, layout, toCompact, toArrange);
                sheet.UpdateGroupLayering();
                sheet.AcceptObservedTopology();
            }
            finally
            {
                layoutScope?.Dispose();
            }
        }

        private static void Remove(
            SheetViewModel sheet, ConnectableItemViewModel item,
            HashSet<NodeViewModel> toArrange, HashSet<NodeViewModel> detached,
            HashSet<GroupViewModel> toCompact)
        {
            foreach (ConnectorViewModel connector in sheet.Connectors.Where(connector =>
                         ReferenceEquals(connector.Source, item) || ReferenceEquals(connector.Target, item)).ToArray())
            {
                if (ReferenceEquals(sheet.SelectedConnector, connector))
                    sheet.SelectedConnector = null;
                sheet.Connectors.Remove(connector);
            }

            sheet.ForgetSynchronizationBinding(item);
            if (item is NodeViewModel node)
            {
                foreach (GroupViewModel group in sheet.Groups.Where(group => group.ContainedNodes.Remove(node)))
                    toCompact.Add(group);
                if (ReferenceEquals(sheet.SelectedNode, node))
                    sheet.SelectedNode = null;
                if (sheet.Nodes.Remove(node))
                    node.Dispose();
            }
            else if (item is GroupViewModel group)
            {
                toArrange.UnionWith(group.ContainedNodes);
                detached.UnionWith(group.ContainedNodes);
                group.ContainedNodes.Clear();
                if (ReferenceEquals(sheet.SelectedGroup, group))
                    sheet.SelectedGroup = null;
                sheet.Groups.Remove(group);
            }
        }

        private static void PlaceResources(
            SheetViewModel sheet, List<DockerSheetResourceKey> assignments, ObservedTopology topology,
            Dictionary<DockerSheetResourceKey, ConnectableItemViewModel> items, DockerTopologyLayout layout,
            HashSet<NodeViewModel> added)
        {
            var remaining = assignments.ToHashSet();
            while (remaining.Count != 0)
            {
                bool placed = false;
                foreach (DockerSheetResourceKey key in remaining.OrderBy(key => key.Kind)
                             .ThenBy(key => key.Id, StringComparer.Ordinal).ToArray())
                {
                    var anchors = topology.Neighbors(key).Where(items.ContainsKey)
                        .Select(neighbor => items[neighbor]).ToArray();
                    if (anchors.Length == 0)
                        continue;

                    DockerResource resource = topology.Resources[key];
                    if (resource is DockerNetworkGroup network)
                    {
                        // Start at a real member. Other members extend or share the rectangle during layout.
                        ConnectableItemViewModel first = anchors.OrderBy(anchor => anchor.Y).ThenBy(anchor => anchor.X).First();
                        Rect bounds = DockerTopologyLayout.NetworkBounds(DockerTopologyLayout.Bounds(first));
                        bounds.Location = new Point(Math.Max(0, bounds.X), Math.Max(0, bounds.Y));
                        items[key] = sheet.PlaceObservedDockerNetwork(network, bounds);
                    }
                    else if (resource is DockerNodeBase model)
                    {
                        NodeViewModel? mountAnchor = anchors.OfType<NodeViewModel>().FirstOrDefault();
                        var peers = topology.Neighbors(key).Where(items.ContainsKey)
                            .SelectMany(topology.Neighbors).Where(other => other.Kind == key.Kind && items.ContainsKey(other))
                            .Select(other => items[other]).OfType<NodeViewModel>().Distinct().ToHashSet();
                        NodeViewModel? bottom = peers.OrderByDescending(peer => peer.Y + peer.Height)
                            .ThenBy(peer => peer.X).FirstOrDefault();
                        Point location = bottom != null
                            ? new Point(bottom.X, bottom.Y + bottom.Height + DockerTopologyLayout.Gap)
                            : mountAnchor != null
                                ? new Point(key.Kind == RuntimeResourceKind.DockerContainer &&
                                            mountAnchor.X >= NodeViewModel.StandardWidth + DockerTopologyLayout.Gap
                                        ? mountAnchor.X - NodeViewModel.StandardWidth - DockerTopologyLayout.Gap
                                        : mountAnchor.X + mountAnchor.Width + DockerTopologyLayout.Gap,
                                    mountAnchor.Y)
                                : new Point(anchors[0].X + DockerTopologyLayout.Gap,
                                    anchors[0].Y + DockerTopologyLayout.Gap * 2);
                        NodeViewModel node = sheet.PlaceNodeAt(model, location.X, location.Y);
                        items[key] = node;
                        added.Add(node);
                        if (mountAnchor != null && !topology.NetworkNeighbors(key).Any(items.ContainsKey))
                            layout.MakeRoomBelow(node, mountAnchor, peers);
                    }
                    remaining.Remove(key);
                    placed = true;
                }
                if (!placed)
                    break;
            }
        }

        private static bool PrepareMountUpdate(
            SheetViewModel sheet, NodeViewModel node, IReadOnlyList<ContainerMountSpec> observed,
            Dictionary<DockerSheetResourceKey, ConnectableItemViewModel> items,
            out List<ContainerMountSpec> mounts)
        {
            var previous = node.MountSpecifications;
            var oldVolumes = previous.Where(mount => mount.Kind == MountKind.Volume).ToArray();
            var unknownTargets = observed.Where(mount => mount.Kind == MountKind.Volume &&
                    string.IsNullOrWhiteSpace(mount.Source))
                .Select(mount => ContainerMountParser.MountTargetKey(mount.Target)).ToHashSet(StringComparer.Ordinal);
            var newVolumes = DockerGroupConnections.OrdinaryObservedMounts(sheet, node, observed)
                .Where(mount => mount.Kind == MountKind.Volume &&
                !string.IsNullOrWhiteSpace(mount.Source)).Select(mount =>
            {
                var next = mount.Clone();
                var old = oldVolumes.FirstOrDefault(existing => SameMount(existing, next));
                next.VolumeNoCopy |= old?.VolumeNoCopy == true;
                return next;
            }).Concat(oldVolumes.Where(mount => unknownTargets.Contains(ContainerMountParser.MountTargetKey(mount.Target)))).ToArray();
            mounts = previous.Where(mount => mount.Kind != MountKind.Volume).Concat(newVolumes).ToList();

            if (oldVolumes.Length != newVolumes.Length ||
                newVolumes.Any(mount => !oldVolumes.Any(old => SameMount(old, mount) && old.ReadOnly == mount.ReadOnly)))
                return true;

            var existingConnectors = sheet.Connectors.Where(connector => connector.RelationType == RelationType.VolumeMount &&
                (ReferenceEquals(node, connector.Source) || ReferenceEquals(node, connector.Target))).ToArray();
            return newVolumes.Any(mount => items.TryGetValue(DockerSheetResourceKey.Volume(mount.Source), out var storage) &&
                !existingConnectors.Any(connector => connector.MountPath != null &&
                    ContainerMountParser.MountTargetsEqual(connector.MountPath, mount.Target) &&
                    (ReferenceEquals(storage, connector.Source) || ReferenceEquals(storage, connector.Target)))) ||
                existingConnectors.Any(connector =>
                {
                    var storage = ReferenceEquals(node, connector.Source) ? connector.Target : connector.Source;
                    return storage is NodeViewModel { Type: NodeType.Volume } volume &&
                           !newVolumes.Any(mount => connector.MountPath != null &&
                               ContainerMountParser.MountTargetsEqual(mount.Target, connector.MountPath) &&
                               DockerSheetResourceKey.Volume(mount.Source) == DockerSheetResourceKey.For(volume));
                });
        }

        private static bool SameMount(ContainerMountSpec first, ContainerMountSpec second) =>
            ContainerMountParser.MountTargetsEqual(first.Target, second.Target) &&
            string.Equals(first.Source, second.Source, StringComparison.Ordinal);

        private static Dictionary<NodeViewModel, HashSet<NodeViewModel>> MountNeighbors(SheetViewModel sheet)
        {
            var neighbors = new Dictionary<NodeViewModel, HashSet<NodeViewModel>>();
            foreach (ConnectorViewModel connector in sheet.Connectors)
            {
                if (connector.RelationType != RelationType.VolumeMount ||
                    connector.Source is not NodeViewModel source || connector.Target is not NodeViewModel target ||
                    !((source.Type == NodeType.Container && target.Type == NodeType.Volume) ||
                      (source.Type == NodeType.Volume && target.Type == NodeType.Container)))
                    continue;
                Add(source, target);
                Add(target, source);
            }
            return neighbors;

            void Add(NodeViewModel origin, NodeViewModel peer)
            {
                if (!neighbors.TryGetValue(origin, out var list))
                    neighbors[origin] = list = [];
                list.Add(peer);
            }
        }

        private static void CompactMounts(SheetViewModel sheet,
            Dictionary<NodeViewModel, HashSet<NodeViewModel>> before)
        {
            var current = MountNeighbors(sheet);
            var moved = new HashSet<NodeViewModel>();
            foreach (var (anchor, old) in before.Where(pair => sheet.Nodes.Contains(pair.Key))
                         .OrderBy(pair => pair.Key.Y).ThenBy(pair => pair.Key.X))
            {
                if (!current.TryGetValue(anchor, out var remaining) || old.IsSubsetOf(remaining))
                    continue;

                // Keep left and right columns independent and close only a gap within
                // a column where a member disappeared. Shared members are adjusted once.
                foreach (var column in old.Concat(remaining).Distinct().GroupBy(node => node.X))
                {
                    double y = column.Min(node => node.Y);
                    foreach (NodeViewModel node in column.Where(remaining.Contains).OrderBy(node => node.Y))
                    {
                        if (!moved.Contains(node) && !node.HasPendingSyncChange && y < node.Y &&
                            !sheet.Groups.Any(group => group.Type == GroupType.Network && group.ContainedNodes.Contains(node)) &&
                            !sheet.Nodes.Any(other => !ReferenceEquals(other, node) &&
                                other.X < node.X + node.Width && other.X + other.Width > node.X &&
                                other.Y < y + node.Height && other.Y + other.Height > y))
                        {
                            node.SetPosition(node.X, y);
                            moved.Add(node);
                        }
                        y = node.Y + node.Height + DockerTopologyLayout.Gap;
                    }
                }
            }
        }

        private static void CompactNetworkMembers(SheetViewModel sheet, DockerTopologyLayout layout,
            HashSet<GroupViewModel> affected, HashSet<NodeViewModel> alreadyArranged)
        {
            var moved = new HashSet<NodeViewModel>(alreadyArranged);
            foreach (GroupViewModel group in affected.Where(sheet.Groups.Contains))
            {
                foreach (NodeViewModel node in group.ContainedNodes
                             .Where(node => !node.HasPendingSyncChange).OrderBy(node => node.Y).ThenBy(node => node.X))
                {
                    if (!moved.Add(node)) continue;
                    var preferred = new Point(node.X, group.Y + DockerTopologyLayout.NetworkHeader);
                    layout.ArrangeNetworkMember(node, preferSide: false, preferred, allowExpansion: false);
                }
            }
        }

        private sealed class ObservedTopology
        {
            private readonly DockerRuntimeInventory _observed;
            private readonly HashSet<DockerSheetResourceKey> _fresh;
            private readonly Dictionary<DockerSheetResourceKey, HashSet<DockerSheetResourceKey>> _edges = [];
            private readonly Dictionary<DockerSheetResourceKey, HashSet<DockerSheetResourceKey>> _networkMembership = [];
            private readonly HashSet<DockerSheetResourceKey> _incomplete = [];
            private readonly bool _hasKnownVolumeAttachments;
            private readonly bool _hasKnownNetworkAttachments;
            internal Dictionary<DockerSheetResourceKey, DockerResource> Resources { get; }
            internal Dictionary<DockerSheetResourceKey, DockerContainer> Containers { get; }

            internal ObservedTopology(DockerRuntimeInventory observed, DockerRuntimeInventory retained)
            {
                _observed = observed;
                Resources = ListResources(retained).GroupBy(DockerSheetResourceKey.For)
                    .ToDictionary(group => group.Key, group => group.First());
                _fresh = ListResources(observed).Select(DockerSheetResourceKey.For).ToHashSet();
                Containers = (observed.Containers ?? []).GroupBy(DockerSheetResourceKey.For)
                    .ToDictionary(group => group.Key, group => group.First());
                _hasKnownVolumeAttachments = observed.Containers != null &&
                    Containers.Values.All(container => container.ObservedMounts != null &&
                        container.ObservedMounts.All(mount => mount.Kind != MountKind.Volume ||
                            !string.IsNullOrWhiteSpace(mount.Source)));

                foreach (var (key, container) in Containers)
                {
                    if (!Resources.ContainsKey(key))
                        continue;
                    foreach (ContainerMountSpec mount in container.ObservedMounts ?? [])
                    {
                        if (mount.Kind != MountKind.Volume)
                            continue;
                        if (string.IsNullOrWhiteSpace(mount.Source))
                        {
                            _incomplete.Add(key);
                            continue;
                        }
                        DockerSheetResourceKey volume = DockerSheetResourceKey.Volume(mount.Source);
                        if (Resources.ContainsKey(volume))
                            AddEdge(key, volume);
                        else
                            _incomplete.Add(key);
                    }

                    if (container.ObservedNetworks == null)
                        continue;
                    var actualNetworks = new HashSet<DockerSheetResourceKey>();
                    bool identifiersKnown = true;
                    foreach (DockerNetworkAttachment network in container.ObservedNetworks)
                    {
                        if (DockerNetworkSafety.IsProtected(network.Name))
                            continue;
                        string id = network.Id;
                        if (string.IsNullOrWhiteSpace(id))
                        {
                            identifiersKnown = false;
                            continue;
                        }

                        DockerSheetResourceKey networkKey = DockerSheetResourceKey.Network(id);
                        actualNetworks.Add(networkKey);
                        if (Resources.ContainsKey(networkKey))
                            AddEdge(key, networkKey);
                        else
                            _incomplete.Add(key);
                    }
                    if (identifiersKnown)
                        _networkMembership[key] = actualNetworks;
                }
                _hasKnownNetworkAttachments = observed.Containers != null && _networkMembership.Count == Containers.Count;
            }

            private static IEnumerable<DockerResource> ListResources(DockerRuntimeInventory inventory) =>
                (inventory.Containers ?? []).Cast<DockerResource>()
                .Concat(inventory.Volumes ?? [])
                .Concat((inventory.Networks ?? []).Where(network => !DockerNetworkSafety.IsProtected(network.Name, network.Ingress)))
                .Where(resource => DockerSheetResourceKey.For(resource).IsValid);

            internal bool IsFresh(DockerSheetResourceKey key) => _fresh.Contains(key);

            internal IReadOnlySet<DockerSheetResourceKey> FreshKeys => _fresh;

            internal bool IsMissingFromSuccessfulRead(DockerSheetResourceKey key) => key.Kind switch
            {
                RuntimeResourceKind.DockerContainer => _observed.Containers != null && !IsFresh(key),
                RuntimeResourceKind.DockerVolume => _observed.Volumes != null && !IsFresh(key),
                RuntimeResourceKind.DockerNetwork => _observed.Networks != null && !IsFresh(key),
                _ => false
            };

            internal bool RelationsAreKnown(List<DockerSheetResourceKey> component) =>
                component.All(key => key.Kind switch
                {
                    RuntimeResourceKind.DockerContainer => Containers.TryGetValue(key, out DockerContainer? container) &&
                        container.ObservedMounts != null && _networkMembership.ContainsKey(key) && !_incomplete.Contains(key),
                    RuntimeResourceKind.DockerVolume => _hasKnownVolumeAttachments,
                    RuntimeResourceKind.DockerNetwork => _hasKnownNetworkAttachments,
                    _ => false
                });

            internal bool TryGetNetworkMembership(DockerSheetResourceKey key,
                out HashSet<DockerSheetResourceKey> membership) =>
                _networkMembership.TryGetValue(key, out membership!);

            internal IEnumerable<DockerSheetResourceKey> Neighbors(DockerSheetResourceKey key) =>
                _edges.TryGetValue(key, out var neighbors) ? neighbors : [];

            internal IEnumerable<DockerSheetResourceKey> NetworkNeighbors(DockerSheetResourceKey key) =>
                Neighbors(key).Where(neighbor => neighbor.Kind == RuntimeResourceKind.DockerNetwork);

            private void AddEdge(DockerSheetResourceKey first, DockerSheetResourceKey second)
            {
                if (!Resources.ContainsKey(first) || !Resources.ContainsKey(second))
                    return;
                Include(first, second);
                Include(second, first);

                void Include(DockerSheetResourceKey key, DockerSheetResourceKey neighbor)
                {
                    if (!_edges.TryGetValue(key, out var neighbors))
                        _edges[key] = neighbors = [];
                    neighbors.Add(neighbor);
                }
            }

            internal IEnumerable<List<DockerSheetResourceKey>> Components()
            {
                var visited = new HashSet<DockerSheetResourceKey>();
                var queue = new Queue<DockerSheetResourceKey>();
                foreach (DockerSheetResourceKey root in Resources.Keys)
                {
                    if (!visited.Add(root))
                        continue;
                    var component = new List<DockerSheetResourceKey>();
                    queue.Enqueue(root);
                    while (queue.TryDequeue(out var key))
                    {
                        component.Add(key);
                        foreach (DockerSheetResourceKey neighbor in Neighbors(key))
                        {
                            if (visited.Add(neighbor))
                                queue.Enqueue(neighbor);
                        }
                    }
                    yield return component;
                }
            }
        }
    }
}
