using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using System.Windows;
using Docker.DotNet.Models;
using DockerDiagram.Common;
using DockerDiagram.Contracts;
using DockerDiagram.Infrastructure;
using DockerDiagram.Models;
using DockerDiagram.ViewModels;

namespace DockerDiagram.ApplicationServices
{
    /// <summary>
    /// 다이어그램 변경 기록과 Docker 리소스를 포함한 Undo/Redo 작업을 구성합니다.
    /// </summary>
    public sealed class DiagramHistoryService
    {
        public sealed record DiagramState(
            HashSet<NodeViewModel> Nodes,
            HashSet<GroupViewModel> Groups,
            HashSet<ConnectorViewModel> Connectors);

        private readonly Func<SheetViewModel?> _getActiveSheet;
        private readonly Func<Task> _requestSync;
        private readonly Action _markModified;
        private readonly UndoRedoManagerViewModel _history;
        private readonly IDialogService _dialogService;
        private readonly ConditionalWeakTable<NodeViewModel, string> _volumeUndoBackups = new();
        private readonly ConditionalWeakTable<NodeViewModel, ContainerUndoSnapshot> _containerUndoSnapshots = new();

        private sealed record ContainerUndoSnapshot(ContainerInspectResponse Inspect, bool WasRunning);

        public DiagramHistoryService(
            Func<SheetViewModel?> getActiveSheet,
            Func<Task> requestSync,
            Action markModified,
            UndoRedoManagerViewModel history,
            IDialogService dialogService)
        {
            _getActiveSheet = getActiveSheet;
            _requestSync = requestSync;
            _markModified = markModified;
            _history = history;
            _dialogService = dialogService;
        }

        public static DiagramState CaptureState(SheetViewModel sheet)
        {
            return new DiagramState(
                new HashSet<NodeViewModel>(sheet.Nodes, ReferenceEqualityComparer.Instance),
                new HashSet<GroupViewModel>(sheet.Groups, ReferenceEqualityComparer.Instance),
                sheet.Connectors.ToHashSet());
        }

        public void RecordAdditions(
            SheetViewModel sheet,
            DiagramState before,
            string description,
            bool affectsDocker)
        {
            if (_history.IsReplayingSheet(sheet)) return;

            var addedNodes = sheet.Nodes.Where(n => !before.Nodes.Contains(n)).ToList();
            var addedGroups = sheet.Groups.Where(g => !before.Groups.Contains(g)).ToList();
            var addedConnectors = sheet.Connectors.Where(c => !before.Connectors.Contains(c)).ToList();

            if (addedNodes.Count == 0 && addedGroups.Count == 0 && addedConnectors.Count == 0) return;

            IDockerService targetService = sheet.DockerService;

            _history.RecordExecuted(new DelegateHistoryCommand(
                description,
                affectsDocker,
                undo: async () =>
                {
                    if (affectsDocker) await DeleteDockerObjectsAsync(sheet, targetService, addedNodes, addedGroups);
                    await RemoveDiagramBatchAsync(sheet, addedNodes, addedGroups, addedConnectors);
                    _markModified();
                },
                redo: async () =>
                {
                    if (affectsDocker) await RecreateDockerObjectsAsync(sheet, targetService, addedNodes, addedGroups);
                    await RestoreDiagramBatchAsync(sheet, addedNodes, addedGroups, addedConnectors);
                    _markModified();
                }), sheet);
        }

        public void RecordConnectorAdd(SheetViewModel sheet, ConnectorViewModel connector)
        {
            if (_history.IsReplayingSheet(sheet)) return;

            Action? restoreMount = null;
            _history.RecordExecuted(new DelegateHistoryCommand(
                "Add connector",
                affectsDocker: false,
                undo: () =>
                {
                    restoreMount = CaptureConnectorMount(connector);
                    sheet.Connectors.Remove(connector);
                    _markModified();
                    return Task.CompletedTask;
                },
                redo: () =>
                {
                    restoreMount?.Invoke();
                    if (!sheet.Connectors.Contains(connector)) sheet.Connectors.Add(connector);
                    _markModified();
                    return Task.CompletedTask;
                }), sheet);
        }

        internal Task CompleteNodeRectChangeAsync(NodeViewModel node, Rect before, Rect after, string description) =>
            node.ParentSheet is { } sheet
                ? CompletePlacementChangeAsync(sheet,
                    new Dictionary<NodeViewModel, Rect> { [node] = before },
                    new Dictionary<NodeViewModel, Rect> { [node] = after },
                    new Dictionary<GroupViewModel, Rect>(), new Dictionary<GroupViewModel, Rect>(),
                    new HashSet<NodeViewModel> { node }, description, $"{node.Id}:{description}")
                : Task.CompletedTask;

