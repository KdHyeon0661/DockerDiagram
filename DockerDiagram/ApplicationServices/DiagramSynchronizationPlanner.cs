using Docker.DotNet.Models;
using System.Security.Cryptography;
using System.Text;
using DockerDiagram.Contracts;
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
        [System.Diagnostics.CodeAnalysis.SuppressMessage(
            "Performance",
            "CA1822:Mark members as static",
            Justification = "Planner instances are injected into the executor and UI as a synchronization service boundary.")]
        public async Task<DiagramSyncPlan> BuildPlanAsync(
            SheetViewModel sheet,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(sheet);
            long sourceDesiredRevision = sheet.DesiredRevision;
            long sourceAppliedRevision = sheet.AppliedRevision;

            if (!sheet.IsSyncEnabled)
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

            List<DiagramResourceBinding> bindings = sheet.ResourceBindings
                .Where(binding => binding.ResourceKind != RuntimeResourceKind.SwarmVolume)
                .OrderBy(binding => binding.ResourceKind)
                .ThenBy(binding => binding.RuntimeResourceName, StringComparer.OrdinalIgnoreCase)
                .ToList();
            var currentItems = sheet.Nodes.Cast<ConnectableItemViewModel>()
                .Concat(sheet.Groups)
                .GroupBy(item => item.SyncBindingId, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);

            RuntimeCatalog catalog = await LoadRuntimeCatalogAsync(
                sheet.DockerService,
                bindings.Select(binding => binding.ResourceKind).ToHashSet(),
                bindings
                    .Where(binding => binding.ResourceKind == RuntimeResourceKind.DockerContainer &&
                                      !string.IsNullOrWhiteSpace(binding.RuntimeResourceId))
                    .Select(binding => binding.RuntimeResourceId)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase),
                bindings
                    .Where(binding => binding.ResourceKind == RuntimeResourceKind.SwarmService &&
                                      !string.IsNullOrWhiteSpace(binding.RuntimeResourceId))
                    .Select(binding => binding.RuntimeResourceId)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase),
                cancellationToken);

            var planItems = new List<DiagramSyncPlanItem>(bindings.Count);
            foreach (DiagramResourceBinding binding in bindings)
            {
                cancellationToken.ThrowIfCancellationRequested();
                currentItems.TryGetValue(binding.BindingId, out ConnectableItemViewModel? item);
                planItems.Add(BuildPlanItem(
                    binding,
                    item,
                    catalog,
                    sheet.DockerService,
                    sheet.SheetId));
            }

            planItems = planItems
                .OrderBy(item => ActionOrder(item.Action))
                .ThenBy(item => item.ResourceKindText, StringComparer.CurrentCulture)
                .ThenBy(item => item.ResourceName, StringComparer.CurrentCultureIgnoreCase)
                .ToList();

            string message = catalog.Errors.Count == 0
                ? "Docker 상태를 읽어 동기화 계획을 만들었습니다. 아직 어떤 리소스도 변경하지 않았습니다."
                : "일부 Docker 리소스를 조회하지 못했습니다. 해당 항목은 계획에서 확인이 필요한 상태로 표시됩니다.";
            return CreatePlan(
                sheet,
                sourceDesiredRevision,
                sourceAppliedRevision,
                true,
                message,
                planItems);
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
            string runtimeId = !string.IsNullOrWhiteSpace(binding.RuntimeResourceId)
                ? binding.RuntimeResourceId
                : item?.RuntimeResourceId ?? string.Empty;
            string desiredFingerprint = CreateDesiredFingerprint(item, binding, resourceName);
            string updateSummary = kind == RuntimeResourceKind.DockerContainer
                ? "writable layer를 snapshot 이미지로 보존한 뒤 로컬 설계 설정으로 컨테이너를 안전하게 교체할 계획입니다."
                : "현재 Docker 리소스에 로컬 설계 변경을 반영할 계획입니다.";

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
                (!string.Equals(actual.ManagedSheetId, sheetId, StringComparison.Ordinal) ||
                 !string.Equals(actual.ManagedBindingId, binding.BindingId, StringComparison.Ordinal)) &&
                !DiagramSynchronizationOwnership.IsExplicitlyClaimed(binding, actual.Id))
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

            bool runtimeChangedOutsideDiagram = actual != null &&
                                                HasRuntimeChangedOutsideDiagram(
                                                    binding,
                                                    actualFingerprint,
                                                    actual.VersionToken);
            if (runtimeChangedOutsideDiagram &&
                binding.SyncState == DiagramResourceSyncState.UpdatePending)
            {
                return CreateItem(
                    binding,
                    item,
                    resourceName,
                    actual!.Id,
                    DiagramSyncPlanAction.Conflict,
                    "마지막 확인 이후 로컬 설계와 Docker 설정이 모두 변경되었습니다. 자동 병합하거나 어느 쪽도 덮어쓰지 않습니다.",
                    desiredFingerprint,
                    actualFingerprint,
                    actual.VersionToken);
            }

            if (runtimeChangedOutsideDiagram &&
                binding.SyncState == DiagramResourceSyncState.DeletePending)
            {
                return CreateItem(
                    binding,
                    item,
                    resourceName,
                    actual!.Id,
                    DiagramSyncPlanAction.Conflict,
                    "삭제 예정 리소스가 Docker에서 별도로 변경되었습니다. 변경된 리소스를 자동 삭제하지 않습니다.",
                    desiredFingerprint,
                    actualFingerprint,
                    actual.VersionToken);
            }

            if (runtimeChangedOutsideDiagram &&
                binding.SyncState == DiagramResourceSyncState.Synchronized)
            {
                return CreateItem(
                    binding,
                    item,
                    resourceName,
                    actual!.Id,
                    DiagramSyncPlanAction.Conflict,
                    "Docker 설정이 마지막 반영·확인 기준에서 변경되었습니다. 로컬 다이어그램을 자동으로 덮어쓰지 않습니다.",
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

                return CreateItem(
                    binding,
                    item,
                    resourceName,
                    actual.Id,
                    DiagramSyncPlanAction.Delete,
                    "DockerDiagram이 관리하던 리소스를 Docker에서 삭제할 계획입니다.",
                    desiredFingerprint,
                    actualFingerprint,
                    actual.VersionToken);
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
            bool runtimeResourceMissing = false) => new()
        {
            BindingId = binding.BindingId,
            LocalResourceId = binding.LocalResourceId,
            ResourceKind = binding.ResourceKind,
            ResourceName = resourceName,
            RuntimeResourceId = runtimeId,
            Ownership = binding.Ownership,
            CurrentState = item?.ResourceSyncState ?? binding.SyncState,
            Action = action,
            Summary = summary,
            DesiredFingerprint = desiredFingerprint,
            ActualFingerprint = actualFingerprint,
            RuntimeVersionToken = runtimeVersionToken,
            RuntimeResourceMissing = runtimeResourceMissing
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
            IReadOnlyList<DiagramSyncPlanItem> items) => new()
        {
            PlanId = Guid.NewGuid().ToString("N"),
            SheetId = sheet.SheetId,
            SheetTitle = sheet.Title,
            DesiredRevision = desiredRevision,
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
            HashSet<string> requestedDockerContainerIds,
            HashSet<string> requestedSwarmServiceIds,
            CancellationToken cancellationToken)
        {
            var tasks = new List<Task<CatalogSegment>>();
            if (requestedKinds.Contains(RuntimeResourceKind.DockerContainer))
            {
                tasks.Add(LoadSegmentAsync(
                    [RuntimeResourceKind.DockerContainer],
                    async () =>
                    {
                        List<DockerContainer> containers = await dockerService.GetContainersAsync(cancellationToken);
                        var snapshots = new List<RuntimeSnapshot>(containers.Count);
                        foreach (DockerContainer container in containers)
                        {
                            string versionToken = string.Empty;
                            if (requestedDockerContainerIds.Contains(container.Id) ||
                                (!string.IsNullOrWhiteSpace(GetLabel(
                                     container.Labels,
                                     "com.dockerdiagram.sheet")) &&
                                 !string.IsNullOrWhiteSpace(GetLabel(
                                     container.Labels,
                                     "com.dockerdiagram.binding"))))
                            {
                                ContainerInspectResponse inspect = await dockerService.InspectContainerAsync(
                                    container.Id,
                                    cancellationToken);
                                versionToken = CreateContainerRuntimeVersion(inspect);
                            }
                            snapshots.Add(SnapshotWithVersion(
                                RuntimeResourceKind.DockerContainer,
                                container.Id,
                                container.Name,
                                versionToken,
                                container.Labels,
                                container.Name,
                                container.Image));
                        }
                        return snapshots;
                    }));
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
                            volume.Driver))).ToList();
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
                        var snapshots = new List<RuntimeSnapshot>(services.Count);
                        foreach (DockerContainer service in services)
                        {
                            string versionToken = string.Empty;
                            if (requestedSwarmServiceIds.Contains(service.Id) ||
                                (!string.IsNullOrWhiteSpace(GetLabel(
                                     service.Labels,
                                     "com.dockerdiagram.sheet")) &&
                                 !string.IsNullOrWhiteSpace(GetLabel(
                                     service.Labels,
                                     "com.dockerdiagram.binding"))))
                            {
                                cancellationToken.ThrowIfCancellationRequested();
                                object raw = await dockerService.InspectSwarmServiceRawAsync(service.Id);
                                cancellationToken.ThrowIfCancellationRequested();
                                versionToken = SwarmServiceSpecReader.Read(raw).Version
                                    .ToString(System.Globalization.CultureInfo.InvariantCulture);
                            }

                            snapshots.Add(SnapshotWithVersion(
                                RuntimeResourceKind.SwarmService,
                                service.Id,
                                service.Name,
                                versionToken,
                                service.Labels,
                                service.Name,
                                service.Image,
                                service.SwarmMode,
                                service.SwarmMode.Equals("global", StringComparison.OrdinalIgnoreCase)
                                    ? 0UL
                                    : service.SwarmDesiredReplicas));
                        }
                        return snapshots;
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

            var catalog = new RuntimeCatalog();
            CatalogSegment[] segments = await Task.WhenAll(tasks);
            foreach (CatalogSegment segment in segments)
                catalog.Merge(segment);
            return catalog;
        }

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
                string.Empty,
                GetLabel(labels, "com.dockerdiagram.sheet"),
                GetLabel(labels, "com.dockerdiagram.binding"));

        private static RuntimeSnapshot SnapshotWithVersion(
            RuntimeResourceKind kind,
            string id,
            string name,
            string versionToken,
            IReadOnlyDictionary<string, string>? labels,
            params object?[] fingerprintParts) => new(
                kind,
                id ?? string.Empty,
                name ?? string.Empty,
                Fingerprint(kind, fingerprintParts),
                versionToken ?? string.Empty,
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
                    Fingerprint(binding.ResourceKind, node.Name, node.ImageName),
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
            foreach (string networkName in (inspect.NetworkSettings?.Networks?.Keys ?? [])
                         .OrderBy(value => value, StringComparer.OrdinalIgnoreCase))
            {
                AppendFingerprintPart(builder, networkName);
            }

            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString())));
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
            string VersionToken,
            string ManagedSheetId,
            string ManagedBindingId);

        private sealed record RuntimeMatch(
            RuntimeSnapshot? Resource,
            bool ReboundByName,
            bool IsAmbiguous);

        private sealed class RuntimeCatalog
        {
            private readonly Dictionary<RuntimeResourceKind, List<RuntimeSnapshot>> _resources = [];
            public Dictionary<RuntimeResourceKind, string> Errors { get; } = [];
            public HashSet<RuntimeResourceKind> UnsupportedKinds { get; } = [];

            public void Merge(CatalogSegment segment)
            {
                foreach (RuntimeResourceKind unsupported in segment.UnsupportedKinds)
                    UnsupportedKinds.Add(unsupported);
                foreach ((RuntimeResourceKind kind, string error) in segment.Errors)
                    Errors[kind] = error;
                foreach (RuntimeSnapshot resource in segment.Resources)
                {
                    if (!_resources.TryGetValue(resource.Kind, out List<RuntimeSnapshot>? values))
                    {
                        values = [];
                        _resources[resource.Kind] = values;
                    }
                    values.Add(resource);
                }
            }

            public RuntimeMatch Match(
                RuntimeResourceKind kind,
                string id,
                string name,
                string sheetId,
                string bindingId)
            {
                if (!_resources.TryGetValue(kind, out List<RuntimeSnapshot>? resources))
                    return new RuntimeMatch(null, false, false);

                // DockerDiagram이 직접 기록한 시트/바인딩 라벨은 이름보다 강한
                // 식별자입니다. 컨테이너 재생성처럼 Docker ID가 바뀐 경우에도
                // 이름 추측 없이 동일한 관리 리소스를 다시 찾을 수 있습니다.
                List<RuntimeSnapshot> managedMatches = resources.Where(resource =>
                        string.Equals(resource.ManagedSheetId, sheetId, StringComparison.Ordinal) &&
                        string.Equals(resource.ManagedBindingId, bindingId, StringComparison.Ordinal))
                    .Take(2)
                    .ToList();
                if (managedMatches.Count > 1)
                    return new RuntimeMatch(null, false, true);
                if (managedMatches.Count == 1)
                    return new RuntimeMatch(managedMatches[0], false, false);

                if (!string.IsNullOrWhiteSpace(id))
                {
                    RuntimeSnapshot? idMatch = resources.FirstOrDefault(resource =>
                        string.Equals(resource.Id, id, IdentityComparison(kind)));
                    if (idMatch != null)
                        return new RuntimeMatch(idMatch, false, false);
                }

                List<RuntimeSnapshot> nameMatches = resources.Where(resource =>
                        string.Equals(resource.Name, name, IdentityComparison(kind)))
                    .Take(2)
                    .ToList();
                return nameMatches.Count switch
                {
                    0 => new RuntimeMatch(null, false, false),
                    1 => new RuntimeMatch(nameMatches[0], !string.IsNullOrWhiteSpace(id), false),
                    _ => new RuntimeMatch(null, false, true)
                };
            }

            public bool HasDifferentResourceWithName(
                RuntimeResourceKind kind,
                string name,
                string currentResourceId) =>
                _resources.TryGetValue(kind, out List<RuntimeSnapshot>? resources) &&
                resources.Any(resource =>
                    !string.Equals(
                        resource.Id,
                        currentResourceId,
                        IdentityComparison(kind)) &&
                    string.Equals(resource.Name, name, IdentityComparison(kind)));

            private static StringComparison IdentityComparison(RuntimeResourceKind kind) =>
                kind == RuntimeResourceKind.DockerVolume ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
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
