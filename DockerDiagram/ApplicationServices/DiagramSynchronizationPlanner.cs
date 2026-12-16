using Docker.DotNet.Models;
using System.Security.Cryptography;
using System.Text;
using DockerDiagram.Contracts;
using DockerDiagram.Infrastructure;
using DockerDiagram.Models;
using DockerDiagram.ViewModels;

namespace DockerDiagram.ApplicationServices
{
    /// <summary>
    /// 시트의 저장된 동기화 의도와 현재 Docker 목록을 읽기 전용으로 비교합니다.
    /// 이름 충돌, 식별자 변경, 외부 참조 누락은 자동 추측하지 않고 충돌로 반환합니다.
    /// </summary>
    public sealed class DiagramSynchronizationPlanner
    {
        private const int ConcurrentInspectLimit = 4;

        [System.Diagnostics.CodeAnalysis.SuppressMessage(
            "Performance",
            "CA1822:Mark members as static",
            Justification = "Planner instances are injected into the executor and UI as a synchronization service boundary.")]
        public Task<DiagramSyncPlan> BuildPlanAsync(
            SheetViewModel sheet,
            CancellationToken cancellationToken = default) =>
            BuildPlanAsync(sheet, preparation: null, cancellationToken);

        internal async Task<DiagramSyncPlan> BuildPlanAsync(
            SheetViewModel sheet,
            DiagramSynchronizationTracker.Preparation? preparation,
            CancellationToken cancellationToken,
            IReadOnlySet<string>? deletionBindingIds = null)
        {
            ArgumentNullException.ThrowIfNull(sheet);
            long sourceDesiredRevision = sheet.DesiredRevision;
            long sourceAppliedRevision = sheet.AppliedRevision;
            long plannedDesiredRevision = preparation == null ? sourceDesiredRevision : sheet.NextDesiredRevision;

            if (!sheet.IsSyncEnabled && preparation == null)
            {
                return CreatePlan(
                    sheet,
                    sourceDesiredRevision,
                    sourceAppliedRevision,
                    false,
                    "이 시트는 비동기화 상태입니다. 먼저 동기화 대상으로 전환하세요.",
                    []);
            }

            bool available;
            try
            {
                available = await sheet.DockerService.PingAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                return CreateUnavailablePlan(
                    sheet,
                    sourceDesiredRevision,
                    sourceAppliedRevision,
                    $"Docker 연결 확인 실패: {ex.GetBaseException().Message}");
            }

            if (!available)
            {
                return CreateUnavailablePlan(
                    sheet,
                    sourceDesiredRevision,
                    sourceAppliedRevision,
                    "Docker에 연결할 수 없어 비교를 실행하지 못했습니다.");
            }

            IEnumerable<DiagramResourceBinding> candidates = preparation == null
                ? sheet.ResourceBindings
                : preparation.Bindings;
            List<DiagramResourceBinding> bindings = candidates
                .Where(binding => binding.ResourceKind != RuntimeResourceKind.SwarmVolume)
                .Where(binding => deletionBindingIds == null ||
                    (deletionBindingIds.Contains(binding.BindingId) && binding.Ownership == DiagramResourceOwnership.Managed))
                .OrderBy(binding => binding.ResourceKind)
                .ThenBy(binding => binding.RuntimeResourceName, StringComparer.OrdinalIgnoreCase)
                .ToList();
            var currentItems = preparation?.ItemsByBinding ?? sheet.Nodes.Cast<ConnectableItemViewModel>()
                .Concat(sheet.Groups)
                .GroupBy(item => item.SyncBindingId, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
            string sheetId = sheet.SheetId;
            RuntimeCatalog catalog = await LoadRuntimeCatalogAsync(
                sheet.DockerService,
                bindings.Select(binding => binding.ResourceKind).ToHashSet(),
                cancellationToken);
            await InspectCurrentPlanResourcesAsync(
                sheet.DockerService, catalog, sheetId, bindings, currentItems, cancellationToken);

            var planItems = new List<DiagramSyncPlanItem>(bindings.Count);
            foreach (DiagramResourceBinding binding in bindings)
            {
                cancellationToken.ThrowIfCancellationRequested();
                currentItems.TryGetValue(binding.BindingId, out ConnectableItemViewModel? item);
                DiagramResourceBinding plannedBinding = binding;
                if (deletionBindingIds != null)
                {
                    plannedBinding = binding.Clone();
                    plannedBinding.SyncState = DiagramResourceSyncState.DeletePending;
                }
                planItems.Add(BuildPlanItem(
                    plannedBinding,
                    item,
                    catalog,
                    sheet.DockerService,
                    sheetId));
            }

            planItems = planItems
                .OrderBy(item => ActionOrder(item.Action))
                .ThenBy(item => item.ResourceKindText, StringComparer.CurrentCulture)
                .ThenBy(item => item.ResourceName, StringComparer.CurrentCultureIgnoreCase)
                .ToList();

            string message = catalog.Errors.Count == 0 &&
                planItems.All(item => item.Action != DiagramSyncPlanAction.Unavailable)
                ? "Docker 상태를 읽어 동기화 계획을 만들었습니다. 아직 어떤 리소스도 변경하지 않았습니다."
                : "일부 Docker 리소스를 조회하지 못했습니다. 해당 항목은 계획에서 확인이 필요한 상태로 표시됩니다.";
            return CreatePlan(
                sheet,
                sourceDesiredRevision,
                sourceAppliedRevision,
                true,
                message,
                planItems,
                plannedDesiredRevision);
        }

        internal async Task<bool> RecordReviewedLegacyNetworkBaselinesAsync(
            SheetViewModel sheet,
            DiagramSyncPlan reviewedPlan,
            IReadOnlySet<string> approvedBindingIds,
            CancellationToken cancellationToken = default)
        {
            if (approvedBindingIds.Count == 0 || reviewedPlan.IsStale || reviewedPlan.SheetId != sheet.SheetId)
                return false;

            var approved = reviewedPlan.Items.Where(item => approvedBindingIds.Contains(item.BindingId) &&
                    item.LegacyNetworkBaselineDetails != null)
                .ToDictionary(item => item.BindingId, StringComparer.Ordinal);
            if (approved.Count != approvedBindingIds.Count) return false;

            DiagramSyncPlan current = await BuildPlanAsync(sheet, cancellationToken);
            if (!current.IsConnectionAvailable || current.IsStale || sheet.IsRuntimeMutationInProgress ||
                current.DesiredRevision != reviewedPlan.DesiredRevision ||
                current.AppliedRevision != reviewedPlan.AppliedRevision)
                return false;

            var currentItems = current.Items.ToDictionary(item => item.BindingId, StringComparer.Ordinal);
            var bindings = sheet.ResourceBindings.ToDictionary(binding => binding.BindingId, StringComparer.Ordinal);
            foreach (DiagramSyncPlanItem item in approved.Values)
            {
                if (!currentItems.TryGetValue(item.BindingId, out var fresh) || fresh.LegacyNetworkBaselineDetails == null ||
                    fresh.RuntimeResourceId != item.RuntimeResourceId || fresh.RuntimeVersionToken != item.RuntimeVersionToken ||
                    !bindings.TryGetValue(item.BindingId, out var binding) ||
                    !MatchesLegacyContainerVersion(binding, item.RuntimeVersionToken))
                    return false;
            }

            foreach (DiagramSyncPlanItem item in approved.Values)
                bindings[item.BindingId].LastObservedRuntimeVersionToken = item.RuntimeVersionToken;
            return true;
        }

        private static DiagramSyncPlanItem BuildPlanItem(
            DiagramResourceBinding binding,
            ConnectableItemViewModel? item,
            RuntimeCatalog catalog,
            IDockerService dockerService,
            string sheetId)
        {
            RuntimeResourceKind kind = binding.ResourceKind;
            string resourceName = GetResourceName(item, binding);
            string runtimeId = GetRuntimeId(binding, item);
            string desiredFingerprint = CreateDesiredFingerprint(item, binding, resourceName);
            string updateSummary = kind == RuntimeResourceKind.DockerContainer
                ? "writable layer를 snapshot 이미지로 보존한 뒤 로컬 설계 설정으로 컨테이너를 안전하게 교체할 계획입니다."
                : "현재 Docker 리소스에 로컬 설계 변경을 반영할 계획입니다.";

            if (kind == RuntimeResourceKind.DockerContainer &&
                (binding.SyncState is DiagramResourceSyncState.CreatePending or DiagramResourceSyncState.UpdatePending) &&
                item is NodeViewModel { ParentSheet: { } owner } container)
            {
                try
                {
                    _ = DockerGroupConnections.ResolveRuntimeMounts(owner, container, out _);
                }
                catch (Exception ex) when (ex is FormatException or InvalidOperationException)
                {
                    return CreateItem(binding, item, resourceName, runtimeId, DiagramSyncPlanAction.Conflict,
                        ex.Message, desiredFingerprint);
                }
            }

            if (kind == RuntimeResourceKind.SwarmService &&
                binding.SyncState == DiagramResourceSyncState.CreatePending &&
                item is NodeViewModel draftService &&
                string.IsNullOrWhiteSpace(draftService.ImageName))
            {
                return CreateItem(
                    binding,
                    item,
                    resourceName,
                    runtimeId,
                    DiagramSyncPlanAction.Conflict,
                    "Swarm 서비스에 사용할 이미지가 비어 있습니다. 노드 설정에서 이미지를 지정한 뒤 다시 비교하세요.",
                    desiredFingerprint);
            }

            if (kind == RuntimeResourceKind.SwarmService &&
                (binding.SyncState is DiagramResourceSyncState.CreatePending or DiagramResourceSyncState.UpdatePending) &&
                dockerService is not ISwarmServiceMutationService)
            {
                return CreateItem(
                    binding,
                    item,
                    resourceName,
                    runtimeId,
                    DiagramSyncPlanAction.Unsupported,
                    "현재 Swarm 연결은 service 생성·수정 capability를 제공하지 않습니다.",
                    desiredFingerprint);
            }

            if (kind == RuntimeResourceKind.SwarmService &&
                binding.SyncState == DiagramResourceSyncState.UpdatePending &&
                item is NodeViewModel placementNode &&
                placementNode.SwarmDesignManagesPlacement &&
                dockerService is not ISwarmPlacementConstraintMutationService)
            {
                return CreateItem(
                    binding,
                    item,
                    resourceName,
                    runtimeId,
                    DiagramSyncPlanAction.Unsupported,
                    "현재 Swarm 연결은 service placement constraint 수정을 지원하지 않습니다.",
                    desiredFingerprint);
            }

            if (kind == RuntimeResourceKind.SwarmService &&
                binding.SyncState == DiagramResourceSyncState.UpdatePending &&
                item is NodeViewModel swarmServiceNode &&
                (swarmServiceNode.SwarmDiagramManagesSecrets ||
                 swarmServiceNode.SwarmDiagramManagesConfigs ||
                 swarmServiceNode.ParentSheet?.Connectors.Any(connector =>
                     (ReferenceEquals(connector.Source, swarmServiceNode) ||
                      ReferenceEquals(connector.Target, swarmServiceNode)) &&
                     (connector.RelationType is RelationType.SwarmSecretReference or RelationType.SwarmConfigReference)) == true) &&
                dockerService is not ISwarmDataResourceMutationService)
            {
                return CreateItem(
                    binding,
                    item,
                    resourceName,
                    runtimeId,
                    DiagramSyncPlanAction.Unsupported,
                    "현재 Swarm 연결은 service의 Secret/Config 참조 수정을 지원하지 않습니다.",
                    desiredFingerprint);
            }

            if (catalog.UnsupportedKinds.Contains(kind))
            {
                return CreateItem(
                    binding,
                    item,
                    resourceName,
                    runtimeId,
                    DiagramSyncPlanAction.Unsupported,
                    "현재 연결에서는 이 리소스 종류의 비교를 지원하지 않습니다.",
                    desiredFingerprint);
            }

            if (catalog.Errors.TryGetValue(kind, out string? queryError))
            {
                return CreateItem(
                    binding,
                    item,
                    resourceName,
                    runtimeId,
                    DiagramSyncPlanAction.Unavailable,
                    queryError,
                    desiredFingerprint);
            }

            RuntimeMatch match = catalog.Match(
                kind,
                runtimeId,
                resourceName,
                sheetId,
                binding.BindingId);
            if (match.IsAmbiguous)
            {
                return CreateItem(
                    binding,
                    item,
                    resourceName,
                    runtimeId,
                    DiagramSyncPlanAction.Conflict,
                    "Docker에 같은 이름의 후보가 여러 개 있어 안전하게 대상을 결정할 수 없습니다.",
                    desiredFingerprint);
            }

            RuntimeSnapshot? actual = match.Resource;
            if (actual?.InspectionError is { } inspectionError &&
                ShouldInspectResource(binding, actual, sheetId, runtimeId, match.ReboundByName))
            {
                return CreateItem(
                    binding, item, resourceName, actual.Id,
                    DiagramSyncPlanAction.Unavailable, inspectionError,
                    desiredFingerprint);
            }

            string actualFingerprint = actual?.Fingerprint ?? string.Empty;

            if (binding.Ownership == DiagramResourceOwnership.ExternalReference)
            {
                if (actual == null)
                {
                    return CreateItem(
                        binding,
                        item,
                        resourceName,
                        runtimeId,
                        DiagramSyncPlanAction.Conflict,
                        "참조하는 외부 Docker 리소스를 찾지 못했습니다. 자동 생성하거나 삭제하지 않습니다.",
                        desiredFingerprint,
                        runtimeResourceMissing: true);
                }

                if (string.IsNullOrWhiteSpace(runtimeId))
                {
                    return CreateItem(
                        binding,
                        item,
                        resourceName,
                        actual.Id,
                        DiagramSyncPlanAction.Conflict,
                        "이름만 같은 외부 리소스가 있습니다. 자동 연결하지 않으므로 사용 방식을 선택하세요.",
                        desiredFingerprint,
                        actualFingerprint,
                        actual.VersionToken);
                }

                if (match.ReboundByName && !string.IsNullOrWhiteSpace(runtimeId))
                {
                    return CreateItem(
                        binding,
                        item,
                        resourceName,
                        actual.Id,
                        DiagramSyncPlanAction.Conflict,
                        "저장된 Docker ID와 현재 ID가 다릅니다. 이름만으로 자동 재연결하지 않습니다.",
                        desiredFingerprint,
                        actualFingerprint);
                }

                if (kind == RuntimeResourceKind.DockerContainer && item is NodeViewModel { ParentSheet: { } memberSheet } member &&
                    (binding.AppliedGroupMounts is { Count: > 0 } || DockerGroupConnections.GroupMounts(memberSheet, member).Any()))
                {
                    try
                    {
                        ContainerInspectResponse inspect = actual.ContainerInspection ??
                            throw new InvalidOperationException("기존 Docker 컨테이너의 마운트를 확인하지 못했습니다.");
                        var change = DockerGroupConnections.CompareExternalGroupMounts(memberSheet, member,
                            ContainerMountMapper.InspectMounts(inspect), binding.AppliedGroupMounts);
                        if (change.HasChanges)
                        {
                            if (DiagramSynchronizationOwnership.HasManagementLabels(inspect.Config?.Labels))
                                throw new InvalidOperationException("DockerDiagram 관리 컨테이너는 원래 시트에서 마운트를 변경해 주세요.");
                            if (inspect.Config == null || inspect.HostConfig == null || inspect.HostConfig.AutoRemove == true ||
                                inspect.HostConfig.VolumesFrom is { Count: > 0 })
                                throw new InvalidOperationException("이 컨테이너의 설정으로는 기존 마운트를 보존하며 교체할 수 없습니다.");

                            string details = string.Join("\n", change.Added.Select(mount => DescribeMount("추가", mount))
                                .Concat(change.Removed.Select(mount => DescribeMount("해제", mount)))
                                .OrderBy(description => description, StringComparer.Ordinal));
                            return CreateItem(binding, item, resourceName, actual.Id, DiagramSyncPlanAction.Update,
                                "기존 설정과 데이터를 보존하고 그룹 마운트를 변경하려면 컨테이너를 교체합니다.\n" + details,
                                Fingerprint(kind, desiredFingerprint, details), actualFingerprint, actual.VersionToken);
                        }
                    }
                    catch (Exception ex) when (ex is FormatException or InvalidOperationException or ArgumentException)
                    {
                        return CreateItem(binding, item, resourceName, actual.Id, DiagramSyncPlanAction.Conflict,
                            ex.Message, desiredFingerprint, actualFingerprint, actual.VersionToken);
                    }
                }

                return CreateItem(
                    binding,
                    item,
                    resourceName,
                    actual.Id,
                    DiagramSyncPlanAction.NoChange,
                    "외부 참조가 Docker에 존재합니다. DockerDiagram의 생성·삭제 대상이 아닙니다.",
                    desiredFingerprint,
                    actualFingerprint,
                    actual.VersionToken);
            }

            if (binding.Ownership != DiagramResourceOwnership.Managed)
            {
                return CreateItem(
                    binding,
                    item,
                    resourceName,
                    runtimeId,
                    DiagramSyncPlanAction.NoChange,
                    "로컬 전용 항목이므로 Docker 작업에서 제외됩니다.",
                    desiredFingerprint,
                    actualFingerprint);
            }

            if (actual != null &&
                !MatchesManagedOwnership(actual, sheetId, binding))
            {
                return CreateItem(
                    binding,
                    item,
                    resourceName,
                    actual.Id,
                    DiagramSyncPlanAction.Conflict,
                    "DockerDiagram 관리 라벨이 현재 시트·리소스와 일치하지 않습니다. 다른 리소스로 간주하여 수정하거나 삭제하지 않습니다.",
                    desiredFingerprint,
                    actualFingerprint,
                    actual.VersionToken);
            }

            if (actual != null && string.Equals(actual.Id, runtimeId, StringComparison.OrdinalIgnoreCase) &&
                MatchesLegacyContainerVersion(binding, actual.VersionToken))
            {
                return CreateItem(binding, item, resourceName, actual.Id, DiagramSyncPlanAction.Conflict,
                    "구버전 기록으로는 이전 네트워크 설정을 확인할 수 없습니다. 시트 설정에서 현재 네트워크 기준을 검토해 주세요.",
                    desiredFingerprint, actualFingerprint, actual.VersionToken,
                    legacyNetworkBaselineDetails: actual.ContainerNetworkDetails);
            }

            string? externalChangeSummary = binding.SyncState switch
            {
                DiagramResourceSyncState.UpdatePending =>
                    "마지막 확인 이후 로컬 설계와 Docker 설정이 모두 변경되었습니다. 자동 병합하거나 어느 쪽도 덮어쓰지 않습니다.",
                DiagramResourceSyncState.DeletePending =>
                    "삭제 예정 리소스가 Docker에서 별도로 변경되었습니다. 변경된 리소스를 자동 삭제하지 않습니다.",
                DiagramResourceSyncState.Synchronized =>
                    "Docker 설정이 마지막 반영·확인 기준에서 변경되었습니다. 로컬 다이어그램을 자동으로 덮어쓰지 않습니다.",
                _ => null
            };
            if (externalChangeSummary != null && actual != null &&
                HasRuntimeChangedOutsideDiagram(binding, actualFingerprint, actual.VersionToken))
            {
                return CreateItem(
                    binding,
                    item,
                    resourceName,
                    actual.Id,
                    DiagramSyncPlanAction.Conflict,
                    externalChangeSummary,
                    desiredFingerprint,
                    actualFingerprint,
                    actual.VersionToken);
            }

            if (binding.SyncState == DiagramResourceSyncState.DeletePending)
            {
                if (actual == null)
                {
                    return CreateItem(
                        binding,
                        item,
                        resourceName,
                        runtimeId,
                        DiagramSyncPlanAction.NoChange,
                        "Docker에 이미 존재하지 않아 삭제할 작업이 없습니다.",
                        desiredFingerprint,
                        runtimeResourceMissing: true);
                }

                if (match.ReboundByName || string.IsNullOrWhiteSpace(runtimeId))
                {
                    return CreateItem(
                        binding,
                        item,
                        resourceName,
                        actual.Id,
                        DiagramSyncPlanAction.Conflict,
                        "삭제 대상의 Docker ID를 확인할 수 없어 이름만으로 삭제하지 않습니다.",
                        desiredFingerprint,
                        actualFingerprint);
                }

                if ((kind is RuntimeResourceKind.SwarmSecret or RuntimeResourceKind.SwarmConfig) &&
                    dockerService is not ISwarmDataResourceMutationService)
                {
                    return CreateItem(
                        binding,
                        item,
                        resourceName,
                        runtimeId,
                        DiagramSyncPlanAction.Unsupported,
                        "현재 Swarm 연결은 Secret/Config 삭제 capability를 제공하지 않습니다.",
                        desiredFingerprint,
                        actualFingerprint);
                }

                if (kind == RuntimeResourceKind.DockerVolume &&
                    !DiagramSynchronizationOwnership.HasVolumeCreationTime(actual.VolumeVersion))
                {
                    return CreateItem(binding, item, resourceName, actual.Id, DiagramSyncPlanAction.Unavailable,
                        "볼륨의 생성 시각을 확인할 수 없어 삭제할 대상을 검증하지 못했습니다.",
                        desiredFingerprint, actualFingerprint);
                }

                return CreateItem(
                    binding,
                    item,
                    resourceName,
                    actual.Id,
                    DiagramSyncPlanAction.Delete,
                    "DockerDiagram이 관리하던 리소스를 Docker에서 삭제할 계획입니다.",
                    desiredFingerprint,
                    actualFingerprint,
                    kind == RuntimeResourceKind.DockerVolume ? actual.VolumeVersion : actual.VersionToken);
            }

            if (binding.SyncState == DiagramResourceSyncState.CreatePending &&
                (kind is RuntimeResourceKind.SwarmSecret or RuntimeResourceKind.SwarmConfig))
            {
                return CreateItem(
                    binding,
                    item,
                    resourceName,
                    runtimeId,
                    DiagramSyncPlanAction.Unsupported,
                    "Secret/Config 원문은 다이어그램 파일에 저장하지 않으므로 오프라인 설계만으로 생성할 수 없습니다.",
                    desiredFingerprint,
                    actualFingerprint);
            }

            if (binding.SyncState == DiagramResourceSyncState.UpdatePending &&
                (kind is RuntimeResourceKind.DockerVolume or
                    RuntimeResourceKind.SwarmVolume or
                    RuntimeResourceKind.DockerNetwork or
                    RuntimeResourceKind.SwarmOverlayNetwork or
                    RuntimeResourceKind.SwarmSecret or
                    RuntimeResourceKind.SwarmConfig))
            {
                return CreateItem(
                    binding,
                    item,
                    resourceName,
                    runtimeId,
                    DiagramSyncPlanAction.Unsupported,
                    "Docker가 이 리소스의 제자리 수정을 지원하지 않아 자동 삭제·재생성하지 않습니다.",
                    desiredFingerprint,
                    actualFingerprint);
            }

            if (binding.SyncState is DiagramResourceSyncState.Conflict or
                DiagramResourceSyncState.Failed or
                DiagramResourceSyncState.Applying)
            {
                string previousError = string.IsNullOrWhiteSpace(binding.LastError)
                    ? "이전 동기화 상태를 먼저 확인해야 합니다."
                    : binding.LastError;
                return CreateItem(
                    binding,
                    item,
                    resourceName,
                    actual?.Id ?? runtimeId,
                    DiagramSyncPlanAction.Conflict,
                    previousError,
                    desiredFingerprint,
                    actualFingerprint);
            }

            if (binding.SyncState == DiagramResourceSyncState.CreatePending)
            {
                if (actual != null)
                {
                    return CreateItem(
                        binding,
                        item,
                        resourceName,
                        actual.Id,
                        DiagramSyncPlanAction.Conflict,
                        "같은 이름의 Docker 리소스가 이미 있습니다. 덮어쓰거나 소유권을 가져오지 않습니다.",
                        desiredFingerprint,
                        actualFingerprint);
                }

                return CreateItem(
                    binding,
                    item,
                    resourceName,
                    string.Empty,
                    DiagramSyncPlanAction.Create,
                    "로컬 설계를 새 Docker 리소스로 생성할 계획입니다.",
                    desiredFingerprint);
            }

            if (binding.SyncState == DiagramResourceSyncState.UpdatePending)
            {
                if (actual == null)
                {
                    return CreateItem(
                        binding,
                        item,
                        resourceName,
                        runtimeId,
                        DiagramSyncPlanAction.Conflict,
                        "관리 중인 Docker 리소스가 사라졌습니다. 자동으로 다시 만들지 않습니다.",
                        desiredFingerprint,
                        runtimeResourceMissing: true);
                }

                if (match.ReboundByName && !string.IsNullOrWhiteSpace(runtimeId))
                {
                    return CreateItem(
                        binding,
                        item,
                        resourceName,
                        actual.Id,
                        DiagramSyncPlanAction.Conflict,
                        "관리 중인 리소스의 Docker ID가 변경되었습니다. 이름만으로 수정하지 않습니다.",
                        desiredFingerprint,
                        actualFingerprint);
                }

                if (catalog.HasDifferentResourceWithName(kind, resourceName, actual.Id))
                {
                    return CreateItem(
                        binding,
                        item,
                        resourceName,
                        actual.Id,
                        DiagramSyncPlanAction.Conflict,
                        "변경하려는 이름을 다른 Docker 리소스가 이미 사용하고 있어 안전하게 수정할 수 없습니다.",
                        desiredFingerprint,
                        actualFingerprint,
                        actual.VersionToken);
                }

                return CreateItem(
                    binding,
                    item,
                    resourceName,
                    actual.Id,
                    DiagramSyncPlanAction.Update,
                    updateSummary,
                    desiredFingerprint,
                    actualFingerprint,
                    actual.VersionToken);
            }

            if (actual == null)
            {
                return CreateItem(
                    binding,
                    item,
                    resourceName,
                    runtimeId,
                    DiagramSyncPlanAction.Conflict,
                    "동기화된 것으로 기록된 Docker 리소스를 찾지 못했습니다.",
                    desiredFingerprint,
                    runtimeResourceMissing: true);
            }

            if (match.ReboundByName && !string.IsNullOrWhiteSpace(runtimeId))
            {
                return CreateItem(
                    binding,
                    item,
                    resourceName,
                    actual.Id,
                    DiagramSyncPlanAction.Conflict,
                    "Docker ID가 변경되어 외부 변경 여부를 확인해야 합니다.",
                    desiredFingerprint,
                    actualFingerprint);
            }

            if (!string.IsNullOrWhiteSpace(desiredFingerprint) &&
                !string.Equals(desiredFingerprint, actualFingerprint, StringComparison.Ordinal))
            {
                return CreateItem(
                    binding,
                    item,
                    resourceName,
                    actual.Id,
                    DiagramSyncPlanAction.Conflict,
                    "Docker의 핵심 설정이 마지막 로컬 설계와 다릅니다. 자동 덮어쓰지 않습니다.",
                    desiredFingerprint,
                    actualFingerprint);
            }

            return CreateItem(
                binding,
                item,
                resourceName,
                actual.Id,
                DiagramSyncPlanAction.NoChange,
                "현재 확인 가능한 핵심 설정이 로컬 설계와 일치합니다.",
                desiredFingerprint,
                actualFingerprint,
                actual.VersionToken);
        }

        private static string DescribeMount(string action, ContainerMountSpec mount) =>
            $"{action} {mount.Source} → {mount.Target} ({mount.OptionSummary})";

        private static bool HasRuntimeChangedOutsideDiagram(
            DiagramResourceBinding binding,
            string actualFingerprint,
            string actualVersionToken)
        {
            bool fingerprintChanged = binding.HasEverApplied &&
                                      !string.IsNullOrWhiteSpace(binding.LastAppliedFingerprint) &&
                                      !string.IsNullOrWhiteSpace(actualFingerprint) &&
                                      !string.Equals(
                                          binding.LastAppliedFingerprint,
                                          actualFingerprint,
                                          StringComparison.Ordinal);
            bool versionChanged = !string.IsNullOrWhiteSpace(binding.LastObservedRuntimeVersionToken) &&
                                  !string.IsNullOrWhiteSpace(actualVersionToken) &&
                                  !string.Equals(
                                      binding.LastObservedRuntimeVersionToken,
                                      actualVersionToken,
                                      StringComparison.Ordinal);
            bool missingVersionBaseline = binding.HasEverApplied &&
                                          string.IsNullOrWhiteSpace(binding.LastObservedRuntimeVersionToken) &&
                                          !string.IsNullOrWhiteSpace(actualVersionToken);
            return fingerprintChanged || versionChanged || missingVersionBaseline;
        }

        private static string GetRuntimeId(DiagramResourceBinding binding, ConnectableItemViewModel? item) =>
            !string.IsNullOrWhiteSpace(binding.RuntimeResourceId)
                ? binding.RuntimeResourceId
                : item?.RuntimeResourceId ?? string.Empty;

        private static bool HasLegacyContainerVersion(DiagramResourceBinding binding) =>
            binding.ResourceKind == RuntimeResourceKind.DockerContainer &&
            binding.LastObservedRuntimeVersionToken?.Length == 64;

        private static bool MatchesLegacyContainerVersion(DiagramResourceBinding binding, string actualVersionToken) =>
            HasLegacyContainerVersion(binding) &&
            actualVersionToken.Length > 64 && actualVersionToken[64] == ':' &&
            actualVersionToken.StartsWith(binding.LastObservedRuntimeVersionToken, StringComparison.Ordinal);

        private static DiagramSyncPlanItem CreateItem(
            DiagramResourceBinding binding,
            ConnectableItemViewModel? item,
            string resourceName,
            string runtimeId,
            DiagramSyncPlanAction action,
            string summary,
            string desiredFingerprint,
            string actualFingerprint = "",
            string runtimeVersionToken = "",
            bool runtimeResourceMissing = false,
            string? legacyNetworkBaselineDetails = null) => new()
        {
            BindingId = binding.BindingId,
            LocalResourceId = binding.LocalResourceId,
            ResourceKind = binding.ResourceKind,
            ResourceName = resourceName,
            RuntimeResourceId = runtimeId,
            Ownership = binding.Ownership,
            CurrentState = binding.SyncState,
            Action = action,
            Summary = summary,
            DesiredFingerprint = desiredFingerprint,
            ActualFingerprint = actualFingerprint,
            RuntimeVersionToken = runtimeVersionToken,
            RuntimeResourceMissing = runtimeResourceMissing,
            LegacyNetworkBaselineDetails = legacyNetworkBaselineDetails
        };

        private static DiagramSyncPlan CreateUnavailablePlan(
            SheetViewModel sheet,
            long desiredRevision,
            long appliedRevision,
            string message)
        {
            List<DiagramSyncPlanItem> items = sheet.ResourceBindings.Select(binding =>
                CreateItem(
                    binding,
                    null,
                    binding.RuntimeResourceName,
                    binding.RuntimeResourceId,
                    DiagramSyncPlanAction.Unavailable,
                    message,
                    binding.LastAppliedFingerprint)).ToList();
            return CreatePlan(sheet, desiredRevision, appliedRevision, false, message, items);
        }

        private static DiagramSyncPlan CreatePlan(
            SheetViewModel sheet,
            long desiredRevision,
            long appliedRevision,
            bool connectionAvailable,
            string message,
            IReadOnlyList<DiagramSyncPlanItem> items,
            long? plannedDesiredRevision = null) => new()
        {
            PlanId = Guid.NewGuid().ToString("N"),
            SheetId = sheet.SheetId,
            SheetTitle = sheet.Title,
            DesiredRevision = plannedDesiredRevision ?? desiredRevision,
            AppliedRevision = appliedRevision,
            IsStale = sheet.DesiredRevision != desiredRevision || sheet.AppliedRevision != appliedRevision,
            GeneratedAtUtc = DateTime.UtcNow,
            IsConnectionAvailable = connectionAvailable,
            ConnectionMessage = sheet.DesiredRevision != desiredRevision || sheet.AppliedRevision != appliedRevision
                ? "비교 중 시트가 변경되어 이 계획은 오래된 상태입니다. 계획 창을 닫고 다시 비교하세요."
                : message,
            Items = items
        };

        private static async Task<RuntimeCatalog> LoadRuntimeCatalogAsync(
            IDockerService dockerService,
            HashSet<RuntimeResourceKind> requestedKinds,
            CancellationToken cancellationToken)
        {
            var tasks = new List<Task<CatalogSegment>>();
            if (requestedKinds.Contains(RuntimeResourceKind.DockerContainer))
            {
                tasks.Add(LoadSegmentAsync(
                    [RuntimeResourceKind.DockerContainer],
                    async () => (await dockerService.GetContainersAsync(cancellationToken))
                        .Select(container => Snapshot(
                            RuntimeResourceKind.DockerContainer,
                            container.Id,
                            container.Name,
                            container.Labels,
                            container.Name,
                            ContainerReplacementRecovery.GetDesignImage(container.Image, container.Labels)))
                        .ToList()));
            }

            RuntimeResourceKind[] volumeKinds = [RuntimeResourceKind.DockerVolume];
            RuntimeResourceKind[] requestedVolumeKinds = volumeKinds
                .Where(requestedKinds.Contains)
                .ToArray();
            if (requestedVolumeKinds.Length > 0)
            {
                tasks.Add(LoadSegmentAsync(
                    requestedVolumeKinds,
                    async () =>
                    {
                        List<DockerVolume> volumes = await dockerService.GetVolumesAsync(cancellationToken);
                        return requestedVolumeKinds.SelectMany(kind => volumes.Select(volume => Snapshot(
                            kind,
                            volume.Id,
                            volume.Name,
                            volume.Labels,
                            volume.Name,
                            volume.Driver) with { VolumeVersion = volume.RuntimeVersion })).ToList();
                    }));
            }

            RuntimeResourceKind[] networkKinds =
                [RuntimeResourceKind.DockerNetwork, RuntimeResourceKind.SwarmOverlayNetwork];
            RuntimeResourceKind[] requestedNetworkKinds = networkKinds
                .Where(requestedKinds.Contains)
                .ToArray();
            if (requestedNetworkKinds.Length > 0)
            {
                tasks.Add(LoadSegmentAsync(
                    requestedNetworkKinds,
                    async () =>
                    {
                        List<DockerNetworkGroup> networks = await dockerService.GetNetworksAsync(cancellationToken);
                        return requestedNetworkKinds.SelectMany(kind => networks.Select(network => Snapshot(
                            kind,
                            network.Id,
                            network.Name,
                            network.Labels,
                            network.Name,
                            network.Driver))).ToList();
                    }));
            }

            if (requestedKinds.Contains(RuntimeResourceKind.SwarmService))
            {
                tasks.Add(LoadSegmentAsync(
                    [RuntimeResourceKind.SwarmService],
                    async () =>
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        List<DockerContainer> services = await dockerService.GetSwarmServicesAsync();
                        cancellationToken.ThrowIfCancellationRequested();
                        return services.Select(service => Snapshot(
                            RuntimeResourceKind.SwarmService,
                            service.Id,
                            service.Name,
                            service.Labels,
                            service.Name,
                            service.Image,
                            service.SwarmMode,
                            service.SwarmMode.Equals("global", StringComparison.OrdinalIgnoreCase)
                                ? 0UL
                                : service.SwarmDesiredReplicas)).ToList();
                    }));
            }

            RuntimeResourceKind[] dataKinds =
                [RuntimeResourceKind.SwarmSecret, RuntimeResourceKind.SwarmConfig];
            foreach (RuntimeResourceKind kind in dataKinds.Where(requestedKinds.Contains))
            {
                if (dockerService is not ISwarmDataResourceQueryService queryService)
                {
                    tasks.Add(Task.FromResult(CatalogSegment.Unsupported(kind)));
                    continue;
                }

                SwarmDataResourceKind dataKind = kind == RuntimeResourceKind.SwarmSecret
                    ? SwarmDataResourceKind.Secret
                    : SwarmDataResourceKind.Config;
                tasks.Add(LoadSegmentAsync(
                    [kind],
                    async () => (await queryService.GetSwarmDataResourcesAsync(dataKind, cancellationToken))
                        .Select(resource => Snapshot(
                            kind,
                            resource.Id,
                            resource.Name,
                            resource.Labels,
                            resource.Name))
                        .ToList()));
            }

            return new RuntimeCatalog(await Task.WhenAll(tasks));
        }