        internal Task CompleteGroupRectChangeAsync(GroupViewModel group, Rect before,
            IReadOnlyDictionary<NodeViewModel, Rect>? movedNodes, string description)
        {
            if (group.ParentSheet is not { } sheet) return Task.CompletedTask;
            IReadOnlyDictionary<NodeViewModel, Rect> beforeNodes = movedNodes ?? new Dictionary<NodeViewModel, Rect>();
            return CompletePlacementChangeAsync(sheet,
                beforeNodes,
                beforeNodes.Keys.ToDictionary(node => node, node => new Rect(node.X, node.Y, node.Width, node.Height)),
                new Dictionary<GroupViewModel, Rect> { [group] = before },
                new Dictionary<GroupViewModel, Rect> { [group] = new Rect(group.X, group.Y, group.Width, group.Height) },
                new HashSet<NodeViewModel>(), description);
        }

        public void RecordLayoutChange(
            SheetViewModel sheet,
            IReadOnlyDictionary<NodeViewModel, Rect> beforeNodes,
            IReadOnlyDictionary<NodeViewModel, Rect> afterNodes,
            IReadOnlyDictionary<GroupViewModel, Rect> beforeGroups,
            IReadOnlyDictionary<GroupViewModel, Rect> afterGroups,
            string description)
        {
            if (_history.IsReplayingSheet(sheet)) return;

            bool nodeChanged = beforeNodes.Any(pair => afterNodes.TryGetValue(pair.Key, out Rect after) && !RectEquals(pair.Value, after));
            bool groupChanged = beforeGroups.Any(pair => afterGroups.TryGetValue(pair.Key, out Rect after) && !RectEquals(pair.Value, after));
            if (!nodeChanged && !groupChanged) return;

            void Apply(
                IReadOnlyDictionary<NodeViewModel, Rect> nodeRects,
                IReadOnlyDictionary<GroupViewModel, Rect> groupRects)
            {
                using IDisposable layoutUpdate = sheet.BeginLayoutUpdate();
                foreach (var pair in nodeRects) ApplyRect(pair.Key, pair.Value);
                foreach (var pair in groupRects) ApplyRect(pair.Key, pair.Value);
                sheet.UpdateGroupLayering();
                _markModified();
            }

            _history.RecordExecuted(new DelegateHistoryCommand(
                description,
                affectsDocker: false,
                undo: () =>
                {
                    Apply(beforeNodes, beforeGroups);
                    return Task.CompletedTask;
                },
                redo: () =>
                {
                    Apply(afterNodes, afterGroups);
                    return Task.CompletedTask;
                }), sheet);
        }

