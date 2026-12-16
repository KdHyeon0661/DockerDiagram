using System.Collections.Specialized;
using System.Text;
using DockerDiagram.Models;
using DockerDiagram.ViewModels;

namespace DockerDiagram.ApplicationServices
{
    /// <summary>
    /// 기존 캔버스 요소를 그대로 사용하면서 Docker에 의미가 있는 설계 변경만
    /// 시트/리소스 동기화 상태로 변환합니다. 위치와 크기 같은 화면 배치 변경은
    /// 설계 서명을 바꾸지 않으므로 Docker 반영 대상으로 기록하지 않습니다.
    /// </summary>
    internal sealed class DiagramSynchronizationTracker : IDisposable
    {
        private readonly SheetViewModel _sheet;
        private readonly Dictionary<ConnectableItemViewModel, string> _itemSignatures =
            new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<ConnectorViewModel, string> _connectorSignatures =
            new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<ConnectorViewModel, NodeViewModel> _ordinaryMountOwners =
            new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<GroupViewModel, HashSet<NodeViewModel>> _groupMembership =
            new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<NodeViewModel, string> _groupMountSignatures =
            new(ReferenceEqualityComparer.Instance);
        private bool _started;
        private bool _suppressTracking;

        public DiagramSynchronizationTracker(SheetViewModel sheet)
        {
            _sheet = sheet ?? throw new ArgumentNullException(nameof(sheet));
        }

        public void Start()
        {
            if (_started)
                return;

            _started = true;
            _sheet.Nodes.CollectionChanged += Nodes_CollectionChanged;
            _sheet.Groups.CollectionChanged += Groups_CollectionChanged;
            _sheet.Connectors.CollectionChanged += Connectors_CollectionChanged;

            foreach (NodeViewModel node in _sheet.Nodes)
                AttachItem(node);
            foreach (GroupViewModel group in _sheet.Groups)
                AttachItem(group);
            foreach (ConnectorViewModel connector in _sheet.Connectors)
                AttachConnector(connector);
            RefreshGroupMountSignatures(trackChanges: false);
        }

        internal sealed record Preparation(
            IReadOnlyList<DiagramResourceBinding> Bindings,
            IReadOnlyDictionary<string, ConnectableItemViewModel> ItemsByBinding);

        internal Preparation BuildPreparation()
        {
            var previous = _sheet.ResourceBindings.ToDictionary(binding => binding.BindingId, StringComparer.Ordinal);
            var bindings = new List<DiagramResourceBinding>();
            var items = new Dictionary<string, ConnectableItemViewModel>(StringComparer.Ordinal);
            foreach (ConnectableItemViewModel item in CurrentItems())
            {
                if (item is NodeViewModel { ResourceKind: RuntimeResourceKind.SwarmVolume })
                {
                    previous.Remove(item.SyncBindingId);
                    continue;
                }
                if (!IsRuntimeResource(item))
                    continue;

                DiagramResourceBinding binding = previous.Remove(item.SyncBindingId, out var existing)
                    ? existing.Clone()
                    : new DiagramResourceBinding
                    {
                        BindingId = string.IsNullOrWhiteSpace(item.SyncBindingId)
                            ? Guid.NewGuid().ToString("N")
                            : item.SyncBindingId
                    };
                DiagramResourceOwnership ownership = ResolveInitialOwnership(item, binding);
                DiagramResourceSyncState state = ownership switch
                {
                    DiagramResourceOwnership.Managed when
                        binding.SyncState == DiagramResourceSyncState.DeletePending &&
                        HasRuntimeAssociation(item, binding) => DiagramResourceSyncState.Synchronized,
                    DiagramResourceOwnership.Managed when binding.SyncState is
                        DiagramResourceSyncState.CreatePending or
                        DiagramResourceSyncState.UpdatePending or
                        DiagramResourceSyncState.Applying or
                        DiagramResourceSyncState.Conflict or
                        DiagramResourceSyncState.Failed => binding.SyncState,
                    DiagramResourceOwnership.Managed when
                        _sheet.OfflineChangedBindingIds.Contains(binding.BindingId) &&
                        HasRuntimeAssociation(item, binding) => DiagramResourceSyncState.UpdatePending,
                    DiagramResourceOwnership.Managed when HasRuntimeAssociation(item, binding) =>
                        DiagramResourceSyncState.Synchronized,
                    DiagramResourceOwnership.Managed => DiagramResourceSyncState.CreatePending,
                    DiagramResourceOwnership.ExternalReference => DiagramResourceSyncState.Synchronized,
                    _ => DiagramResourceSyncState.LocalOnly
                };

                UpdateBinding(item, binding, ownership, state);
                bindings.Add(binding);
                items.Add(binding.BindingId, item);
            }

            foreach (DiagramResourceBinding stale in previous.Values.Where(
                         binding => binding.Ownership == DiagramResourceOwnership.Managed && binding.HasEverApplied))
            {
                DiagramResourceBinding binding = stale.Clone();
                binding.SyncState = DiagramResourceSyncState.DeletePending;
                bindings.Add(binding);
            }

            return new Preparation(bindings, items);
        }