        private static bool MatchesManagedOwnership(
            RuntimeSnapshot resource, string sheetId, DiagramResourceBinding binding) =>
            (string.Equals(resource.ManagedSheetId, sheetId, StringComparison.Ordinal) &&
             string.Equals(resource.ManagedBindingId, binding.BindingId, StringComparison.Ordinal)) ||
            DiagramSynchronizationOwnership.IsExplicitlyClaimed(binding, resource.Id);

        private static async Task InspectCurrentPlanResourcesAsync(
            IDockerService dockerService,
            RuntimeCatalog catalog,
            string sheetId,
            IReadOnlyList<DiagramResourceBinding> bindings,
            IReadOnlyDictionary<string, ConnectableItemViewModel> currentItems,
            CancellationToken cancellationToken)
        {
            var targets = new Dictionary<RuntimeSnapshot, bool>(ReferenceEqualityComparer.Instance);
            foreach (DiagramResourceBinding binding in bindings)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (binding.ResourceKind is not (RuntimeResourceKind.DockerContainer or RuntimeResourceKind.SwarmService))
                    continue;

                ConnectableItemViewModel? item = currentItems.GetValueOrDefault(binding.BindingId);
                string runtimeId = GetRuntimeId(binding, item);
                RuntimeMatch match = catalog.Match(
                    binding.ResourceKind, runtimeId, GetResourceName(item, binding), sheetId, binding.BindingId);
                if (match.Resource is not { } resource || string.IsNullOrWhiteSpace(resource.Id) ||
                    !ShouldInspectResource(binding, resource, sheetId, runtimeId, match.ReboundByName))
                    continue;

                bool includeNetworkDetails = HasLegacyContainerVersion(binding) &&
                    string.Equals(resource.Id, runtimeId, StringComparison.OrdinalIgnoreCase);
                targets[resource] = targets.GetValueOrDefault(resource) || includeNetworkDetails;
            }