        internal async Task CompletePlacementChangeAsync(
            SheetViewModel sheet,
            IReadOnlyDictionary<NodeViewModel, Rect> beforeNodes,
            IReadOnlyDictionary<NodeViewModel, Rect> afterNodes,
            IReadOnlyDictionary<GroupViewModel, Rect> beforeGroups,
            IReadOnlyDictionary<GroupViewModel, Rect> afterGroups,
            IReadOnlySet<NodeViewModel> independentNodes,
            string description,
            string? mergeKey = null)
        {
            if (_history.IsReplayingSheet(sheet)) return;
            var movedNodes = beforeNodes.Where(pair => !RectEquals(pair.Value, afterNodes[pair.Key]))
                .Select(pair => pair.Key).ToHashSet();
            var movedGroups = beforeGroups.Where(pair => !RectEquals(pair.Value, afterGroups[pair.Key]))
                .Select(pair => pair.Key).ToHashSet();
            if (movedNodes.Count == 0 && movedGroups.Count == 0) return;

            var changes = new List<MembershipChange>();
            foreach (GroupViewModel group in sheet.Groups)
            {
                IEnumerable<NodeViewModel> affectedNodes = movedGroups.Contains(group) ? sheet.Nodes : movedNodes;
                foreach (NodeViewModel node in affectedNodes)
                {
                    bool wasMember = group.ContainedNodes.Contains(node);
                    bool isMember = IsNodeInsideGroup(node, group);
                    if (wasMember == isMember || (!wasMember && group.IsLayoutAttached(node) && !independentNodes.Contains(node)))
                        continue;

                    bool affectsRuntime = group.WillChangeDockerNetworkMembership(node);
                    changes.Add(new MembershipChange(group, node, wasMember,
                        affectsRuntime ? (group.DockerNetworkId, node.ContainerId) : null));
                }
            }
            bool affectsDocker = changes.Any(change => change.RuntimeIdentity.HasValue);
            var changedMemberships = changes.Select(change => (change.Group, change.Node)).ToHashSet();

            void ApplyLayout(IReadOnlyDictionary<NodeViewModel, Rect> nodes, IReadOnlyDictionary<GroupViewModel, Rect> groups)
            {
                using IDisposable layout = sheet.BeginLayoutUpdate();
                foreach (var (group, rect) in groups) ApplyRect(group, rect);
                foreach (var (node, rect) in nodes) ApplyRect(node, rect);
                sheet.UpdateGroupLayering();
            }

            async Task ApplyMembershipAsync(bool forward)
            {
                using IDisposable? mutation = affectsDocker ? sheet.BeginRuntimeMutation() : null;
                foreach (MembershipChange change in changes)
                {
                    if (!sheet.Groups.Contains(change.Group) || !sheet.Nodes.Contains(change.Node) ||
                        (change.RuntimeIdentity is { } identity &&
                         (!change.Group.WillChangeDockerNetworkMembership(change.Node) ||
                          identity != (change.Group.DockerNetworkId, change.Node.ContainerId))))
                        throw new InvalidOperationException("이동 당시의 Docker 네트워크 또는 컨테이너를 확인할 수 없습니다.");
                }

                var completed = new Stack<MembershipChange>();
                try
                {
                    IEnumerable<MembershipChange> ordered = forward ? changes : changes.AsEnumerable().Reverse();
                    foreach (MembershipChange change in ordered)
                    {
                        bool shouldBeMember = change.WasMember != forward;
                        if (change.Group.ContainedNodes.Contains(change.Node) == shouldBeMember) continue;
                        await change.ApplyAsync(shouldBeMember);
                        completed.Push(change);
                    }
                }
                catch (Exception error)
                {
                    var rollbackErrors = new List<string>();
                    while (completed.TryPop(out MembershipChange change))
                    {
                        try { await change.ApplyAsync(change.WasMember == forward); }
                        catch (Exception rollbackError) { rollbackErrors.Add(rollbackError.GetBaseException().Message); }
                    }
                    if (rollbackErrors.Count > 0)
                        throw new InvalidOperationException($"{error.Message}\n그룹 소속 복구 실패: {string.Join(", ", rollbackErrors)}", error);
                    throw;
                }
            }

            async Task ReplayAsync(bool forward)
            {
                var nodes = forward ? afterNodes : beforeNodes;
                var groups = forward ? afterGroups : beforeGroups;
                foreach (GroupViewModel group in sheet.Groups.Where(group => group.Type == GroupType.Network))
                {
                    bool repositionGroup = groups.TryGetValue(group, out Rect bounds);
                    if (!repositionGroup) bounds = new Rect(group.X, group.Y, group.Width, group.Height);
                    IEnumerable<NodeViewModel> affectedNodes = repositionGroup ? sheet.Nodes : nodes.Keys;
                    foreach (NodeViewModel node in affectedNodes)
                    {
                        if (!group.WillChangeDockerNetworkMembership(node) ||
                            changedMemberships.Contains((group, node)))
                            continue;
                        Rect position = nodes.TryGetValue(node, out Rect moved) ? moved : new Rect(node.X, node.Y, node.Width, node.Height);
                        bool isMember = group.ContainedNodes.Contains(node);
                        if (isMember != bounds.Contains(new Point(position.X + position.Width / 2, position.Y + position.Height / 2)) &&
                            (isMember || !group.IsLayoutAttached(node)))
                            throw new InvalidOperationException("이동 이후 Docker 네트워크 소속이 바뀌어 이 기록을 적용할 수 없습니다.");
                    }
                }
                await ApplyMembershipAsync(forward);
                ApplyLayout(nodes, groups);
                _markModified();
            }

            try
            {
                await ApplyMembershipAsync(forward: true);
            }
            catch
            {
                ApplyLayout(beforeNodes, beforeGroups);
                throw;
            }

            sheet.UpdateGroupLayering();
            _history.RecordExecuted(new DelegateHistoryCommand(description, affectsDocker,
                undo: () => ReplayAsync(forward: false), redo: () => ReplayAsync(forward: true),
                mergeKey: changes.Count == 0 ? mergeKey : null), sheet);
            _markModified();
        }

        private readonly record struct MembershipChange(GroupViewModel Group, NodeViewModel Node, bool WasMember,
            (string NetworkId, string ContainerId)? RuntimeIdentity)
        {
            internal async Task ApplyAsync(bool member)
            {
                bool restoreOnly = !RuntimeIdentity.HasValue;
                if (member) await Group.AddNodeAsync(Node, isRestoring: restoreOnly);
                else await Group.RemoveNodeAsync(Node, isRestoring: restoreOnly);
                if (Group.ContainedNodes.Contains(Node) != member)
                    throw new InvalidOperationException($"'{Node.Name}'의 '{Group.Title}' 소속을 변경하지 못했습니다.");
            }
        }