        internal void ApplyPreparation(Preparation preparation)
        {
            using (SuppressTracking())
            {
                foreach (ConnectableItemViewModel item in CurrentItems())
                {
                    if (item is NodeViewModel { ResourceKind: RuntimeResourceKind.SwarmVolume } swarmVolume)
                        RemoveLegacySwarmVolumeBinding(swarmVolume);
                    if (!IsRuntimeResource(item))
                        SetLocalOnly(item);
                }

                _sheet.ResourceBindings.Clear();
                foreach (DiagramResourceBinding binding in preparation.Bindings)
                {
                    _sheet.ResourceBindings.Add(binding);
                    if (preparation.ItemsByBinding.TryGetValue(binding.BindingId, out var item))
                        ApplyBindingToItem(item, binding);
                }
                _sheet.OfflineChangedBindingIds.Clear();
            }
            _sheet.MarkSynchronizationDirty();
        }

        public IDisposable SuppressTracking()
        {
            bool previous = _suppressTracking;
            _suppressTracking = true;
            return new TrackingSuppressionScope(this, previous);
        }

        internal void RecordDeployedResource(ConnectableItemViewModel item)
        {
            DiagramResourceBinding binding = EnsureBinding(item);
            UpdateItemAndBinding(item, binding, DiagramResourceOwnership.Managed,
                DiagramResourceSyncState.Synchronized);
        }

        internal bool AcceptObservedTopology()
        {
            bool changed = false;
            var items = CurrentItems().ToHashSet<ConnectableItemViewModel>(ReferenceEqualityComparer.Instance);
            foreach (ConnectableItemViewModel removed in _itemSignatures.Keys
                         .Where(item => !items.Contains(item)).ToArray())
            {
                DetachItem(removed);
                changed = true;
            }

            foreach (ConnectableItemViewModel item in items)
            {
                bool attached = _itemSignatures.TryGetValue(item, out string? previous);
                if (!attached)
                {
                    AttachItem(item);
                    if (IsRuntimeResource(item) && item.ResourceOwnership == DiagramResourceOwnership.ExternalReference)
                    {
                        UpdateItemAndBinding(item, EnsureBinding(item),
                            DiagramResourceOwnership.ExternalReference, DiagramResourceSyncState.Synchronized);
                    }
                }
                string signature = BuildItemSignature(item);
                changed |= !attached || previous != signature;
                _itemSignatures[item] = signature;
                if (item is GroupViewModel group)
                {
                    var membership = group.ContainedNodes.ToHashSet<NodeViewModel>(ReferenceEqualityComparer.Instance);
                    changed |= !_groupMembership.TryGetValue(group, out var oldMembership) || !oldMembership.SetEquals(membership);
                    _groupMembership[group] = membership;
                }
            }

            var connectors = _sheet.Connectors.ToHashSet<ConnectorViewModel>(ReferenceEqualityComparer.Instance);
            foreach (ConnectorViewModel removed in _connectorSignatures.Keys
                         .Where(connector => !connectors.Contains(connector)).ToArray())
            {
                DetachConnector(removed);
                changed = true;
            }

            foreach (ConnectorViewModel connector in connectors)
            {
                bool attached = _connectorSignatures.TryGetValue(connector, out var previous);
                if (!attached)
                    AttachConnector(connector);
                var signature = BuildConnectorSignature(connector);
                changed |= !attached || previous != signature;
                _connectorSignatures[connector] = signature;
            }
            RefreshGroupMountSignatures(trackChanges: false);
            return changed;
        }

        public void Dispose()
        {
            if (!_started)
                return;

            _started = false;
            _sheet.Nodes.CollectionChanged -= Nodes_CollectionChanged;
            _sheet.Groups.CollectionChanged -= Groups_CollectionChanged;
            _sheet.Connectors.CollectionChanged -= Connectors_CollectionChanged;

            foreach (ConnectableItemViewModel item in _itemSignatures.Keys.ToList())
                item.OnModified -= Item_OnModified;
            foreach (ConnectorViewModel connector in _connectorSignatures.Keys.ToList())
                connector.OnModified -= Connector_OnModified;

            _itemSignatures.Clear();
            _connectorSignatures.Clear();
            _groupMembership.Clear();
            _groupMountSignatures.Clear();
        }

        private void RestoreTracking(bool previous)
        {
            RefreshTrackedSnapshots();
            _suppressTracking = previous;
        }

        private void RefreshTrackedSnapshots()
        {
            foreach (ConnectableItemViewModel item in _itemSignatures.Keys.ToList())
                _itemSignatures[item] = BuildItemSignature(item);
            foreach (ConnectorViewModel connector in _connectorSignatures.Keys.ToList())
            {
                _connectorSignatures[connector] = BuildConnectorSignature(connector);
                RememberOrdinaryMountOwner(connector);
            }
            foreach (GroupViewModel group in _groupMembership.Keys.ToList())
            {
                _groupMembership[group] = group.ContainedNodes
                    .ToHashSet<NodeViewModel>(ReferenceEqualityComparer.Instance);
            }
            RefreshGroupMountSignatures(trackChanges: false);
        }