            var options = new ParallelOptions
            {
                MaxDegreeOfParallelism = ConcurrentInspectLimit,
                CancellationToken = cancellationToken
            };
            await Parallel.ForEachAsync(targets, options, async (target, token) =>
            {
                RuntimeSnapshot resource = target.Key;
                try
                {
                    if (resource.Kind == RuntimeResourceKind.DockerContainer)
                    {
                        ContainerInspectResponse inspect = await dockerService.InspectContainerAsync(resource.Id, token);
                        resource.VersionToken = CreateContainerRuntimeVersion(inspect);
                        resource.ContainerInspection = inspect;
                        if (target.Value)
                            resource.ContainerNetworkDetails = DescribeContainerNetworks(inspect);
                    }
                    else
                    {
                        object raw = dockerService is DockerApiService api
                            ? await api.InspectSwarmServiceRawAsync(resource.Id, token)
                            : await dockerService.InspectSwarmServiceRawAsync(resource.Id);
                        token.ThrowIfCancellationRequested();
                        resource.VersionToken = SwarmServiceSpecReader.Read(raw).Version
                            .ToString(System.Globalization.CultureInfo.InvariantCulture);
                    }
                }
                catch (Exception ex) when (!token.IsCancellationRequested)
                {
                    resource.InspectionError = $"Docker 상세 조회 실패: {ex.GetBaseException().Message}";
                }
            });
        }