        public IHistoryCommand CreateConnectorDeleteCommand(SheetViewModel sheet, ConnectorViewModel connector)
        {
            Action? restoreMount = CaptureConnectorMount(connector);
            return new DelegateHistoryCommand(
                "Delete connector",
                affectsDocker: false,
                undo: () =>
                {
                    restoreMount?.Invoke();
                    if (!sheet.Connectors.Contains(connector)) sheet.Connectors.Add(connector);
                    _markModified();
                    return Task.CompletedTask;
                },
                redo: () =>
                {
                    sheet.Connectors.Remove(connector);
                    _markModified();
                    return Task.CompletedTask;
                });
        }

        private static Action? CaptureConnectorMount(ConnectorViewModel connector)
        {
            if (!DockerGroupConnections.TryGetDirectMount(connector, out var mount)) return null;
            var saved = mount.Container.MountSpecifications.Where(spec =>
                DockerGroupConnections.MatchesSavedMount(mount, spec)).Select(spec => spec.Clone()).ToArray();
            if (saved.Length == 0) return null;

            return () =>
            {
                if (!mount.Container.MountSpecifications.Any(spec => DockerGroupConnections.MatchesSavedMount(mount, spec)))
                    mount.Container.SetMountSpecifications(mount.Container.MountSpecifications.Concat(saved));
            };
        }

        public IHistoryCommand CreateNodeDeleteCommand(
            SheetViewModel sheet,
            NodeViewModel node,
            bool deleteDocker,
            bool forceVolumeDelete = false,
            bool deleteExternalVolume = false)
        {
            var diagramNodes = new List<NodeViewModel> { node };
            diagramNodes.AddRange(DiagramDeletionSupport.FindExclusiveAutoGeneratedDependents(sheet, node));
            var diagramNodeSet = diagramNodes.ToHashSet();
            var relatedConnectors = sheet.Connectors.Where(connector =>
                    (connector.Source is NodeViewModel source && diagramNodeSet.Contains(source)) ||
                    (connector.Target is NodeViewModel target && diagramNodeSet.Contains(target)))
                .ToList();
            var containingGroups = diagramNodes.ToDictionary(
                diagramNode => diagramNode,
                diagramNode => sheet.Groups.Where(group => group.ContainedNodes.Contains(diagramNode)).ToList());
            Action?[] restoreMounts = relatedConnectors.Select(CaptureConnectorMount).ToArray();
            bool affectsDocker = deleteDocker && IsDockerEngineOwnedNode(node, deleteExternalVolume);
            IDockerService targetService = sheet.DockerService;

            return new DelegateHistoryCommand(
                affectsDocker ? $"Delete Docker {node.Type}: {node.Name}" : $"Delete diagram node: {node.Name}",
                affectsDocker,
                undo: async () =>
                {
                    using IDisposable? runtimeMutation = affectsDocker ? sheet.BeginRuntimeMutation() : null;
                    if (affectsDocker)
                    {
                        await RecreateDockerObjectsAsync(
                            sheet,
                            targetService,
                            new[] { node },
                            Array.Empty<GroupViewModel>(),
                            recreateDeletedExternalVolumes: deleteExternalVolume);
                    }
                    foreach (Action? restoreMount in restoreMounts) restoreMount?.Invoke();
                    await RestoreNodesDiagramAsync(sheet, diagramNodes, relatedConnectors, containingGroups);
                    _markModified();
                },
                redo: async () =>
                {
                    using IDisposable? runtimeMutation = affectsDocker ? sheet.BeginRuntimeMutation() : null;
                    if (affectsDocker)
                    {
                        await DeleteDockerObjectsAsync(
                            sheet,
                            targetService,
                            new[] { node },
                            Array.Empty<GroupViewModel>(),
                            forceVolumeDelete,
                            deleteExternalVolume);
                        sheet.ForgetSynchronizationBinding(node);
                    }

                    await RemoveNodesFromDiagramOnlyAsync(sheet, diagramNodes, relatedConnectors, containingGroups);
                    _markModified();
                });
        }