        private sealed class TrackingSuppressionScope : IDisposable
        {
            private DiagramSynchronizationTracker? _owner;
            private readonly bool _previous;

            public TrackingSuppressionScope(
                DiagramSynchronizationTracker owner,
                bool previous)
            {
                _owner = owner;
                _previous = previous;
            }

            public void Dispose()
            {
                _owner?.RestoreTracking(_previous);
                _owner = null;
            }
        }

        private IEnumerable<ConnectableItemViewModel> CurrentItems() =>
            _sheet.Nodes.Cast<ConnectableItemViewModel>()
                .Concat(_sheet.Groups);

        private void Nodes_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) =>
            HandleItemCollectionChanged(_sheet.Nodes, e);

        private void Groups_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) =>
            HandleItemCollectionChanged(_sheet.Groups, e);

        private void HandleItemCollectionChanged<T>(
            IEnumerable<T> currentItems,
            NotifyCollectionChangedEventArgs e)
            where T : ConnectableItemViewModel
        {
            if (_suppressTracking)
                return;

            var changed = false;
            if (e.Action == NotifyCollectionChangedAction.Reset)
            {
                var current = currentItems.Cast<ConnectableItemViewModel>()
                    .ToHashSet<ConnectableItemViewModel>(ReferenceEqualityComparer.Instance);
                foreach (ConnectableItemViewModel removed in _itemSignatures.Keys
                             .Where(item => item is T && !current.Contains(item))
                             .ToList())
                {
                    changed |= HandleRemovedItem(removed);
                    DetachItem(removed);
                }
            }
            else
            {
                if (e.OldItems != null)
                {
                    foreach (ConnectableItemViewModel removed in e.OldItems)
                    {
                        changed |= HandleRemovedItem(removed);
                        DetachItem(removed);
                    }
                }

                if (e.NewItems != null)
                {
                    foreach (ConnectableItemViewModel added in e.NewItems)
                    {
                        AttachItem(added);
                        changed |= HandleAddedItem(added);
                    }
                }
            }

            changed |= RefreshGroupMountSignatures(trackChanges: true);
            if (changed)
                _sheet.MarkSynchronizationDirty();
        }

        private void Connectors_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
        {
            if (_suppressTracking)
                return;

            var changed = false;
            if (e.Action == NotifyCollectionChangedAction.Reset)
            {
                var current = _sheet.Connectors.ToHashSet<ConnectorViewModel>(
                    ReferenceEqualityComparer.Instance);
                foreach (ConnectorViewModel removed in _connectorSignatures.Keys
                             .Where(connector => !current.Contains(connector))
                             .ToList())
                {
                    changed |= TrackAddedOrRemovedConnector(removed);
                    DetachConnector(removed);
                }
            }
            else
            {
                if (e.OldItems != null)
                {
                    foreach (ConnectorViewModel removed in e.OldItems)
                    {
                        changed |= TrackAddedOrRemovedConnector(removed);
                        DetachConnector(removed);
                    }
                }

                if (e.NewItems != null)
                {
                    foreach (ConnectorViewModel added in e.NewItems)
                    {
                        AttachConnector(added);
                        changed |= TrackAddedOrRemovedConnector(added);
                    }
                }
            }

            changed |= RefreshGroupMountSignatures(trackChanges: true);
            if (_sheet.IsSyncEnabled && (changed || _sheet.RuntimeKind != RuntimeKind.DockerEngine))
                _sheet.MarkSynchronizationDirty();
        }

        private void AttachItem(ConnectableItemViewModel item)
        {
            if (_itemSignatures.ContainsKey(item))
                return;

            _itemSignatures[item] = BuildItemSignature(item);
            item.OnModified += Item_OnModified;
            if (item is GroupViewModel group)
            {
                _groupMembership[group] = group.ContainedNodes
                    .ToHashSet<NodeViewModel>(ReferenceEqualityComparer.Instance);
            }
        }

        private void DetachItem(ConnectableItemViewModel item)
        {
            item.OnModified -= Item_OnModified;
            _itemSignatures.Remove(item);
            if (item is GroupViewModel group)
                _groupMembership.Remove(group);
        }

        private void AttachConnector(ConnectorViewModel connector)
        {
            if (_connectorSignatures.ContainsKey(connector))
                return;

            _connectorSignatures[connector] = BuildConnectorSignature(connector);
            RememberOrdinaryMountOwner(connector);
            connector.OnModified += Connector_OnModified;
        }

        private void DetachConnector(ConnectorViewModel connector)
        {
            connector.OnModified -= Connector_OnModified;
            _connectorSignatures.Remove(connector);
            _ordinaryMountOwners.Remove(connector);
        }

        private void RememberOrdinaryMountOwner(ConnectorViewModel connector)
        {
            if (_sheet.RuntimeKind == RuntimeKind.DockerEngine &&
                DockerGroupConnections.TryGetDirectMount(connector, out var mount))
                _ordinaryMountOwners[connector] = mount.Container;
            else
                _ordinaryMountOwners.Remove(connector);
        }

        private bool TrackAddedOrRemovedConnector(ConnectorViewModel connector)
        {
            if (_sheet.IsSyncEnabled)
                return MarkConnectorEndpointsPending(connector);

            RecordOfflineConnectorChange(connector);
            return false;
        }

        private void Item_OnModified(object? sender, EventArgs e)
        {
            if (_suppressTracking || sender is not ConnectableItemViewModel item)
                return;

            string currentSignature = BuildItemSignature(item);
            if (_itemSignatures.TryGetValue(item, out string? previousSignature) &&
                string.Equals(previousSignature, currentSignature, StringComparison.Ordinal))
            {
                return;
            }

            _itemSignatures[item] = currentSignature;
            if (item is GroupViewModel or NodeViewModel { Type: NodeType.Volume })
                RefreshGroupMountSignatures(trackChanges: true);
            if (!_sheet.IsSyncEnabled)
            {
                RecordOfflineItemChange(item);
                return;
            }

            _ = MarkCurrentItemPending(item);
            _ = MarkRelatedResourcesPending(item);
            if (item is GroupViewModel group)
                _ = MarkGroupMembershipResourcesPending(group);
            _sheet.MarkSynchronizationDirty();
        }

        private void Connector_OnModified(object? sender, EventArgs e)
        {
            if (_suppressTracking || sender is not ConnectorViewModel connector)
                return;

            string currentSignature = BuildConnectorSignature(connector);
            if (_connectorSignatures.TryGetValue(connector, out string? previousSignature) &&
                string.Equals(previousSignature, currentSignature, StringComparison.Ordinal))
            {
                return;
            }

            _connectorSignatures[connector] = currentSignature;
            _ordinaryMountOwners.TryGetValue(connector, out NodeViewModel? formerOwner);
            RememberOrdinaryMountOwner(connector);
            bool groupMountsChanged = RefreshGroupMountSignatures(trackChanges: true);
            bool changed = TrackAddedOrRemovedConnector(connector);
            if (formerOwner != null && !ReferenceEquals(formerOwner, _ordinaryMountOwners.GetValueOrDefault(connector)) &&
                _sheet.Nodes.Contains(formerOwner))
            {
                if (_sheet.IsSyncEnabled)
                    changed |= MarkCurrentItemPending(formerOwner);
                else
                    RecordOfflineItemChange(formerOwner);
            }

            if (_sheet.IsSyncEnabled &&
                (changed || groupMountsChanged || _sheet.RuntimeKind != RuntimeKind.DockerEngine))
                _sheet.MarkSynchronizationDirty();
        }

        private bool HandleAddedItem(ConnectableItemViewModel item)
        {
            if (!_sheet.IsSyncEnabled)
            {
                RecordOfflineItemChange(item);
                return false;
            }

            _ = MarkCurrentItemPending(item);
            _ = MarkRelatedResourcesPending(item);
            if (item is GroupViewModel group)
                _ = MarkGroupMembershipResourcesPending(group, force: true);
            return true;
        }

        private bool HandleRemovedItem(ConnectableItemViewModel item)
        {
            if (!_sheet.IsSyncEnabled)
            {
                RecordOfflineItemChange(item);
                return false;
            }

            DiagramResourceBinding? binding = FindBinding(item);
            if (binding == null)
            {
                _ = MarkRelatedResourcesPending(item);
                if (item is GroupViewModel unboundGroup)
                    _ = MarkGroupMembershipResourcesPending(unboundGroup, force: true);
                return true;
            }

            _ = MarkRelatedResourcesPending(item);
            if (item is GroupViewModel group)
                _ = MarkGroupMembershipResourcesPending(group, force: true);
            if (binding.Ownership == DiagramResourceOwnership.Managed &&
                HasRuntimeAssociation(item, binding))
            {
                CopyRuntimeIdentity(item, binding);
                binding.SyncState = DiagramResourceSyncState.DeletePending;
                binding.HasEverApplied = true;
                return true;
            }

            _sheet.ResourceBindings.Remove(binding);
            return true;
        }

        private bool MarkCurrentItemPending(ConnectableItemViewModel item, bool groupMountsChanged = false)
        {
            if (!IsRuntimeResource(item))
                return false;

            _suppressTracking = true;
            try
            {
                DiagramResourceBinding binding = EnsureBinding(item);
                DiagramResourceOwnership ownership = ResolveInitialOwnership(item, binding);
                DiagramResourceSyncState state = ownership switch
                {
                    DiagramResourceOwnership.Managed when
                        binding.SyncState == DiagramResourceSyncState.DeletePending &&
                        HasRuntimeAssociation(item, binding) => DiagramResourceSyncState.Synchronized,
                    DiagramResourceOwnership.Managed when
                        item.ResourceSyncState == DiagramResourceSyncState.CreatePending &&
                        !HasRuntimeAssociation(item, binding) => DiagramResourceSyncState.CreatePending,
                    DiagramResourceOwnership.Managed when HasRuntimeAssociation(item, binding) =>
                        DiagramResourceSyncState.UpdatePending,
                    DiagramResourceOwnership.Managed => DiagramResourceSyncState.CreatePending,
                    DiagramResourceOwnership.ExternalReference when groupMountsChanged ||
                        binding.SyncState == DiagramResourceSyncState.UpdatePending =>
                        DiagramResourceSyncState.UpdatePending,
                    DiagramResourceOwnership.ExternalReference => DiagramResourceSyncState.Synchronized,
                    _ => DiagramResourceSyncState.LocalOnly
                };

                UpdateItemAndBinding(item, binding, ownership, state);
                return ownership == DiagramResourceOwnership.Managed ||
                       (groupMountsChanged && ownership == DiagramResourceOwnership.ExternalReference);
            }
            finally
            {
                _suppressTracking = false;
            }
        }

        private bool MarkRelatedResourcesPending(ConnectableItemViewModel item)
        {
            bool affected = false;
            foreach (ConnectorViewModel connector in _sheet.Connectors.Where(connector =>
                         ReferenceEquals(connector.Source, item) ||
                         ReferenceEquals(connector.Target, item)))
            {
                affected |= MarkConnectorEndpointsPending(connector, item);
            }

            return affected;
        }

        private bool MarkGroupMembershipResourcesPending(GroupViewModel group, bool force = false)
        {
            _groupMembership.TryGetValue(group, out HashSet<NodeViewModel>? previousMembers);
            var currentMembers = group.ContainedNodes
                .ToHashSet<NodeViewModel>(ReferenceEqualityComparer.Instance);
            if (!force && previousMembers?.SetEquals(currentMembers) == true)
                return false;

            var affectedMembers = new HashSet<NodeViewModel>(
                previousMembers ?? [],
                ReferenceEqualityComparer.Instance);
            affectedMembers.UnionWith(currentMembers);
            _groupMembership[group] = currentMembers;

            if (_sheet.RuntimeKind == RuntimeKind.DockerEngine && group.Type == GroupType.General)
                return false;

            bool affected = false;
            foreach (NodeViewModel member in affectedMembers)
                affected |= MarkCurrentItemPending(member);
            return affected;
        }

        private bool MarkConnectorEndpointsPending(
            ConnectorViewModel connector,
            ConnectableItemViewModel? excluded = null)
        {
            if (!_sheet.IsSyncEnabled)
                return false;

            if (_sheet.RuntimeKind == RuntimeKind.DockerEngine && connector.RelationType != RelationType.VolumeMount)
                return false;

            MarkSwarmReferenceTopologyManaged(connector);
            bool affected = false;
            if (connector.Source is ConnectableItemViewModel source && !ReferenceEquals(source, excluded))
                affected |= MarkCurrentItemPending(source);
            if (connector.Target is ConnectableItemViewModel target && !ReferenceEquals(target, excluded))
                affected |= MarkCurrentItemPending(target);
            return affected;
        }

        internal void MarkSwarmTopologyChanged(NodeViewModel service)
        {
            if (_sheet.IsSyncEnabled)
            {
                if (MarkCurrentItemPending(service))
                    _sheet.MarkSynchronizationDirty();
            }
            else
                RecordOfflineItemChange(service);
        }

        private static void MarkSwarmReferenceTopologyManaged(ConnectorViewModel connector)
        {
            if (connector.RelationType is not RelationType.SwarmSecretReference and
                not RelationType.SwarmConfigReference)
            {
                return;
            }

            NodeViewModel? serviceNode = connector.Source as NodeViewModel;
            if (serviceNode?.ResourceKind != RuntimeResourceKind.SwarmService)
                serviceNode = connector.Target as NodeViewModel;
            if (serviceNode?.ResourceKind != RuntimeResourceKind.SwarmService)
                return;

            if (connector.RelationType == RelationType.SwarmSecretReference)
                serviceNode.SwarmDiagramManagesSecrets = true;
            else
                serviceNode.SwarmDiagramManagesConfigs = true;
        }

        private void RecordOfflineItemChange(ConnectableItemViewModel item)
        {
            if (!IsRuntimeResource(item))
                return;

            DiagramResourceBinding? binding = FindBinding(item);
            string bindingId = binding?.BindingId ?? item.SyncBindingId;
            if (binding?.HasEverApplied == true || item.HasEverApplied ||
                binding?.Ownership == DiagramResourceOwnership.Managed ||
                item.ResourceOwnership == DiagramResourceOwnership.Managed)
            {
                _sheet.RecordOfflineDesignChange(bindingId);
            }
        }

        private void RecordOfflineConnectorChange(ConnectorViewModel connector)
        {
            if (_sheet.RuntimeKind == RuntimeKind.DockerEngine && connector.RelationType != RelationType.VolumeMount)
                return;

            if (connector.Source is ConnectableItemViewModel source)
                RecordOfflineItemChange(source);
            if (connector.Target is ConnectableItemViewModel target)
                RecordOfflineItemChange(target);
        }

        private bool RefreshGroupMountSignatures(bool trackChanges)
        {
            if (_sheet.RuntimeKind != RuntimeKind.DockerEngine ||
                (_groupMountSignatures.Count == 0 && !_sheet.Connectors.Any(connector =>
                    connector.RelationType is RelationType.ContainerToGroup or RelationType.GroupVolumeMount)))
                return false;

            var current = new Dictionary<NodeViewModel, string>(ReferenceEqualityComparer.Instance);
            foreach (NodeViewModel container in _sheet.Nodes.Where(node => node.Type == NodeType.Container))
            {
                var signature = new StringBuilder();
                foreach (ContainerMountSpec mount in DockerGroupConnections.GroupMounts(_sheet, container)
                             .OrderBy(mount => mount.Target, StringComparer.Ordinal)
                             .ThenBy(mount => mount.Source, StringComparer.Ordinal)
                             .ThenBy(mount => mount.ReadOnly)
                             .ThenBy(mount => mount.VolumeNoCopy))
                {
                    Append(signature, mount.Target);
                    Append(signature, mount.Source);
                    Append(signature, mount.ReadOnly);
                    Append(signature, mount.VolumeNoCopy);
                }
                if (signature.Length != 0)
                    current.Add(container, signature.ToString());
            }

            bool changed = false;
            if (trackChanges)
            {
                foreach (NodeViewModel container in _groupMountSignatures.Keys.Union(current.Keys))
                {
                    if (!_sheet.Nodes.Contains(container) ||
                        _groupMountSignatures.GetValueOrDefault(container) == current.GetValueOrDefault(container))
                        continue;

                    if (!_sheet.IsSyncEnabled)
                        RecordOfflineItemChange(container);
                    else
                        changed |= MarkCurrentItemPending(container, groupMountsChanged: true);
                }
            }

            _groupMountSignatures.Clear();
            foreach (var (container, signature) in current)
                _groupMountSignatures.Add(container, signature);
            return changed;
        }

        private DiagramResourceBinding EnsureBinding(ConnectableItemViewModel item)
        {
            if (string.IsNullOrWhiteSpace(item.SyncBindingId))
                item.SyncBindingId = Guid.NewGuid().ToString("N");

            DiagramResourceBinding? binding = FindBinding(item);
            if (binding != null)
                return binding;

            binding = new DiagramResourceBinding
            {
                BindingId = item.SyncBindingId,
                LocalResourceId = item.Id,
                ResourceKind = ResolveResourceKind(item)
            };
            _sheet.ResourceBindings.Add(binding);
            return binding;
        }

        private DiagramResourceBinding? FindBinding(ConnectableItemViewModel item) =>
                        _sheet.ResourceBindings.FirstOrDefault(binding =>
                string.Equals(binding.BindingId, item.SyncBindingId, StringComparison.Ordinal));

        private static DiagramResourceOwnership ResolveInitialOwnership(
            ConnectableItemViewModel item,
            DiagramResourceBinding binding)
        {
            if (item.ResourceOwnership != DiagramResourceOwnership.LocalOnly)
                return item.ResourceOwnership;
            if (binding.Ownership != DiagramResourceOwnership.LocalOnly)
                return binding.Ownership;

            if (item is NodeViewModel { Type: NodeType.Volume, VolumeExternal: true } ||
                item is GroupViewModel { Type: GroupType.Network, External: true } ||
                HasRuntimeAssociation(item, binding))
            {
                return DiagramResourceOwnership.ExternalReference;
            }

            return DiagramResourceOwnership.Managed;
        }

        private static bool HasRuntimeAssociation(
            ConnectableItemViewModel item,
            DiagramResourceBinding binding) =>
            item.HasEverApplied ||
            binding.HasEverApplied ||
            !string.IsNullOrWhiteSpace(GetRuntimeResourceId(item)) ||
            !string.IsNullOrWhiteSpace(binding.RuntimeResourceId);

        private static string GetRuntimeResourceId(ConnectableItemViewModel item) => item switch
        {
            NodeViewModel { Type: NodeType.Volume } volume => volume.DockerVolumeIdentity,
            NodeViewModel node when !string.IsNullOrWhiteSpace(node.RuntimeResourceId) => node.RuntimeResourceId,
            NodeViewModel node => node.ContainerId,
            GroupViewModel group => group.DockerNetworkId,
            _ => item.RuntimeResourceId
        };

        private static void CopyRuntimeIdentity(
            ConnectableItemViewModel item,
            DiagramResourceBinding binding)
        {
            string runtimeId = GetRuntimeResourceId(item);
            if (!string.IsNullOrWhiteSpace(runtimeId))
                binding.RuntimeResourceId = runtimeId;
            binding.RuntimeResourceName = item.Name;
        }

        private static void UpdateItemAndBinding(
            ConnectableItemViewModel item,
            DiagramResourceBinding binding,
            DiagramResourceOwnership ownership,
            DiagramResourceSyncState state)
        {
            UpdateBinding(item, binding, ownership, state);
            ApplyBindingToItem(item, binding);
        }

        private static void UpdateBinding(
            ConnectableItemViewModel item,
            DiagramResourceBinding binding,
            DiagramResourceOwnership ownership,
            DiagramResourceSyncState state)
        {
            binding.LocalResourceId = item.Id;
            binding.ResourceKind = ResolveResourceKind(item);
            binding.Ownership = ownership;
            binding.SyncState = state;
            binding.RuntimeResourceName = item.Name;
            binding.OwnershipLabel = item.OwnershipLabel;
            if (item is NodeViewModel imageNode &&
                binding.ResourceKind is RuntimeResourceKind.DockerContainer or RuntimeResourceKind.SwarmService)
            {
                binding.ImageReference = imageNode.ImageName;
                binding.ImageDigest = imageNode.ImageDigest;
            }
            binding.LastAppliedFingerprint = item.LastAppliedFingerprint;
            binding.LastVerifiedAtUtc = item.LastSyncVerifiedAtUtc;
            binding.LastError = item.LastSyncError;
            CopyRuntimeIdentity(item, binding);

            if (!string.IsNullOrWhiteSpace(binding.RuntimeResourceId))
                binding.HasEverApplied = true;

            binding.ExternalReference = ownership == DiagramResourceOwnership.ExternalReference
                ? !string.IsNullOrWhiteSpace(binding.RuntimeResourceId)
                    ? binding.RuntimeResourceId
                    : binding.RuntimeResourceName
                : string.Empty;
        }

        private static void ApplyBindingToItem(ConnectableItemViewModel item, DiagramResourceBinding binding)
        {
            item.SyncBindingId = binding.BindingId;
            item.ResourceOwnership = binding.Ownership;
            item.ResourceSyncState = binding.SyncState;
            if (!string.IsNullOrWhiteSpace(binding.RuntimeResourceId))
            {
                item.RuntimeResourceId = binding.RuntimeResourceId;
                item.HasEverApplied = true;
            }
        }

        private static void SetLocalOnly(ConnectableItemViewModel item)
        {
            item.ResourceOwnership = DiagramResourceOwnership.LocalOnly;
            item.ResourceSyncState = DiagramResourceSyncState.LocalOnly;
        }

        private void RemoveLegacySwarmVolumeBinding(NodeViewModel volume)
        {
            foreach (DiagramResourceBinding binding in _sheet.ResourceBindings
                         .Where(candidate => string.Equals(
                             candidate.BindingId,
                             volume.SyncBindingId,
                             StringComparison.Ordinal))
                         .ToList())
            {
                _sheet.ResourceBindings.Remove(binding);
            }

            volume.RuntimeResourceId = string.Empty;
            volume.VolumeRuntimeVersion = string.Empty;
            volume.ContainerId = string.Empty;
            volume.OwnershipLabel = string.Empty;
            volume.HasEverApplied = false;
            volume.LastAppliedFingerprint = string.Empty;
            volume.LastSyncError = string.Empty;
            volume.SetDockerConnection(false);
        }

        private static bool IsRuntimeResource(ConnectableItemViewModel item)
        {
            if (item.RuntimeKind == RuntimeKind.Kubernetes)
                return false;

            return item switch
            {
                NodeViewModel node => node.ResourceKind switch
                {
                    RuntimeResourceKind.DockerContainer or
                    RuntimeResourceKind.DockerVolume or
                    RuntimeResourceKind.SwarmService or
                    RuntimeResourceKind.SwarmSecret or
                    RuntimeResourceKind.SwarmConfig => true,
                    RuntimeResourceKind.Unspecified => node.Type is NodeType.Container or NodeType.Volume,
                    _ => false
                },
                GroupViewModel group => group.ResourceKind switch
                {
                    RuntimeResourceKind.DockerNetwork or
                    RuntimeResourceKind.SwarmOverlayNetwork => true,
                    RuntimeResourceKind.Unspecified => group.Type == GroupType.Network,
                    _ => false
                },
                _ => false
            };
        }

        private static RuntimeResourceKind ResolveResourceKind(ConnectableItemViewModel item)
        {
            if (item.ResourceKind != RuntimeResourceKind.Unspecified)
                return item.ResourceKind;

            return item switch
            {
                NodeViewModel { Type: NodeType.Container } => RuntimeResourceKind.DockerContainer,
                NodeViewModel { Type: NodeType.Volume } => RuntimeResourceKind.DockerVolume,
                NodeViewModel { Type: NodeType.Internet } => RuntimeResourceKind.ExternalTraffic,
                NodeViewModel { Type: NodeType.HostPath } => RuntimeResourceKind.HostPathReference,
                GroupViewModel { Type: GroupType.Network } => RuntimeResourceKind.DockerNetwork,
                GroupViewModel => RuntimeResourceKind.VisualGroup,
                _ => RuntimeResourceKind.Unspecified
            };
        }

        private static string BuildItemSignature(ConnectableItemViewModel item)
        {
            var builder = new StringBuilder();
            Append(builder, item.RuntimeKind);
            Append(builder, item.ResourceKind);
            Append(builder, item.BindingState);
            Append(builder, item.Name);

            if (item is NodeViewModel node)
            {
                Append(builder, node.Type);
                Append(builder, node.ImageName);
                Append(builder, node.HostPath);
                Append(builder, node.PortInfo);
                Append(builder, node.Driver);
                Append(builder, node.RestartPolicy);
                Append(builder, node.EffectiveVolumeName);
                Append(builder, node.VolumeExternal);
                Append(builder, node.SwarmMode);
                Append(builder, node.TargetSwarmReplicas);
                Append(builder, node.SwarmDiagramManagesPublishedPorts);
                Append(builder, node.SwarmDiagramManagesMounts);
                Append(builder, node.SwarmDiagramManagesNetworks);
                Append(builder, node.SwarmDiagramManagesSecrets);
                Append(builder, node.SwarmDiagramManagesConfigs);
                Append(builder, node.SwarmServiceDesignJson);
                Append(builder, node.SwarmDesignManagesPlacement);
                AppendSequence(builder, node.PortBindings);
                AppendSequence(builder, node.EnvironmentVariables);
                Append(builder, node.ContainerCommand);
                Append(builder, node.ContainerTty);
                Append(builder, node.ContainerMemoryMb);
                Append(builder, node.ContainerCpuCount);
                Append(builder, node.ContainerNetworkMode);
                AppendDictionary(builder, node.VolumeLabels);
                AppendDictionary(builder, node.VolumeDriverOptions);
                foreach (ContainerMountSpec mount in node.MountSpecifications
                             .OrderBy(mount => mount.Target, StringComparer.Ordinal)
                             .ThenBy(mount => mount.Source, StringComparer.Ordinal))
                {
                    Append(builder, mount.Kind);
                    Append(builder, mount.Source);
                    Append(builder, mount.Target);
                    Append(builder, mount.ReadOnly);
                    Append(builder, mount.BindPropagation);
                    Append(builder, mount.VolumeNoCopy);
                    Append(builder, mount.TmpfsSizeBytes);
                    Append(builder, mount.TmpfsMode);
                }
            }
            else if (item is GroupViewModel group)
            {
                Append(builder, group.Type);
                Append(builder, group.Driver);
                Append(builder, group.Subnet);
                Append(builder, group.Gateway);
                Append(builder, group.IpRange);
                Append(builder, group.Internal);
                Append(builder, group.Attachable);
                Append(builder, group.EnableIPv6);
                Append(builder, group.External);
                AppendDictionary(builder, group.Labels);
                AppendDictionary(builder, group.DriverOptions);
                AppendDictionary(builder, group.AuxAddresses);
                AppendSequence(builder, group.ContainedNodes.Select(node => node.Id));
            }

            return builder.ToString();
        }

        private static string BuildConnectorSignature(ConnectorViewModel connector)
        {
            var builder = new StringBuilder();
            Append(builder, connector.Source.Id);
            Append(builder, connector.Target.Id);
            Append(builder, connector.SourceDir);
            Append(builder, connector.TargetDir);
            Append(builder, connector.IsBidirectional);
            Append(builder, connector.RelationType);
            Append(builder, connector.MountPath);
            Append(builder, connector.MountKind);
            Append(builder, connector.MountReadOnly);
            Append(builder, connector.MountOptions);
            Append(builder, connector.IpAddress);
            Append(builder, connector.SourceDataLabel);
            Append(builder, connector.TargetDataLabel);
            Append(builder, connector.PublishedPort);
            Append(builder, connector.TargetPort);
            Append(builder, connector.Protocol);
            Append(builder, connector.PublishMode);
            Append(builder, connector.SwarmReferenceTarget);
            Append(builder, connector.SwarmReferenceUid);
            Append(builder, connector.SwarmReferenceGid);
            Append(builder, connector.SwarmReferenceMode);
            return builder.ToString();
        }

        private static void AppendSequence(StringBuilder builder, IEnumerable<string>? values)
        {
            foreach (string value in values ?? [])
                Append(builder, value);
        }

        private static void AppendDictionary(
            StringBuilder builder,
            IReadOnlyDictionary<string, string>? values)
        {
            foreach ((string key, string value) in (values ?? new Dictionary<string, string>())
                         .OrderBy(pair => pair.Key, StringComparer.Ordinal))
            {
                Append(builder, key);
                Append(builder, value);
            }
        }

        private static void Append(StringBuilder builder, object? value)
        {
            string text = value?.ToString() ?? string.Empty;
            builder.Append(text.Length).Append(':').Append(text).Append('|');
        }
    }
}