        private static bool ShouldInspectResource(
            DiagramResourceBinding binding,
            RuntimeSnapshot resource,
            string sheetId,
            string runtimeId,
            bool reboundByName) => binding.Ownership switch
            {
                DiagramResourceOwnership.Managed => MatchesManagedOwnership(resource, sheetId, binding),
                DiagramResourceOwnership.ExternalReference => !string.IsNullOrWhiteSpace(runtimeId) && !reboundByName,
                _ => false
            };

        private static async Task<CatalogSegment> LoadSegmentAsync(
            IReadOnlyList<RuntimeResourceKind> kinds,
            Func<Task<IReadOnlyList<RuntimeSnapshot>>> load)
        {
            try
            {
                return CatalogSegment.Success(kinds, await load());
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                return CatalogSegment.Failure(
                    kinds,
                    $"Docker 조회 실패: {ex.GetBaseException().Message}");
            }
        }

        private static RuntimeSnapshot Snapshot(
            RuntimeResourceKind kind,
            string id,
            string name,
            IReadOnlyDictionary<string, string>? labels,
            params object?[] fingerprintParts) => new(
                kind,
                id ?? string.Empty,
                name ?? string.Empty,
                Fingerprint(kind, fingerprintParts),
                GetLabel(labels, "com.dockerdiagram.sheet"),
                GetLabel(labels, "com.dockerdiagram.binding"));