        public IHistoryCommand CreateGroupDeleteCommand(
            SheetViewModel sheet,
            GroupViewModel group,
            bool deleteDocker)
        {
            var relatedConnectors = sheet.Connectors
                .Where(c => c.Source == (IConnectableItem)group || c.Target == (IConnectableItem)group)
                .ToList();
            var containedNodes = group.ContainedNodes.ToList();
            bool affectsDocker = deleteDocker && IsDockerEngineOwnedNetwork(group);
            IDockerService targetService = sheet.DockerService;

            return new DelegateHistoryCommand(
                affectsDocker ? $"Delete Docker network: {group.Title}" : $"Delete diagram group: {group.Title}",
                affectsDocker,
                undo: async () =>
                {
                    using IDisposable? runtimeMutation = affectsDocker ? sheet.BeginRuntimeMutation() : null;
                    if (affectsDocker) await RecreateDockerObjectsAsync(sheet, targetService, Array.Empty<NodeViewModel>(), new[] { group });
                    await RestoreGroupDiagramAsync(sheet, group, relatedConnectors, containedNodes);
                    _markModified();
                },
                redo: async () =>
                {
                    using IDisposable? runtimeMutation = affectsDocker ? sheet.BeginRuntimeMutation() : null;
                    if (affectsDocker)
                    {
                        await DeleteDockerObjectsAsync(
                            sheet,
                            targetService,
                            Array.Empty<NodeViewModel>(),
                            new[] { group });
                        sheet.ForgetSynchronizationBinding(group);
                    }
                    await RemoveGroupFromDiagramOnlyAsync(sheet, group, relatedConnectors);
                    _markModified();
                });
        }

        public async Task<(bool ShouldDelete, bool Force)> ConfirmVolumeDockerDeleteAsync(
            IVolumeService volumeService,
            string volumeName,
            bool allowForceAttempt)
        {
            var usedBy = await volumeService.GetContainersUsingVolumeAsync(volumeName);
            if (usedBy.Count == 0) return (true, false);

            string containerList = string.Join("\n", usedBy.Select(name => $"- {name}"));

            if (!allowForceAttempt)
            {
                _dialogService.ShowInfo(
                    $"볼륨 '{volumeName}'은(는) 현재 컨테이너에서 사용 중이라 Docker 삭제를 보호했습니다.\n\n사용 중인 컨테이너:\n{containerList}",
                    "Volume Delete Protection");
                return (false, false);
            }

            var result = _dialogService.ShowYesNoCancel(
                $"볼륨 '{volumeName}'은(는) 현재 컨테이너에서 사용 중입니다.\n\n" +
                $"사용 중인 컨테이너:\n{containerList}\n\n" +
                "[예(Yes)] : 강제 삭제를 시도\n" +
                "[아니요(No)] : 보호하고 취소\n" +
                "[취소(Cancel)] : 취소",
                "Volume Delete Protection");

            return result == DialogChoice.Yes ? (true, true) : (false, false);
        }

        private async Task DeleteDockerObjectsAsync(
            SheetViewModel sheet,
            IDockerService targetService,
            IEnumerable<NodeViewModel> nodes,
            IEnumerable<GroupViewModel> groups,
            bool forceVolumeDelete = false,
            bool deleteExternalVolumes = false)
        {
            foreach (var node in nodes)
            {
                if (node.Type == NodeType.Container && !string.IsNullOrWhiteSpace(node.ContainerId))
                {
                    ContainerInspectResponse inspect = await targetService.InspectContainerAsync(node.ContainerId);
                    _ = DockerNetworkSafety.ResolveRecreationMode(inspect);
                    _containerUndoSnapshots.AddOrUpdate(node, new ContainerUndoSnapshot(
                        inspect,
                        inspect.State?.Running == true));
                    await targetService.RemoveContainerAsync(node.ContainerId);
                    node.ApplyObservedContainerState(connected: false, dockerState: "Removed");
                }
                else if (node.Type == NodeType.Volume)
                {
                    if (node.VolumeExternal && !deleteExternalVolumes) continue;

                    string volumeName = node.DockerVolumeIdentity;
                    if (string.IsNullOrWhiteSpace(volumeName))
                        throw new InvalidOperationException($"'{node.Name}' 볼륨의 Docker 이름을 확인할 수 없습니다.");
                    var decision = forceVolumeDelete
                        ? (ShouldDelete: true, Force: true)
                        : await ConfirmVolumeDockerDeleteAsync(
                            targetService,
                            volumeName,
                            allowForceAttempt: false);
                    if (!decision.ShouldDelete)
                        throw new InvalidOperationException($"볼륨 '{volumeName}'이 사용 중이어서 삭제하지 않았습니다.");

                    if (_history.IncludeVolumeBackupForUndo)
                    {
                        await DiagramSynchronizationOwnership.RequireVolumeVersionAsync(targetService, volumeName, node.VolumeRuntimeVersion);
                        await BackupVolumeForUndoAsync(targetService, node, deleteExternalVolumes);
                    }

                    await DiagramSynchronizationOwnership.RequireVolumeVersionAsync(targetService, volumeName, node.VolumeRuntimeVersion);
                    await targetService.RemoveVolumeAsync(volumeName, decision.Force);
                    await EnsureVolumeWasRemovedAsync(targetService, volumeName);
                    node.SetDockerConnection(false);
                }
            }

            foreach (var group in groups.Where(g => g.Type == GroupType.Network))
            {
                if (group.External) continue;

                if (string.IsNullOrWhiteSpace(group.DockerNetworkId))
                    throw new InvalidOperationException($"'{group.Title}' 네트워크의 Docker ID가 없습니다.");
                await targetService.RemoveNetworkAsync(group.DockerNetworkId);
                group.IsDockerConnected = false;
            }

            if (ReferenceEquals(_getActiveSheet(), sheet))
                await _requestSync();
        }