        private static string GetLabel(
            IReadOnlyDictionary<string, string>? labels,
            string key)
        {
            if (labels == null)
                return string.Empty;
            if (labels.TryGetValue(key, out string? value))
                return value ?? string.Empty;

            foreach ((string candidateKey, string candidateValue) in labels)
            {
                if (string.Equals(candidateKey, key, StringComparison.OrdinalIgnoreCase))
                    return candidateValue ?? string.Empty;
            }

            return string.Empty;
        }

        private static string CreateDesiredFingerprint(
            ConnectableItemViewModel? item,
            DiagramResourceBinding binding,
            string resourceName)
        {
            if (item == null)
                return binding.LastAppliedFingerprint;

            return item switch
            {
                NodeViewModel node when binding.ResourceKind == RuntimeResourceKind.DockerContainer =>
                    CreateContainerFingerprint(node.Name, node.ImageName),
                NodeViewModel node when binding.ResourceKind == RuntimeResourceKind.DockerVolume =>
                    Fingerprint(binding.ResourceKind, node.EffectiveVolumeName, node.Driver),
                NodeViewModel node when binding.ResourceKind == RuntimeResourceKind.SwarmService =>
                    Fingerprint(
                        binding.ResourceKind,
                        node.Name,
                        node.ImageName,
                        node.SwarmMode,
                        node.SwarmMode.Equals("global", StringComparison.OrdinalIgnoreCase)
                            ? 0UL
                            : node.TargetSwarmReplicas),
                NodeViewModel node when binding.ResourceKind is RuntimeResourceKind.SwarmSecret or RuntimeResourceKind.SwarmConfig =>
                    Fingerprint(binding.ResourceKind, node.Name),
                GroupViewModel group when binding.ResourceKind is RuntimeResourceKind.DockerNetwork or RuntimeResourceKind.SwarmOverlayNetwork =>
                    Fingerprint(binding.ResourceKind, group.DockerNetworkName, group.Driver),
                _ => Fingerprint(binding.ResourceKind, resourceName)
            };
        }