        private static bool IsDockerEngineOwnedNode(NodeViewModel node, bool deleteExternalVolume = false)
        {
            if (node.IsDraft || node.Type == NodeType.Internet)
                return false;
            if (node.ResourceKind is RuntimeResourceKind.SwarmService or
                RuntimeResourceKind.SwarmVolume or RuntimeResourceKind.SwarmExternalTraffic or
                RuntimeResourceKind.SwarmSecret or RuntimeResourceKind.SwarmConfig)
                return false;
            if (node.Type == NodeType.Volume && node.VolumeExternal && !deleteExternalVolume)
                return false;
            return node.ResourceKind is RuntimeResourceKind.Unspecified or
                RuntimeResourceKind.DockerContainer or RuntimeResourceKind.DockerVolume;
        }

        private static bool IsDockerEngineOwnedNetwork(GroupViewModel group) =>
            !group.IsDraft &&
            group.Type == GroupType.Network &&
            !group.External &&
            group.ResourceKind is RuntimeResourceKind.Unspecified or RuntimeResourceKind.DockerNetwork;

        private async Task RecreateDockerObjectsAsync(
            SheetViewModel sheet,
            IDockerService targetService,
            IEnumerable<NodeViewModel> nodes,
            IEnumerable<GroupViewModel> groups,
            bool recreateDeletedExternalVolumes = false)
        {
            foreach (var group in groups.Where(g => g.Type == GroupType.Network))
            {
                try
                {
                    if (group.External)
                    {
                        var networks = await targetService.GetNetworksAsync();
                        string networkId = group.DockerNetworkId;
                        var existingNetwork = networks.FirstOrDefault(network => !string.IsNullOrWhiteSpace(networkId) &&
                            string.Equals(network.Id, networkId, StringComparison.OrdinalIgnoreCase));
                        if (existingNetwork == null)
                        {
                            throw new InvalidOperationException(
                                $"External network '{group.DockerNetworkName}' was not found.");
                        }

                        group.RuntimeResourceId = existingNetwork.Id;
                    }
                    else
                    {
                        group.RuntimeResourceId = await targetService.CreateNetworkAsync(group.ToNetworkCreateOptions());
                    }

                    group.IsDockerConnected = true;
                }
                catch (Exception ex)
                {
                    if (!DockerErrorClassifier.IsConflict(ex)) throw;
                    group.IsDockerConnected = true;
                }
            }

            foreach (var node in nodes)
            {
                if (node.Type == NodeType.Volume)
                {
                    string volumeName = node.DockerVolumeIdentity;
                    if (string.IsNullOrWhiteSpace(volumeName))
                        throw new InvalidOperationException($"'{node.Name}' 볼륨의 Docker 이름을 확인할 수 없습니다.");
                    var availableVolumes = await targetService.GetVolumesAsync();
                    if ((node.VolumeExternal && !recreateDeletedExternalVolumes) ||
                        availableVolumes.Any(volume => string.Equals(volume.Name, volumeName, StringComparison.Ordinal)))
                    {
                        await DiagramSynchronizationOwnership.RequireVolumeVersionAsync(
                            targetService, volumeName, node.VolumeRuntimeVersion);
                    }
                    else
                    {
                        string operationId = Guid.NewGuid().ToString("N");
                        var labels = new Dictionary<string, string>(node.VolumeLabels)
                        {
                            [ResidualCleanupOwnership.OperationLabelKey] = operationId
                        };
                        await targetService.CreateVolumeAsync(new VolumeCreateOptions
                        {
                            Name = node.Name,
                            DockerVolumeName = volumeName,
                            Driver = string.IsNullOrWhiteSpace(node.Driver) || node.Driver == "-" ? "local" : node.Driver,
                            Labels = labels,
                            DriverOptions = new Dictionary<string, string>(node.VolumeDriverOptions)
                        });
                        node.VolumeRuntimeVersion = await DiagramSynchronizationOwnership.ReadCreatedVolumeVersionAsync(
                            targetService, volumeName, operationId);
                    }

                    await RestoreVolumeFromUndoBackupAsync(targetService, node, recreateDeletedExternalVolumes);
                    node.SetDockerConnection(true);
                }
                else if (node.Type == NodeType.Container)
                {
                    if (!_containerUndoSnapshots.TryGetValue(node, out ContainerUndoSnapshot? snapshot))
                        throw new InvalidOperationException($"'{node.Name}' 컨테이너의 Undo 스냅샷이 없습니다.");

                    string newId = await targetService.RecreateContainerFromInspectAsync(
                        node.Name,
                        snapshot.Inspect,
                        snapshot.Inspect.HostConfig?.Binds?.ToList() ?? [],
                        snapshot.WasRunning);

                    node.ContainerId = newId;
                    node.SetDockerConnection(true);
                    await node.RefreshDetailsAsync();
                }
            }

            if (ReferenceEquals(_getActiveSheet(), sheet))
                await _requestSync();
        }