        internal static string CreateContainerFingerprint(string? name, string? image) =>
            Fingerprint(RuntimeResourceKind.DockerContainer, name, image);

        internal static string CreateContainerRuntimeVersion(ContainerInspectResponse inspect)
        {
            var builder = new StringBuilder();
            AppendFingerprintPart(builder, inspect.Name?.TrimStart('/'));
            AppendFingerprintPart(builder, inspect.Config?.Image);
            AppendFingerprintPart(builder, inspect.Config?.Tty);
            AppendFingerprintPart(builder, string.Join("\u001f", inspect.Config?.Cmd ?? []));
            foreach (string environment in (inspect.Config?.Env ?? [])
                         .OrderBy(value => value, StringComparer.Ordinal))
            {
                AppendFingerprintPart(builder, environment);
            }

            AppendFingerprintPart(builder, inspect.HostConfig?.RestartPolicy?.Name);
            AppendFingerprintPart(builder, inspect.HostConfig?.Memory);
            AppendFingerprintPart(builder, inspect.HostConfig?.NanoCPUs);
            AppendFingerprintPart(builder, inspect.HostConfig?.NetworkMode);
            foreach (KeyValuePair<string, IList<PortBinding>> portEntry in
                     (inspect.HostConfig?.PortBindings ?? new Dictionary<string, IList<PortBinding>>())
                     .OrderBy(pair => pair.Key, StringComparer.Ordinal))
            {
                foreach (PortBinding binding in portEntry.Value.OrderBy(
                             value => $"{value.HostIP}:{value.HostPort}",
                             StringComparer.Ordinal))
                {
                    AppendFingerprintPart(
                        builder,
                        $"{portEntry.Key}:{binding.HostIP}:{binding.HostPort}");
                }
            }
            foreach (MountPoint mount in (inspect.Mounts ?? [])
                         .OrderBy(value => value.Destination, StringComparer.Ordinal)
                         .ThenBy(value => value.Source, StringComparer.Ordinal))
            {
                AppendFingerprintPart(
                    builder,
                    $"{mount.Type}:{mount.Source}:{mount.Destination}:{mount.RW}:{mount.Propagation}");
            }
            // The first hash retains the old comparison so existing diagrams can establish a new baseline.
            var networks = (inspect.NetworkSettings?.Networks ?? new Dictionary<string, EndpointSettings>())
                .OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase).ToArray();
            foreach (var network in networks)
            {
                AppendFingerprintPart(builder, network.Key);
            }
            string legacyHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString())));

            builder.Clear();
            foreach (var (name, endpoint) in networks.OrderBy(pair => pair.Key, StringComparer.Ordinal))
            {
                AppendFingerprintPart(builder, name);
                AppendFingerprintPart(builder, endpoint.NetworkID);
                // IPAMConfig holds requested addresses. Auto-assigned addresses can change on restart.
                AppendFingerprintPart(builder, endpoint.IPAMConfig?.IPv4Address);
                AppendFingerprintPart(builder, endpoint.IPAMConfig?.IPv6Address);
                AppendVersionValues(builder, endpoint.IPAMConfig?.LinkLocalIPs);
                AppendVersionValues(builder, endpoint.Aliases);
            }
            string endpointHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString())));
            return $"{legacyHash}:{endpointHash}";
        }

        private static void AppendVersionValues(StringBuilder builder, IEnumerable<string>? values)
        {
            string[] ordered = (values ?? []).OrderBy(value => value, StringComparer.Ordinal).ToArray();
            AppendFingerprintPart(builder, ordered.Length);
            foreach (string value in ordered)
                AppendFingerprintPart(builder, value);
        }

        private static string DescribeContainerNetworks(ContainerInspectResponse inspect)
        {
            var networks = inspect.NetworkSettings?.Networks;
            if (networks == null || networks.Count == 0) return "연결된 네트워크 없음";

            return string.Join("\n", networks.OrderBy(pair => pair.Key, StringComparer.Ordinal)
                .Select(pair => $"{pair.Key} ({pair.Value.NetworkID}) · " +
                    $"고정 IPv4 {Value(pair.Value.IPAMConfig?.IPv4Address)}, IPv6 {Value(pair.Value.IPAMConfig?.IPv6Address)} · " +
                    $"링크 로컬 주소 {Values(pair.Value.IPAMConfig?.LinkLocalIPs)} · 별칭 {Values(pair.Value.Aliases)}"));

            static string Value(string? value) => string.IsNullOrWhiteSpace(value) ? "없음" : value;
            static string Values(IEnumerable<string>? values) => Value(string.Join(", ", values ?? []));
        }

        private static void AppendFingerprintPart(StringBuilder builder, object? value)
        {
            string text = value?.ToString() ?? string.Empty;
            builder.Append(text.Length).Append(':').Append(text).Append('|');
        }

        private static string GetResourceName(
            ConnectableItemViewModel? item,
            DiagramResourceBinding binding) => item switch
        {
            NodeViewModel node when binding.ResourceKind is RuntimeResourceKind.DockerVolume or RuntimeResourceKind.SwarmVolume =>
                node.EffectiveVolumeName,
            GroupViewModel group when binding.ResourceKind is RuntimeResourceKind.DockerNetwork or RuntimeResourceKind.SwarmOverlayNetwork =>
                group.DockerNetworkName,
            _ => item?.Name ?? binding.RuntimeResourceName
        };

        private static string Fingerprint(RuntimeResourceKind kind, params object?[] values)
        {
            var builder = new StringBuilder(kind.ToString());
            foreach (object? value in values)
            {
                string normalized = (value?.ToString() ?? string.Empty).Trim().ToLowerInvariant();
                builder.Append('|').Append(normalized.Length).Append(':').Append(normalized);
            }

            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString())));
        }

        private static int ActionOrder(DiagramSyncPlanAction action) => action switch
        {
            DiagramSyncPlanAction.Conflict or DiagramSyncPlanAction.Unavailable or DiagramSyncPlanAction.Unsupported => 0,
            DiagramSyncPlanAction.Create => 1,
            DiagramSyncPlanAction.Update => 2,
            DiagramSyncPlanAction.Delete => 3,
            _ => 4
        };

        private sealed record RuntimeSnapshot(
            RuntimeResourceKind Kind,
            string Id,
            string Name,
            string Fingerprint,
            string ManagedSheetId,
            string ManagedBindingId)
        {
            public string VersionToken { get; set; } = string.Empty;
            public string VolumeVersion { get; init; } = string.Empty;
            public string? ContainerNetworkDetails { get; set; }
            public string? InspectionError { get; set; }
            public ContainerInspectResponse? ContainerInspection { get; set; }
        }

        private sealed record RuntimeMatch(
            RuntimeSnapshot? Resource,
            bool ReboundByName,
            bool IsAmbiguous);

        private sealed class RuntimeCatalog
        {
            private readonly Dictionary<RuntimeResourceKind, ResourceIndex> _resources;
            public Dictionary<RuntimeResourceKind, string> Errors { get; } = [];
            public HashSet<RuntimeResourceKind> UnsupportedKinds { get; } = [];

            public RuntimeCatalog(IReadOnlyList<CatalogSegment> segments)
            {
                foreach (CatalogSegment segment in segments)
                {
                    UnsupportedKinds.UnionWith(segment.UnsupportedKinds);
                    foreach ((RuntimeResourceKind kind, string error) in segment.Errors)
                        Errors[kind] = error;
                }

                _resources = segments.SelectMany(segment => segment.Resources)
                    .GroupBy(resource => resource.Kind)
                    .ToDictionary(group => group.Key, group => new ResourceIndex(group, IdentityComparer(group.Key)));
            }

            public RuntimeMatch Match(
                RuntimeResourceKind kind,
                string id,
                string name,
                string sheetId,
                string bindingId)
            {
                if (!_resources.TryGetValue(kind, out ResourceIndex? resources))
                    return new RuntimeMatch(null, false, false);

                // 관리 라벨은 컨테이너 재생성으로 Docker ID가 바뀐 경우에도 우선합니다.
                IEnumerable<RuntimeSnapshot> managed = resources.ByLabel[(sheetId, bindingId)];
                int managedCount = managed.Count();
                if (managedCount > 1) return new RuntimeMatch(null, false, true);
                if (managedCount == 1) return new RuntimeMatch(managed.First(), false, false);

                bool hasId = !string.IsNullOrWhiteSpace(id);
                if (hasId && resources.ById[id].FirstOrDefault() is { } idMatch)
                    return new RuntimeMatch(idMatch, false, false);

                IEnumerable<RuntimeSnapshot> names = resources.ByName[name];
                return names.Count() switch
                {
                    0 => new RuntimeMatch(null, false, false),
                    1 => new RuntimeMatch(names.First(), hasId, false),
                    _ => new RuntimeMatch(null, false, true)
                };
            }

            public bool HasDifferentResourceWithName(
                RuntimeResourceKind kind,
                string name,
                string currentResourceId) =>
                _resources.TryGetValue(kind, out ResourceIndex? resources) &&
                resources.ByName[name].Any(resource => !IdentityComparer(kind).Equals(resource.Id, currentResourceId));

            private static StringComparer IdentityComparer(RuntimeResourceKind kind) =>
                kind == RuntimeResourceKind.DockerVolume ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

            private sealed class ResourceIndex(IEnumerable<RuntimeSnapshot> resources, StringComparer comparer)
            {
                public ILookup<(string SheetId, string BindingId), RuntimeSnapshot> ByLabel { get; } =
                    resources.ToLookup(resource => (resource.ManagedSheetId, resource.ManagedBindingId));

                public ILookup<string, RuntimeSnapshot> ById { get; } =
                    resources.ToLookup(resource => resource.Id, comparer);

                public ILookup<string, RuntimeSnapshot> ByName { get; } =
                    resources.ToLookup(resource => resource.Name, comparer);
            }
        }

        private sealed class CatalogSegment
        {
            public IReadOnlyList<RuntimeSnapshot> Resources { get; init; } = [];
            public Dictionary<RuntimeResourceKind, string> Errors { get; init; } = [];
            public HashSet<RuntimeResourceKind> UnsupportedKinds { get; init; } = [];

            public static CatalogSegment Success(
                IReadOnlyList<RuntimeResourceKind> kinds,
                IReadOnlyList<RuntimeSnapshot> resources) => new()
            {
                Resources = resources
            };

            public static CatalogSegment Failure(
                IReadOnlyList<RuntimeResourceKind> kinds,
                string error) => new()
            {
                Errors = kinds.ToDictionary(kind => kind, _ => error)
            };

            public static CatalogSegment Unsupported(RuntimeResourceKind kind) => new()
            {
                UnsupportedKinds = [kind]
            };
        }
    }
}