        private static async Task EnsureVolumeWasRemovedAsync(
            IVolumeService volumeService,
            string volumeName)
        {
            List<DockerVolume> remainingVolumes = await volumeService.GetVolumesAsync();
            if (remainingVolumes.Any(volume => string.Equals(
                    volume.Name,
                    volumeName,
                    StringComparison.Ordinal)))
            {
                throw new InvalidOperationException(
                    $"Docker가 볼륨 '{volumeName}' 삭제를 완료하지 않았습니다. 볼륨은 다이어그램에 유지됩니다.");
            }
        }

        private async Task BackupVolumeForUndoAsync(
            IVolumeService volumeService,
            NodeViewModel node,
            bool includeExternalVolume = false)
        {
            if (node.Type != NodeType.Volume || (node.VolumeExternal && !includeExternalVolume)) return;

            if (_volumeUndoBackups.TryGetValue(node, out var previousPath))
            {
                VolumeUndoBackupStore.DeleteFile(previousPath);
            }

            string backupPath = VolumeUndoBackupStore.CreateBackupPath(node.DockerVolumeIdentity);
            await volumeService.BackupVolumeAsync(node.DockerVolumeIdentity, backupPath);
            _volumeUndoBackups.AddOrUpdate(node, backupPath);
        }

        private async Task RestoreVolumeFromUndoBackupAsync(
            IVolumeService volumeService,
            NodeViewModel node,
            bool includeExternalVolume = false)
        {
            if (node.Type != NodeType.Volume || (node.VolumeExternal && !includeExternalVolume)) return;
            if (!_volumeUndoBackups.TryGetValue(node, out var backupPath)) return;
            if (!File.Exists(backupPath)) return;

            string volumeName = node.DockerVolumeIdentity;
            await DiagramSynchronizationOwnership.RequireVolumeVersionAsync(volumeService, volumeName, node.VolumeRuntimeVersion);
            await volumeService.RestoreVolumeAsync(volumeName, backupPath);
            node.SetDockerConnection(true);
            await node.RefreshDetailsAsync();
        }

        private static async Task RemoveDiagramBatchAsync(
            SheetViewModel sheet,
            List<NodeViewModel> nodes,
            List<GroupViewModel> groups,
            List<ConnectorViewModel> connectors)
        {
            foreach (var connector in connectors.ToList())
            {
                sheet.Connectors.Remove(connector);
            }

            foreach (var group in groups.ToList())
            {
                await RemoveGroupFromDiagramOnlyAsync(
                    sheet,
                    group,
                    sheet.Connectors
                        .Where(c => c.Source == (IConnectableItem)group || c.Target == (IConnectableItem)group)
                        .ToList());
            }

            foreach (var node in nodes.ToList())
            {
                await RemoveNodeFromDiagramOnlyAsync(
                    sheet,
                    node,
                    sheet.Connectors.Where(c => c.Source == node || c.Target == node).ToList(),
                    sheet.Groups.Where(g => g.ContainedNodes.Contains(node)).ToList());
            }
        }

        private static async Task RestoreDiagramBatchAsync(
            SheetViewModel sheet,
            List<NodeViewModel> nodes,
            List<GroupViewModel> groups,
            List<ConnectorViewModel> connectors)
        {
            foreach (var node in nodes)
            {
                if (!sheet.Nodes.Contains(node)) sheet.Nodes.Add(node);
            }

            foreach (var group in groups)
            {
                if (!sheet.Groups.Contains(group)) sheet.AddGroup(group);
            }

            foreach (var group in groups)
            {
                foreach (var node in nodes.Where(n => IsNodeInsideGroup(n, group)))
                {
                    await group.AddNodeAsync(node, isRestoring: true);
                }
            }

            foreach (var connector in connectors)
            {
                if (!sheet.Connectors.Contains(connector)) sheet.Connectors.Add(connector);
            }

            sheet.UpdateGroupLayering();
        }

        private static async Task RemoveNodeFromDiagramOnlyAsync(
            SheetViewModel sheet,
            NodeViewModel node,
            List<ConnectorViewModel> connectors,
            List<GroupViewModel> containingGroups)
        {
            foreach (var connector in connectors.ToList())
            {
                sheet.Connectors.Remove(connector);
            }

            foreach (var group in containingGroups.ToList())
            {
                await group.RemoveNodeAsync(node, isRestoring: true);
            }

            if (sheet.Nodes.Remove(node))
                node.Dispose();
        }

        private static Task RemoveGroupFromDiagramOnlyAsync(
            SheetViewModel sheet,
            GroupViewModel group,
            List<ConnectorViewModel> connectors)
        {
            DiagramDeletionSupport.RemoveGroupFromDiagram(sheet, group, connectors);
            return Task.CompletedTask;
        }

        private static async Task RemoveNodesFromDiagramOnlyAsync(
            SheetViewModel sheet,
            IReadOnlyCollection<NodeViewModel> nodes,
            IReadOnlyCollection<ConnectorViewModel> connectors,
            Dictionary<NodeViewModel, List<GroupViewModel>> containingGroups)
        {
            foreach (ConnectorViewModel connector in connectors)
                sheet.Connectors.Remove(connector);

            foreach (NodeViewModel node in nodes)
            {
                foreach (GroupViewModel group in containingGroups[node])
                    await group.RemoveNodeAsync(node, isRestoring: true);

                if (sheet.Nodes.Remove(node))
                    node.Dispose();
            }
        }

        private static async Task RestoreNodesDiagramAsync(
            SheetViewModel sheet,
            IReadOnlyCollection<NodeViewModel> nodes,
            IReadOnlyCollection<ConnectorViewModel> connectors,
            Dictionary<NodeViewModel, List<GroupViewModel>> containingGroups)
        {
            foreach (NodeViewModel node in nodes)
            {
                if (!sheet.Nodes.Contains(node)) sheet.Nodes.Add(node);
            }

            foreach (NodeViewModel node in nodes)
            {
                foreach (GroupViewModel group in containingGroups[node])
                {
                    if (sheet.Groups.Contains(group))
                        await group.AddNodeAsync(node, isRestoring: true);
                }
            }

            foreach (ConnectorViewModel connector in connectors)
            {
                if (!sheet.Connectors.Contains(connector)) sheet.Connectors.Add(connector);
            }
        }

        private static async Task RestoreGroupDiagramAsync(
            SheetViewModel sheet,
            GroupViewModel group,
            List<ConnectorViewModel> connectors,
            List<NodeViewModel> containedNodes)
        {
            if (!sheet.Groups.Contains(group)) sheet.AddGroup(group);

            foreach (var node in containedNodes)
            {
                if (sheet.Nodes.Contains(node))
                {
                    await group.AddNodeAsync(node, isRestoring: true);
                }
            }

            if (group.ResourceKind == RuntimeResourceKind.SwarmOverlayNetwork)
            {
                foreach (NodeViewModel service in containedNodes.Where(node =>
                             node.ResourceKind == RuntimeResourceKind.SwarmService))
                {
                    service.IsSwarmDiagramDirty = true;
                }
            }

            foreach (var connector in connectors)
            {
                if (!sheet.Connectors.Contains(connector)) sheet.Connectors.Add(connector);
            }

            sheet.UpdateGroupLayering();
        }

        private static void ApplyRect(ConnectableItemViewModel item, Rect rect)
        {
            item.X = rect.X;
            item.Y = rect.Y;
            item.Width = rect.Width;
            item.Height = rect.Height;
        }

        private static bool RectEquals(Rect a, Rect b)
        {
            return Math.Abs(a.X - b.X) < 0.1 &&
                   Math.Abs(a.Y - b.Y) < 0.1 &&
                   Math.Abs(a.Width - b.Width) < 0.1 &&
                   Math.Abs(a.Height - b.Height) < 0.1;
        }

        private static bool IsNodeInsideGroup(NodeViewModel node, GroupViewModel group)
        {
            var centerX = node.X + node.Width / 2;
            var centerY = node.Y + node.Height / 2;
            return centerX >= group.X &&
                   centerX <= group.X + group.Width &&
                   centerY >= group.Y &&
                   centerY <= group.Y + group.Height;
        }
    }
}
