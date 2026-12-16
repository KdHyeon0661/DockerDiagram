using Docker.DotNet.Models;
using DockerDiagram.Contracts;
using DockerDiagram.Common;
using DockerDiagram.Diagram;
using DockerDiagram.Infrastructure;
using DockerDiagram.Models;
using DockerDiagram.ViewModels;

namespace DockerDiagram.ApplicationServices
{
    /// <summary>
    /// 사용자가 확인한 동기화 계획을 적용합니다. 실제 Docker 변경 직전에
    /// 같은 계획을 다시 생성해 시트 및 런타임이 바뀌지 않았는지 확인합니다.
    /// </summary>
    public sealed class DiagramSynchronizationExecutor
    {
        private readonly DiagramSynchronizationPlanner _planner;
        private readonly IDialogService? _dialogService;

        public DiagramSynchronizationExecutor(
            DiagramSynchronizationPlanner planner,
            IDialogService? dialogService = null)
        {
            _planner = planner ?? throw new ArgumentNullException(nameof(planner));
            _dialogService = dialogService;
        }

        public Task<DiagramSyncExecutionResult> ApplyAsync(
            SheetViewModel sheet,
            DiagramSyncPlan approvedPlan,
            IProgress<DiagramSyncExecutionProgress>? progress = null,
            CancellationToken cancellationToken = default) =>
            ApplyPlanAsync(sheet, approvedPlan, progress, cancellationToken, deletionBindingIds: null);

        internal Task<DiagramSyncExecutionResult> ApplyDeletionAsync(
            SheetViewModel sheet,
            DiagramSyncPlan approvedPlan,
            IReadOnlySet<string> deletionBindingIds,
            CancellationToken cancellationToken) =>
            ApplyPlanAsync(sheet, approvedPlan, progress: null, cancellationToken, deletionBindingIds);

        private async Task<DiagramSyncExecutionResult> ApplyPlanAsync(
            SheetViewModel sheet,
            DiagramSyncPlan approvedPlan,
            IProgress<DiagramSyncExecutionProgress>? progress,
            CancellationToken cancellationToken,
            IReadOnlySet<string>? deletionBindingIds)
        {
            ArgumentNullException.ThrowIfNull(sheet);
            ArgumentNullException.ThrowIfNull(approvedPlan);
            DateTime startedAtUtc = DateTime.UtcNow;

            string? rejection = ValidateApprovedPlan(sheet, approvedPlan);
            if (rejection != null)
                return Rejected(approvedPlan, startedAtUtc, rejection);

            DiagramSyncPlan freshPlan = await _planner.BuildPlanAsync(sheet, preparation: null, cancellationToken, deletionBindingIds);
            rejection = ValidateFreshPlan(approvedPlan, freshPlan);
            if (rejection != null)
                return Rejected(approvedPlan, startedAtUtc, rejection);

            var itemsByBinding = sheet.Nodes.Cast<ConnectableItemViewModel>()
                .Concat(sheet.Groups)
                .GroupBy(item => item.SyncBindingId, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
            var bindingsById = sheet.ResourceBindings
                .ToDictionary(binding => binding.BindingId, StringComparer.Ordinal);
            List<DiagramSyncPlanItem> workItems = freshPlan.Items
                .Where(item => item.RequiresApply)
                .OrderBy(ActionExecutionOrder)
                .ThenBy(item => item.ResourceName, StringComparer.CurrentCultureIgnoreCase)
                .ToList();
            if (deletionBindingIds != null && workItems.Any(item => item.Action != DiagramSyncPlanAction.Delete))
                return Rejected(approvedPlan, startedAtUtc, "시트 정리에는 삭제 작업만 포함할 수 있습니다.");

            string? deletionPreflightFailure = await PreflightDeletionBatchAsync(
                sheet,
                workItems,
                cancellationToken);
            if (deletionPreflightFailure != null)
                return Rejected(approvedPlan, startedAtUtc, deletionPreflightFailure);

            rejection = ValidateApprovedPlan(sheet, approvedPlan);
            if (rejection != null)
                return Rejected(approvedPlan, startedAtUtc, rejection);

            var results = new List<DiagramSyncExecutionItemResult>(workItems.Count);
            var updateRollbacks = new Dictionary<string, Func<Task>>(StringComparer.Ordinal);
            var successfulFinalizers = new Dictionary<string, Func<Task>>(StringComparer.Ordinal);
            int completed = 0;
            bool stopped = false;
            bool cancelled = false;
            bool finalizationFailed = false;
            bool deletionCommitPartiallyApplied = false;
            ResidualCleanupOperation? residualCleanup = null;

            try
            {
                using (sheet.SuppressSynchronizationTracking())
                {
                    sheet.SyncCondition = SheetSyncCondition.Applying;
                    ClearPreviousIssues(sheet, freshPlan.Items);
                    // 생성 작업이 외부 네트워크/Secret 등을 참조할 수 있도록
                    // 읽기 전용 비교에서 확인한 ID를 우선 반영합니다.
                    if (deletionBindingIds == null)
                        ReconcileNoChangeItems(sheet, freshPlan, itemsByBinding, bindingsById);

                    for (int index = 0; index < workItems.Count; index++)
                    {
                        DiagramSyncPlanItem planItem = workItems[index];
                        if (!bindingsById.TryGetValue(planItem.BindingId, out DiagramResourceBinding? binding))
                        {
                            results.Add(FailedResult(planItem, "적용 대상 바인딩을 찾지 못했습니다."));
                            stopped = true;
                            break;
                        }

                        itemsByBinding.TryGetValue(planItem.BindingId, out ConnectableItemViewModel? item);
                        progress?.Report(new DiagramSyncExecutionProgress(
                            completed,
                            workItems.Count,
                            planItem.ResourceName,
                            $"{planItem.ActionText} 준비 중"));

                        if (cancellationToken.IsCancellationRequested)
                        {
                            RestorePendingState(binding, item, planItem.Action);
                            results.Add(Result(
                                planItem,
                                DiagramSyncExecutionStatus.Cancelled,
                                "사용자가 적용을 취소했습니다."));
                            cancelled = true;
                            stopped = true;
                            break;
                        }

                        binding.SyncState = DiagramResourceSyncState.Applying;
                        if (item != null)
                            item.ResourceSyncState = DiagramResourceSyncState.Applying;

                        try
                        {
                            MutationResult mutation = await ApplyItemAsync(
                                sheet,
                                planItem,
                                item,
                                progress,
                                completed,
                                workItems.Count,
                                // 사용자의 취소 요청은 Docker 작업 하나가 끝나는 경계에서
                                // 처리합니다. 진행 중인 생성/삭제 요청을 중간에 끊어 실제
                                // 상태를 알 수 없게 만들지 않습니다.
                                CancellationToken.None);
                            if (mutation.Rollback != null)
                                updateRollbacks[planItem.BindingId] = mutation.Rollback;
                            if (mutation.Finalize != null)
                                successfulFinalizers[planItem.BindingId] = mutation.Finalize;
                            string appliedRuntimeVersionToken = planItem.Action == DiagramSyncPlanAction.Delete
                                ? string.Empty
                                : await TryReadAppliedRuntimeVersionTokenAsync(
                                    sheet.DockerService,
                                    planItem.ResourceKind,
                                    mutation.RuntimeResourceId);
                            CompleteBinding(
                                binding,
                                item,
                                planItem,
                                mutation.RuntimeResourceId,
                                appliedRuntimeVersionToken);
                            if (mutation.AppliedGroupMounts is { } groupMounts)
                                binding.AppliedGroupMounts = groupMounts.Count == 0 ? null : groupMounts;
                            if (planItem.Action == DiagramSyncPlanAction.Delete)
                                sheet.ResourceBindings.Remove(binding);

                            results.Add(Result(
                                planItem,
                                DiagramSyncExecutionStatus.Succeeded,
                                mutation.Message,
                                mutation.RuntimeResourceId));
                            completed++;
                            progress?.Report(new DiagramSyncExecutionProgress(
                                completed,
                                workItems.Count,
                                planItem.ResourceName,
                                mutation.Message));
                        }
                        catch (ContainerSynchronizationMutationException ex)
                        {
                            RestorePendingState(binding, item, planItem.Action);
                            binding.RuntimeResourceId = ex.CurrentRuntimeResourceId;
                            if (binding.Ownership == DiagramResourceOwnership.ExternalReference)
                                binding.ExternalReference = ex.CurrentRuntimeResourceId;
                            binding.LastError = ex.Message;
                            if (item is NodeViewModel failedNode)
                            {
                                failedNode.ContainerId = ex.CurrentRuntimeResourceId;
                                failedNode.RuntimeResourceId = ex.CurrentRuntimeResourceId;
                                failedNode.BindingState = string.IsNullOrWhiteSpace(ex.CurrentRuntimeResourceId)
                                    ? RuntimeBindingState.Missing
                                    : RuntimeBindingState.Bound;
                                failedNode.SetDockerConnection(!string.IsNullOrWhiteSpace(ex.CurrentRuntimeResourceId));
                                failedNode.LastSyncError = binding.LastError;
                            }
                            residualCleanup = MergeResidualCleanupOperations(
                                residualCleanup,
                                ex.CleanupOperation);
                            sheet.SyncIssues.Add(new DiagramSyncIssue
                            {
                                Kind = DiagramSyncIssueKind.Failure,
                                LocalResourceId = binding.LocalResourceId,
                                BindingId = binding.BindingId,
                                Message = binding.LastError,
                                DetectedAtUtc = DateTime.UtcNow
                            });
                            results.Add(FailedResult(planItem, binding.LastError));
                            stopped = true;
                            break;
                        }
                        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                        {
                            RestorePendingState(binding, item, planItem.Action);
                            results.Add(Result(
                                planItem,
                                DiagramSyncExecutionStatus.Cancelled,
                                "Docker 작업 취소 요청을 처리했습니다."));
                            cancelled = true;
                            stopped = true;
                            break;
                        }
                        catch (VolumeIdentityChangedException ex)
                        {
                            RestorePendingState(binding, item, planItem.Action);
                            results.Add(Result(planItem, DiagramSyncExecutionStatus.Rejected, ex.Message));
                            stopped = true;
                            break;
                        }
                        catch (Exception ex)
                        {
                            string message = ex.GetBaseException().Message;
                            RestorePendingState(binding, item, planItem.Action);
                            binding.LastError = message;
                            if (item != null)
                                item.LastSyncError = message;
                            sheet.SyncIssues.Add(new DiagramSyncIssue
                            {
                                Kind = DiagramSyncIssueKind.Failure,
                                LocalResourceId = binding.LocalResourceId,
                                BindingId = binding.BindingId,
                                Message = message,
                                DetectedAtUtc = DateTime.UtcNow
                            });
                            results.Add(FailedResult(planItem, message));
                            stopped = true;
                            break;
                        }
                    }

                    if (stopped)
                    {
                        HashSet<string> completedBindings = results
                            .Select(result => result.BindingId)
                            .ToHashSet(StringComparer.Ordinal);
                        foreach (DiagramSyncPlanItem pending in workItems.Where(item =>
                                     !completedBindings.Contains(item.BindingId)))
                        {
                            results.Add(Result(
                                pending,
                                DiagramSyncExecutionStatus.Skipped,
                                "앞선 작업이 완료되지 않아 실행하지 않았습니다."));
                        }

                        deletionCommitPartiallyApplied = results.Any(result =>
                            result.Action == DiagramSyncPlanAction.Delete &&
                            result.Status == DiagramSyncExecutionStatus.Succeeded);
                        if (!deletionCommitPartiallyApplied)
                        {
                            residualCleanup = MergeResidualCleanupOperations(
                                residualCleanup,
                                await RollbackUpdatedResourcesAsync(
                                    sheet,
                                    workItems,
                                    results,
                                    updateRollbacks,
                                    itemsByBinding,
                                    bindingsById,
                                    progress));
                            residualCleanup = MergeResidualCleanupOperations(
                                residualCleanup,
                                await RollbackCreatedResourcesAsync(
                                    sheet,
                                    workItems,
                                    results,
                                    itemsByBinding,
                                    bindingsById,
                                    progress));
                        }
                        residualCleanup = MergeResidualCleanupOperations(
                            residualCleanup,
                            CreateFailedDeletionCleanup(sheet, workItems, results));

                        sheet.SyncCondition = cancelled
                            ? SheetSyncCondition.Dirty
                            : SheetSyncCondition.Failed;
                    }
                    else if (deletionBindingIds == null)
                    {
                        ReconcileNoChangeItems(sheet, freshPlan, itemsByBinding, bindingsById);
                        DateTime verifiedAtUtc = DateTime.UtcNow;
                        sheet.AppliedRevision = freshPlan.DesiredRevision;
                        sheet.LastSyncVerifiedAtUtc = verifiedAtUtc;
                        sheet.HasEverApplied = true;
                        sheet.SyncIssues.Clear();

                        foreach ((string bindingId, Func<Task> finalize) in successfulFinalizers)
                        {
                            try
                            {
                                await finalize();
                            }
                            catch (SnapshotCleanupException ex)
                            {
                                finalizationFailed = true;
                                DiagramSyncPlanItem? planItem = workItems.FirstOrDefault(candidate =>
                                    string.Equals(candidate.BindingId, bindingId, StringComparison.Ordinal));
                                if (planItem == null)
                                    continue;

                                string message =
                                    $"Docker 변경은 완료했지만 교체용 snapshot 이미지를 정리하지 못했습니다: {ex.InnerException?.GetBaseException().Message ?? ex.Message}";
                                DiagramSyncExecutionItemResult? succeeded = results.LastOrDefault(result =>
                                    string.Equals(result.BindingId, bindingId, StringComparison.Ordinal) &&
                                    result.Status == DiagramSyncExecutionStatus.Succeeded);
                                if (succeeded != null)
                                    ReplaceExecutionResult(results, succeeded, FailedResult(planItem, message));

                                if (bindingsById.TryGetValue(bindingId, out DiagramResourceBinding? binding))
                                {
                                    binding.LastError = message;
                                    sheet.SyncIssues.Add(new DiagramSyncIssue
                                    {
                                        Kind = DiagramSyncIssueKind.Failure,
                                        LocalResourceId = binding.LocalResourceId,
                                        BindingId = binding.BindingId,
                                        Message = message,
                                        DetectedAtUtc = DateTime.UtcNow
                                    });
                                }

                                residualCleanup = MergeResidualCleanupOperations(
                                    residualCleanup,
                                    CreateSnapshotCleanupOperation(
                                        sheet,
                                        planItem,
                                        ex.ImageId,
                                        ex.ImageReference,
                                        message));
                            }
                        }

                        sheet.SyncCondition = finalizationFailed
                            ? SheetSyncCondition.Failed
                            : SheetSyncCondition.Clean;
                    }
                    else
                    {
                        sheet.SyncCondition = SheetSyncCondition.Dirty;
                    }
                }
            }
            finally
            {
                // 예기치 못한 UI/상태 갱신 예외가 나더라도 다음 계획에서 다시 시도할 수 있게
                // Applying으로 남은 항목과 시트 상태를 대기 상태로 복구합니다.
                if (sheet.SyncCondition == SheetSyncCondition.Applying)
                {
                    using (sheet.SuppressSynchronizationTracking())
                    {
                        foreach (DiagramSyncPlanItem planItem in workItems)
                        {
                            if (!bindingsById.TryGetValue(planItem.BindingId, out DiagramResourceBinding? binding))
                                continue;
                            itemsByBinding.TryGetValue(
                                planItem.BindingId,
                                out ConnectableItemViewModel? item);
                            if (binding.SyncState == DiagramResourceSyncState.Applying ||
                                item?.ResourceSyncState == DiagramResourceSyncState.Applying)
                            {
                                RestorePendingState(binding, item, planItem.Action);
                            }
                        }

                        sheet.SyncCondition = cancellationToken.IsCancellationRequested
                            ? SheetSyncCondition.Dirty
                            : SheetSyncCondition.Failed;
                    }
                }
            }

            DateTime finishedAtUtc = DateTime.UtcNow;
            bool rollbackFailed = results.Any(result =>
                result.Status == DiagramSyncExecutionStatus.Failed &&
                (result.Message.Contains("자동 정리", StringComparison.Ordinal) ||
                 result.Message.Contains("자동 복구", StringComparison.Ordinal)));
            string summary = deletionCommitPartiallyApplied
                ? "삭제 커밋 단계에서 일부 삭제 후 오류가 발생했습니다. 완료된 삭제는 유지되며, 실패한 항목은 잔여 정리 목록에서 다시 시도할 수 있습니다."
                : stopped
                ? cancelled
                    ? residualCleanup == null && !rollbackFailed
                        ? "적용을 취소하고 이번 실행에서 생성한 리소스를 정리했습니다."
                        : residualCleanup != null
                            ? "적용을 취소했습니다. 정리하지 못한 리소스는 잔여 정리 목록에 보존했습니다."
                            : "적용을 취소했지만 일부 자동 복구를 완료하지 못했습니다. 시트의 실패 상태에서 다시 확인할 수 있습니다."
                    : residualCleanup == null && !rollbackFailed
                        ? "적용 중 오류가 발생하여 이번 실행에서 생성한 리소스를 정리했습니다."
                        : residualCleanup != null
                            ? "적용 중 오류가 발생했습니다. 정리하지 못한 리소스는 잔여 정리 목록에 보존했습니다."
                            : "적용 중 오류가 발생했고 일부 자동 복구를 완료하지 못했습니다. 시트의 실패 상태에서 다시 확인할 수 있습니다."
                : finalizationFailed
                    ? "Docker 변경은 반영했지만 교체용 snapshot 이미지 정리가 필요합니다. 잔여 정리 목록에서 다시 시도할 수 있습니다."
                    : "확인한 계획을 Docker에 반영하고 시트를 동기화된 상태로 갱신했습니다.";
            if (results.FirstOrDefault(result => result.Status == DiagramSyncExecutionStatus.Rejected) is { } rejected)
                summary = residualCleanup != null || deletionCommitPartiallyApplied ? $"{summary}\n{rejected.Message}" : rejected.Message;

            return new DiagramSyncExecutionResult
            {
                PlanId = approvedPlan.PlanId,
                SheetId = approvedPlan.SheetId,
                SheetTitle = approvedPlan.SheetTitle,
                StartedAtUtc = startedAtUtc,
                FinishedAtUtc = finishedAtUtc,
                Items = results,
                SummaryMessage = summary,
                ResidualCleanup = residualCleanup
            };
        }

        private static string? ValidateApprovedPlan(
            SheetViewModel sheet,
            DiagramSyncPlan plan)
        {
            if (!sheet.IsSyncEnabled)
                return "시트가 더 이상 동기화 대상이 아닙니다.";
            if (!string.Equals(sheet.SheetId, plan.SheetId, StringComparison.Ordinal))
                return "계획이 다른 시트에서 생성되었습니다.";
            if (plan.IsStale || sheet.DesiredRevision != plan.DesiredRevision ||
                sheet.AppliedRevision != plan.AppliedRevision)
                return "계획을 확인한 뒤 시트가 변경되었습니다. 다시 비교해 주세요.";
            if (!plan.IsConnectionAvailable)
                return "Docker 연결을 확인할 수 없습니다.";
            if (plan.HasBlockingItems)
                return "충돌 또는 지원하지 않는 항목이 있어 적용하지 않았습니다.";
            return null;
        }

        private static string? ValidateFreshPlan(
            DiagramSyncPlan approved,
            DiagramSyncPlan fresh)
        {
            if (!fresh.IsConnectionAvailable)
                return fresh.ConnectionMessage;
            if (fresh.IsStale || fresh.HasBlockingItems)
                return "적용 직전 재확인에서 충돌 또는 변경을 발견했습니다. Docker는 변경하지 않았습니다.";
            if (approved.DesiredRevision != fresh.DesiredRevision ||
                approved.AppliedRevision != fresh.AppliedRevision)
                return "시트 버전이 바뀌어 적용을 중단했습니다.";

            DiagramSyncPlanItem[] approvedItems = approved.Items
                .OrderBy(item => item.BindingId, StringComparer.Ordinal)
                .ToArray();
            DiagramSyncPlanItem[] freshItems = fresh.Items
                .OrderBy(item => item.BindingId, StringComparer.Ordinal)
                .ToArray();
            if (approvedItems.Length != freshItems.Length)
                return "Docker 리소스 목록이 바뀌어 적용을 중단했습니다.";

            for (int index = 0; index < approvedItems.Length; index++)
            {
                DiagramSyncPlanItem previous = approvedItems[index];
                DiagramSyncPlanItem current = freshItems[index];
                if (!string.Equals(previous.BindingId, current.BindingId, StringComparison.Ordinal) ||
                    previous.Action != current.Action ||
                    !string.Equals(previous.RuntimeResourceId, current.RuntimeResourceId, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(previous.DesiredFingerprint, current.DesiredFingerprint, StringComparison.Ordinal) ||
                    !string.Equals(previous.ActualFingerprint, current.ActualFingerprint, StringComparison.Ordinal) ||
                    !string.Equals(previous.RuntimeVersionToken, current.RuntimeVersionToken, StringComparison.Ordinal) ||
                    previous.RuntimeResourceMissing != current.RuntimeResourceMissing)
                {
                    return $"'{current.ResourceName}'의 상태가 계획 확인 후 바뀌어 적용을 중단했습니다.";
                }
            }

            return null;
        }

        private async Task<MutationResult> ApplyItemAsync(
            SheetViewModel sheet,
            DiagramSyncPlanItem planItem,
            ConnectableItemViewModel? item,
            IProgress<DiagramSyncExecutionProgress>? progress,
            int completedCount,
            int totalCount,
            CancellationToken cancellationToken)
        {
            return planItem.Action switch
            {
                DiagramSyncPlanAction.Create => await CreateAsync(
                    sheet,
                    planItem,
                    item,
                    progress,
                    completedCount,
                    totalCount,
                    cancellationToken),
                DiagramSyncPlanAction.Update => await UpdateAsync(
                    sheet,
                    planItem,
                    item,
                    progress,
                    completedCount,
                    totalCount,
                    cancellationToken),
                DiagramSyncPlanAction.Delete => await DeleteAsync(sheet, planItem, cancellationToken),
                _ => throw new InvalidOperationException("실행할 수 없는 동기화 작업입니다.")
            };
        }

        private async Task<MutationResult> CreateAsync(
            SheetViewModel sheet,
            DiagramSyncPlanItem planItem,
            ConnectableItemViewModel? item,
            IProgress<DiagramSyncExecutionProgress>? progress,
            int completedCount,
            int totalCount,
            CancellationToken cancellationToken)
        {
            IDockerService service = sheet.DockerService;
            switch (planItem.ResourceKind)
            {
                case RuntimeResourceKind.DockerNetwork:
                case RuntimeResourceKind.SwarmOverlayNetwork:
                {
                    GroupViewModel group = RequireItem<GroupViewModel>(item, planItem);
                    NetworkCreateOptions options = BuildNetworkOptions(group, sheet, planItem);
                    string id = await service.CreateNetworkAsync(options, cancellationToken);
                    group.IsDockerConnected = true;
                    return new MutationResult(id, $"'{options.Name}' 네트워크를 생성했습니다.");
                }
                case RuntimeResourceKind.DockerVolume:
                {
                    NodeViewModel node = RequireItem<NodeViewModel>(item, planItem);
                    VolumeCreateOptions options = BuildVolumeOptions(node, sheet, planItem);
                    await service.CreateVolumeAsync(options, cancellationToken);
                    node.VolumeRuntimeVersion = await DiagramSynchronizationOwnership.TryReadVolumeVersionAsync(
                        service, options.EffectiveDockerVolumeName, cancellationToken);
                    node.SetDockerConnection(true);
                    return new MutationResult(
                        options.EffectiveDockerVolumeName,
                        $"'{options.EffectiveDockerVolumeName}' 볼륨을 생성했습니다.");
                }
                case RuntimeResourceKind.DockerContainer:
                    return await CreateContainerAsync(
                        sheet,
                        RequireItem<NodeViewModel>(item, planItem),
                        planItem,
                        progress,
                        completedCount,
                        totalCount,
                        cancellationToken);
                case RuntimeResourceKind.SwarmService:
                    return await CreateSwarmServiceAsync(
                        sheet,
                        RequireItem<NodeViewModel>(item, planItem),
                        planItem,
                        cancellationToken);
                default:
                    throw new NotSupportedException(
                        $"{planItem.ResourceKindText} 생성은 오프라인 동기화 적용에서 지원하지 않습니다.");
            }
        }

        private async Task<MutationResult> UpdateAsync(
            SheetViewModel sheet,
            DiagramSyncPlanItem planItem,
            ConnectableItemViewModel? item,
            IProgress<DiagramSyncExecutionProgress>? progress,
            int completedCount,
            int totalCount,
            CancellationToken cancellationToken)
        {
            if (planItem.ResourceKind == RuntimeResourceKind.DockerContainer)
            {
                return await ReplaceContainerAsync(
                    sheet,
                    RequireItem<NodeViewModel>(item, planItem),
                    planItem,
                    progress,
                    completedCount,
                    totalCount,
                    cancellationToken);
            }

            if (planItem.ResourceKind != RuntimeResourceKind.SwarmService)
                throw new NotSupportedException($"{planItem.ResourceKindText} 제자리 수정을 지원하지 않습니다.");

            NodeViewModel node = RequireItem<NodeViewModel>(item, planItem);
            if (sheet.DockerService is not ISwarmServiceMutationService mutationService)
                throw new NotSupportedException("현재 Swarm 연결은 service 수정을 지원하지 않습니다.");

            object raw = await sheet.DockerService.InspectSwarmServiceRawAsync(
                planItem.RuntimeResourceId);
            SwarmServiceEditSnapshot snapshot = SwarmServiceSpecReader.Read(raw);
            if (!string.Equals(snapshot.ServiceId, planItem.RuntimeResourceId, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Swarm service ID가 계획과 일치하지 않습니다.");
            string currentVersion = snapshot.Version.ToString(
                System.Globalization.CultureInfo.InvariantCulture);
            if (string.IsNullOrWhiteSpace(planItem.RuntimeVersionToken) ||
                !string.Equals(currentVersion, planItem.RuntimeVersionToken, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    "Swarm service가 계획 확인 후 변경되어 수정을 중단했습니다.");
            }

            SwarmServiceSpecOptions desired = BuildSwarmServiceSpec(sheet, node, snapshot.Spec);
            await ValidateSwarmIngressAsync(sheet, desired, cancellationToken);
            SwarmReferences references = BuildSwarmReferences(sheet, node);
            SwarmServiceCreateOptions? design = SwarmServiceDesignSerializer.Deserialize(
                node.SwarmServiceDesignJson);
            ISwarmPlacementConstraintMutationService? placementService =
                sheet.DockerService as ISwarmPlacementConstraintMutationService;
            SwarmServicePlacementSnapshot? originalPlacement = null;
            bool placementChanged = false;
            if (node.SwarmDesignManagesPlacement)
            {
                if (placementService == null)
                {
                    throw new NotSupportedException(
                        "현재 Swarm 연결은 service placement constraint 수정을 지원하지 않습니다.");
                }

                originalPlacement = await placementService.LoadSwarmServicePlacementAsync(
                    snapshot.ServiceId,
                    cancellationToken);
                IReadOnlyList<string> desiredConstraints =
                    design?.PlacementConstraints ?? Array.Empty<string>();
                placementChanged = !originalPlacement.Constraints.SequenceEqual(
                    desiredConstraints,
                    StringComparer.Ordinal);
            }

            ISwarmDataResourceMutationService? dataMutationService =
                sheet.DockerService as ISwarmDataResourceMutationService;
            if ((references.ApplySecrets || references.ApplyConfigs) && dataMutationService == null)
            {
                throw new NotSupportedException(
                    "현재 Swarm 연결은 service의 Secret/Config 참조 수정을 지원하지 않습니다.");
            }

            SwarmServiceTopologyProjection originalTopology =
                SwarmServiceTopologyProjectionReader.Read(snapshot);
            IReadOnlyList<SwarmServiceResourceReferenceOptions> originalSecrets =
                ConvertSwarmReferences(originalTopology.DataReferences, SwarmDataResourceKind.Secret);
            IReadOnlyList<SwarmServiceResourceReferenceOptions> originalConfigs =
                ConvertSwarmReferences(originalTopology.DataReferences, SwarmDataResourceKind.Config);

            SwarmServiceMutationResult result;
            bool primaryMutationApplied = false;
            ulong appliedVersion = 0;
            try
            {
                if (references.ApplySecrets || references.ApplyConfigs)
                {
                    result = await dataMutationService!.UpdateSwarmServiceTopologyAsync(
                        new SwarmServiceTopologyUpdateOptions
                        {
                            Service = new SwarmServiceUpdateOptions
                            {
                                ServiceId = snapshot.ServiceId,
                                Version = snapshot.Version,
                                Spec = desired
                            },
                            ApplySecrets = references.ApplySecrets,
                            Secrets = references.Secrets,
                            ApplyConfigs = references.ApplyConfigs,
                            Configs = references.Configs
                        },
                        cancellationToken);
                }
                else
                {
                    result = await mutationService.UpdateSwarmServiceAsync(
                        new SwarmServiceUpdateOptions
                        {
                            ServiceId = snapshot.ServiceId,
                            Version = snapshot.Version,
                            Spec = desired
                        },
                        cancellationToken);
                }

                primaryMutationApplied = true;
                appliedVersion = result.Version;
                if (placementChanged && placementService != null && originalPlacement != null)
                {
                    ulong placementVersion = appliedVersion;
                    if (placementVersion == 0)
                    {
                        SwarmServicePlacementSnapshot latest =
                            await placementService.LoadSwarmServicePlacementAsync(
                                snapshot.ServiceId,
                                cancellationToken);
                        placementVersion = latest.Version;
                    }

                    SwarmServiceMutationResult placementResult =
                        await placementService.UpdateSwarmServicePlacementAsync(
                            new SwarmServicePlacementUpdateOptions
                            {
                                ServiceId = snapshot.ServiceId,
                                Version = placementVersion,
                                Constraints = design?.PlacementConstraints ?? Array.Empty<string>()
                            },
                            cancellationToken);
                    appliedVersion = placementResult.Version;
                    result = new SwarmServiceMutationResult(
                        result.ServiceId,
                        placementResult.Version,
                        result.Warnings.Concat(placementResult.Warnings).ToArray());
                }
            }
            catch (Exception mutationError) when (primaryMutationApplied)
            {
                try
                {
                    await RestoreSwarmServiceSnapshotAsync(
                        sheet.DockerService,
                        mutationService,
                        dataMutationService,
                        placementService,
                        snapshot,
                        originalPlacement,
                        references,
                        originalSecrets,
                        originalConfigs,
                        appliedVersion);
                }
                catch (Exception rollbackError)
                {
                    throw new InvalidOperationException(
                        "Swarm service 일부 변경 후 후속 단계와 자동 복구가 모두 실패했습니다. 다시 비교해 현재 상태를 확인해야 합니다.",
                        new AggregateException(mutationError, rollbackError));
                }

                throw;
            }

            ApplySwarmNodeSummary(node, desired, result.ServiceId);
            string warning = result.Warnings.Count == 0
                ? string.Empty
                : $" 경고: {string.Join(" / ", result.Warnings)}";
            Func<Task>? rollback = null;
            if (result.Version > 0)
            {
                ulong rollbackVersion = result.Version;
                rollback = () => RestoreSwarmServiceSnapshotAsync(
                    sheet.DockerService,
                    mutationService,
                    dataMutationService,
                    placementService,
                    snapshot,
                    originalPlacement,
                    references,
                    originalSecrets,
                    originalConfigs,
                    rollbackVersion);
            }
            return new MutationResult(
                result.ServiceId,
                $"'{node.Name}' Swarm 서비스를 수정했습니다.{warning}",
                rollback);
        }

        private static SwarmServiceResourceReferenceOptions[] ConvertSwarmReferences(
            IEnumerable<SwarmServiceDataReference> references,
            SwarmDataResourceKind kind) =>
            references
                .Where(reference => reference.Kind == kind)
                .Select(reference => new SwarmServiceResourceReferenceOptions(
                    reference.ResourceId,
                    reference.ResourceName,
                    reference.FileName,
                    reference.Uid,
                    reference.Gid,
                    reference.Mode))
                .ToArray();

        private static async Task RestoreSwarmServiceSnapshotAsync(
            IDockerService dockerService,
            ISwarmServiceMutationService mutationService,
            ISwarmDataResourceMutationService? dataMutationService,
            ISwarmPlacementConstraintMutationService? placementService,
            SwarmServiceEditSnapshot snapshot,
            SwarmServicePlacementSnapshot? originalPlacement,
            SwarmReferences managedReferences,
            IReadOnlyList<SwarmServiceResourceReferenceOptions> originalSecrets,
            IReadOnlyList<SwarmServiceResourceReferenceOptions> originalConfigs,
            ulong expectedVersion)
        {
            ulong rollbackVersion = expectedVersion;
            if (originalPlacement != null && placementService != null)
            {
                if (rollbackVersion == 0)
                {
                    SwarmServicePlacementSnapshot latest =
                        await placementService.LoadSwarmServicePlacementAsync(
                            snapshot.ServiceId,
                            CancellationToken.None);
                    rollbackVersion = latest.Version;
                }

                SwarmServiceMutationResult placementRollback =
                    await placementService.UpdateSwarmServicePlacementAsync(
                        new SwarmServicePlacementUpdateOptions
                        {
                            ServiceId = snapshot.ServiceId,
                            Version = rollbackVersion,
                            Constraints = originalPlacement.Constraints
                        },
                        CancellationToken.None);
                rollbackVersion = placementRollback.Version;
            }

            if (rollbackVersion == 0)
            {
                object currentRaw = await dockerService.InspectSwarmServiceRawAsync(snapshot.ServiceId);
                rollbackVersion = SwarmServiceSpecReader.Read(currentRaw).Version;
            }

            if (managedReferences.ApplySecrets || managedReferences.ApplyConfigs)
            {
                if (dataMutationService == null)
                    throw new NotSupportedException("Swarm Secret/Config 참조 복구를 지원하지 않습니다.");

                await dataMutationService.UpdateSwarmServiceTopologyAsync(
                    new SwarmServiceTopologyUpdateOptions
                    {
                        Service = new SwarmServiceUpdateOptions
                        {
                            ServiceId = snapshot.ServiceId,
                            Version = rollbackVersion,
                            Spec = snapshot.Spec
                        },
                        ApplySecrets = managedReferences.ApplySecrets,
                        Secrets = originalSecrets,
                        ApplyConfigs = managedReferences.ApplyConfigs,
                        Configs = originalConfigs
                    },
                    CancellationToken.None);
                return;
            }

            await mutationService.UpdateSwarmServiceAsync(
                new SwarmServiceUpdateOptions
                {
                    ServiceId = snapshot.ServiceId,
                    // 적용 직후 확인한 버전만 허용해 외부 변경을 덮어쓰지 않는다.
                    Version = rollbackVersion,
                    Spec = snapshot.Spec
                },
                CancellationToken.None);
        }

        private static async Task<MutationResult> ReplaceContainerAsync(
            SheetViewModel sheet,
            NodeViewModel node,
            DiagramSyncPlanItem planItem,
            IProgress<DiagramSyncExecutionProgress>? progress,
            int completedCount,
            int totalCount,
            CancellationToken cancellationToken)
        {
            IDockerService service = sheet.DockerService;
            string originalContainerId = planItem.RuntimeResourceId;
            if (string.IsNullOrWhiteSpace(originalContainerId))
                throw new InvalidOperationException("교체할 컨테이너의 검증된 Docker ID가 없습니다.");

            bool externalMountsOnly = planItem.Ownership == DiagramResourceOwnership.ExternalReference;
            List<ContainerMountSpec> appliedGroupMounts = [];
            List<ContainerMountSpec> desiredMounts = externalMountsOnly ? [] :
                DockerGroupConnections.ResolveRuntimeMounts(sheet, node, out appliedGroupMounts);
            ContainerInspectResponse? inspect = null;
            bool removalAttempted = false;
            bool originalRemoved = false;
            bool originalStopped = false;
            bool wasRunning = false;
            string? replacementId = null;
            string? snapshotImageId = null;
            string snapshotReference = string.Empty;

            try
            {
                progress?.Report(new DiagramSyncExecutionProgress(
                    completedCount,
                    totalCount,
                    node.Name,
                    $"컨테이너 설정 확인: {node.Name}"));
                inspect = await service.InspectContainerAsync(originalContainerId, cancellationToken);
                string currentRuntimeVersion =
                    DiagramSynchronizationPlanner.CreateContainerRuntimeVersion(inspect);
                if (string.IsNullOrWhiteSpace(planItem.RuntimeVersionToken) ||
                    !string.Equals(
                        currentRuntimeVersion,
                        planItem.RuntimeVersionToken,
                        StringComparison.Ordinal))
                {
                    throw new InvalidOperationException(
                        "컨테이너가 계획 확인 후 변경되어 교체를 중단했습니다.");
                }
                DiagramResourceBinding? binding = sheet.ResourceBindings.FirstOrDefault(candidate =>
                    string.Equals(candidate.BindingId, planItem.BindingId, StringComparison.Ordinal));
                string previousOwnershipMarker = binding?.OwnershipLabel ?? node.OwnershipLabel;
                List<ContainerMountSpec>? previousGroupMounts = binding?.AppliedGroupMounts;
                bool ownedBySheet = DiagramSynchronizationOwnership.HasManagedIdentity(
                    inspect.Config?.Labels,
                    sheet.SheetId,
                    planItem.BindingId);
                bool explicitlyClaimed = binding != null &&
                                         DiagramSynchronizationOwnership.IsExplicitlyClaimed(
                                             binding,
                                             originalContainerId);
                if (!externalMountsOnly && !ownedBySheet && !explicitlyClaimed)
                {
                    throw new InvalidOperationException(
                        "컨테이너의 DockerDiagram 소유권 라벨이 현재 시트와 일치하지 않아 교체하지 않았습니다.");
                }
                if (inspect.Config == null || inspect.HostConfig == null)
                    throw new InvalidOperationException("컨테이너 재생성에 필요한 inspect 설정이 없습니다.");
                if (inspect.HostConfig.AutoRemove == true)
                {
                    throw new InvalidOperationException(
                        "--rm(AutoRemove) 컨테이너는 중지 시 즉시 삭제되므로 안전하게 교체할 수 없습니다.");
                }

                List<string>? replacementBinds = null;
                List<Mount>? replacementMounts = null;
                if (externalMountsOnly)
                {
                    if (DiagramSynchronizationOwnership.HasManagementLabels(inspect.Config.Labels) ||
                        inspect.HostConfig.VolumesFrom is { Count: > 0 })
                        throw new InvalidOperationException("기존 컨테이너의 소유권 또는 마운트 설정이 교체 조건과 일치하지 않습니다.");

                    var change = DockerGroupConnections.CompareExternalGroupMounts(sheet, node,
                        ContainerMountMapper.InspectMounts(inspect), previousGroupMounts);
                    if (!change.HasChanges)
                        throw new InvalidOperationException("그룹 마운트 변경이 계획 확인 후 바뀌었습니다.");
                    if (change.Added.Count > 0)
                    {
                        List<DockerVolume> volumes = await service.GetVolumesAsync(cancellationToken);
                        foreach (ContainerMountSpec mount in change.Added)
                        {
                            DockerVolume? volume = volumes.FirstOrDefault(candidate =>
                                string.Equals(candidate.Name, mount.Source, StringComparison.Ordinal));
                            if (volume == null || sheet.Nodes.Any(candidate => candidate.Type == NodeType.Volume &&
                                    candidate.EffectiveVolumeName == mount.Source &&
                                    !string.IsNullOrEmpty(candidate.VolumeRuntimeVersion) &&
                                    candidate.VolumeRuntimeVersion != volume.RuntimeVersion))
                            {
                                throw new InvalidOperationException($"'{mount.Source}'에 해당하는 Docker 볼륨을 확인하지 못했습니다.");
                            }
                        }
                    }

                    (replacementBinds, replacementMounts) = PrepareGroupMountReplacement(inspect, change);
                    appliedGroupMounts = change.Applied;
                }

                (string image, string tag) = DockerImageReferenceParser.Split(node.ImageName, "latest");
                if (!externalMountsOnly && string.IsNullOrWhiteSpace(image))
                    throw new InvalidOperationException($"'{node.Name}' 컨테이너의 이미지가 비어 있습니다.");
                string previousDesignImage =
                    ContainerReplacementRecovery.GetDesignImage(inspect.Config.Image, inspect.Config.Labels);
                string? previousSnapshot =
                    ContainerReplacementRecovery.FindManagedSnapshot(inspect.Config.Image, inspect.Config.Labels);
                string? previousSnapshotId = previousSnapshot != null ? inspect.Image : null;
                bool preserveWritableLayer = externalMountsOnly ||
                    DockerImageReferenceParser.Split(previousDesignImage, "latest") == (image, tag);
                if (!preserveWritableLayer &&
                    inspect.Config.Image?.StartsWith(ContainerReplacementRecovery.SnapshotRepository + ":", StringComparison.Ordinal) == true &&
                    binding?.LastAppliedFingerprint == DiagramSynchronizationPlanner.CreateContainerFingerprint(
                        inspect.Name?.TrimStart('/'), node.ImageName))
                {
                    preserveWritableLayer = true;
                    previousDesignImage = node.ImageName;
                }
                if (!preserveWritableLayer)
                {
                    progress?.Report(new DiagramSyncExecutionProgress(
                        completedCount, totalCount, node.Name, $"교체 이미지 준비: {image}:{tag}"));
                    await service.PullImageAsync(image, tag, cancellationToken: cancellationToken);
                }

                GroupViewModel[] networks = externalMountsOnly ? [] : sheet.Groups
                    .Where(group => group.Type == GroupType.Network &&
                                    group.ResourceKind != RuntimeResourceKind.SwarmOverlayNetwork &&
                                    group.ContainedNodes.Contains(node))
                    .OrderBy(group => group.Title, StringComparer.CurrentCultureIgnoreCase)
                    .ToArray();
                GroupViewModel? primary = SelectPrimaryContainerNetwork(networks, node.ContainerNetworkMode);
                string primaryNetwork = externalMountsOnly ? string.Empty : primary != null
                    ? RequireDockerNetworkId(primary)
                    : await ResolveStandaloneNetworkModeAsync(service, node.ContainerNetworkMode, cancellationToken);

                wasRunning = inspect.State?.Running == true;
                if (wasRunning)
                {
                    await service.StopContainerAsync(originalContainerId);
                    originalStopped = true;
                }

                string snapshotTag =
                    $"{MakeSafeSnapshotTag(node.Name)}-{DateTime.UtcNow:yyyyMMddHHmmssfff}-{Guid.NewGuid().ToString("N")[..8]}";
                string snapshotRepository = ContainerReplacementRecovery.SnapshotRepository;
                snapshotReference = $"{snapshotRepository}:{snapshotTag}";
                progress?.Report(new DiagramSyncExecutionProgress(
                    completedCount, totalCount, node.Name, $"writable layer 보존: {node.Name}"));
                snapshotImageId = await service.CommitContainerAsync(
                    originalContainerId, snapshotRepository, snapshotTag,
                    "DockerDiagram sheet synchronization backup", "DockerDiagram",
                    pause: false, cancellationToken: cancellationToken);
                if (string.IsNullOrWhiteSpace(snapshotImageId))
                    throw new InvalidOperationException("컨테이너의 변경 내용을 이미지로 보존하지 못했습니다.");

                inspect.Config.Image = snapshotReference;
                inspect.Config.Labels ??= new Dictionary<string, string>();
                ContainerReplacementRecovery.SetSnapshotLabels(inspect.Config.Labels, snapshotReference, previousDesignImage);

                removalAttempted = true;
                await service.RemoveContainerAsync(originalContainerId, cancellationToken);
                originalRemoved = true;

                progress?.Report(new DiagramSyncExecutionProgress(
                    completedCount,
                    totalCount,
                    node.Name,
                    $"변경된 설정으로 컨테이너 교체: {node.Name}"));
                if (externalMountsOnly)
                {
                    replacementId = await service.RecreateContainerFromInspectAsync(
                        inspect.Name ?? planItem.ResourceName, inspect, replacementBinds!, wasRunning, mounts: replacementMounts);
                }
                else
                {
                    List<string> desiredPorts = node.PortBindings?.ToList() ?? [];
                    List<string> desiredEnvironment = node.EnvironmentVariables?.ToList() ?? [];
                    string desiredRestartPolicy = string.IsNullOrWhiteSpace(node.RestartPolicy)
                        ? "no"
                        : node.RestartPolicy;
                    Dictionary<string, string> desiredLabels = ManagedLabels(sheet, planItem);
                    if (preserveWritableLayer)
                        ContainerReplacementRecovery.SetSnapshotLabels(desiredLabels, snapshotReference, node.ImageName);
                    string replacementImage = preserveWritableLayer ? snapshotRepository : image;
                    string replacementTag = preserveWritableLayer ? snapshotTag : tag;
                    replacementId = wasRunning
                        ? await service.CreateAndStartContainerAsync(
                            node.Name,
                            replacementImage,
                            replacementTag,
                            desiredPorts,
                            desiredEnvironment,
                            desiredMounts,
                            desiredRestartPolicy,
                            node.ContainerMemoryMb,
                            node.ContainerCpuCount,
                            command: node.ContainerCommand,
                            tty: node.ContainerTty,
                            networkName: primaryNetwork,
                            labels: desiredLabels,
                            cancellationToken: cancellationToken,
                            primaryNetworkOptions: primary == null ? null : node.GetNetworkOptions(primary))
                        : await service.CreateContainerAsync(
                            node.Name,
                            replacementImage,
                            replacementTag,
                            desiredPorts,
                            desiredEnvironment,
                            desiredMounts,
                            desiredRestartPolicy,
                            node.ContainerMemoryMb,
                            node.ContainerCpuCount,
                            command: node.ContainerCommand,
                            tty: node.ContainerTty,
                            networkName: primaryNetwork,
                            labels: desiredLabels,
                            cancellationToken: cancellationToken,
                            primaryNetworkOptions: primary == null ? null : node.GetNetworkOptions(primary));

                    foreach (GroupViewModel network in networks.Where(network => network != primary))
                    {
                        progress?.Report(new DiagramSyncExecutionProgress(
                            completedCount,
                            totalCount,
                            node.Name,
                            $"교체 컨테이너 네트워크 연결: {network.DockerNetworkName}"));
                        await service.ConnectNetworkAsync(
                            RequireDockerNetworkId(network),
                            replacementId,
                            node.GetNetworkOptions(network),
                            cancellationToken);
                    }
                }
                node.ContainerId = replacementId;
                node.RuntimeResourceId = replacementId;
                node.OwnershipLabel = string.Empty;
                if (binding != null)
                    binding.OwnershipLabel = string.Empty;
                node.ApplyRuntimeState(
                    RuntimeConnectionState.Connected,
                    wasRunning ? RuntimeLifecycleState.Running : RuntimeLifecycleState.Stopped,
                    wasRunning ? "running" : "stopped");
                try
                {
                    if (!externalMountsOnly)
                    {
                        DockerImage? resolvedImage = (await service.GetImagesAsync()).FirstOrDefault(candidate =>
                            string.Equals(candidate.Repository, image, StringComparison.OrdinalIgnoreCase) &&
                            string.Equals(candidate.Tag, tag, StringComparison.OrdinalIgnoreCase));
                        node.ImageDigest = resolvedImage?.Digest ?? string.Empty;
                    }
                }
                catch (Exception digestError)
                {
                    AppLog.WarningThrottled(
                        "sync-replace-image-digest",
                        $"교체 이미지 '{image}:{tag}' 다이제스트 확인 실패",
                        digestError);
                }

                Func<Task> rollback = async () =>
                {
                    ContainerRecoveryResult recovery = await ContainerReplacementRecovery.RecoverAsync(
                        node,
                        service,
                        originalContainerId,
                        inspect,
                        originalRemoved: true,
                        wasRunning: wasRunning,
                        replacementId: replacementId,
                        refreshNodeDetails: false);
                    string restoredRuntimeId = recovery.OriginalRestored
                        ? node.ContainerId
                        : recovery.CleanupOperation != null
                            ? replacementId
                            : string.Empty;
                    if (!recovery.OriginalRestored || recovery.CleanupOperation != null)
                    {
                        throw new ContainerSynchronizationMutationException(
                            $"교체 전 컨테이너 자동 복구를 완료하지 못했습니다.{recovery.UserMessage}",
                            restoredRuntimeId,
                            recovery.CleanupOperation,
                            new InvalidOperationException(recovery.UserMessage));
                    }
                    node.RuntimeResourceId = node.ContainerId;
                    node.ApplyRuntimeState(
                        RuntimeConnectionState.Connected,
                        wasRunning ? RuntimeLifecycleState.Running : RuntimeLifecycleState.Stopped,
                        wasRunning ? "running" : "stopped");
                    node.OwnershipLabel = previousOwnershipMarker;
                    if (binding != null)
                    {
                        binding.OwnershipLabel = previousOwnershipMarker;
                        binding.AppliedGroupMounts = previousGroupMounts;
                    }
                };

                Func<Task>? finalize = previousSnapshot != null && !string.IsNullOrWhiteSpace(previousSnapshotId)
                    ? async () =>
                    {
                        try
                        {
                            await service.DeleteImageAsync(previousSnapshotId);
                        }
                        catch (Exception cleanupError)
                        {
                            throw new SnapshotCleanupException(
                                previousSnapshotId,
                                previousSnapshot,
                                cleanupError);
                        }
                    }
                    : null;

                string message = externalMountsOnly
                    ? $"'{node.Name}'의 그룹 마운트를 변경하고 기존 컨테이너 설정을 보존했습니다."
                    : preserveWritableLayer
                    ? $"'{node.Name}' 컨테이너를 변경 내용이 보존된 이미지로 교체했습니다."
                    : $"'{node.Name}' 컨테이너의 이미지를 변경했습니다. 이전 변경 내용은 '{snapshotReference}'에 보관했습니다.";
                return new MutationResult(
                    replacementId,
                    message,
                    rollback,
                    finalize,
                    appliedGroupMounts);
            }
            catch (Exception ex) when (ex is not ContainerSynchronizationMutationException)
            {
                if (removalAttempted && !originalRemoved)
                {
                    try
                    {
                        await service.InspectContainerAsync(originalContainerId);
                    }
                    catch (Exception lookupError) when (DockerErrorClassifier.IsNotFound(lookupError))
                    {
                        originalRemoved = true;
                    }
                    catch (Exception lookupError)
                    {
                        AppLog.Warning($"교체 실패 후 원본 컨테이너 상태를 확인하지 못했습니다: {originalContainerId}", lookupError);
                    }
                }

                ContainerRecoveryResult recovery = await ContainerReplacementRecovery.RecoverAsync(
                    node,
                    service,
                    originalContainerId,
                    inspect,
                    originalRemoved,
                    originalRemoved ? wasRunning : originalStopped,
                    replacementId,
                    refreshNodeDetails: false);

                if (!originalRemoved)
                    await ContainerReplacementRecovery.RemoveUnusedSnapshotAsync(service, originalContainerId, snapshotImageId);

                string currentRuntimeId = !originalRemoved
                    ? originalContainerId
                    : recovery.OriginalRestored
                        ? node.ContainerId
                        : recovery.CleanupOperation != null && !string.IsNullOrWhiteSpace(replacementId)
                            ? replacementId
                            : string.Empty;
                if (recovery.OriginalRestored)
                {
                    node.RuntimeResourceId = node.ContainerId;
                    node.ApplyRuntimeState(
                        RuntimeConnectionState.Connected,
                        wasRunning ? RuntimeLifecycleState.Running : RuntimeLifecycleState.Stopped,
                        wasRunning ? "running" : "stopped");
                }
                throw new ContainerSynchronizationMutationException(
                    $"컨테이너 교체 실패: {ex.GetBaseException().Message}{recovery.UserMessage}",
                    currentRuntimeId,
                    recovery.CleanupOperation,
                    ex);
            }
        }

        private static (List<string> Binds, List<Mount> Mounts) PrepareGroupMountReplacement(
            ContainerInspectResponse inspect, DockerGroupConnections.ExternalGroupMountChange change)
        {
            HostConfig config = inspect.HostConfig;
            var binds = config.Binds?.ToList() ?? [];
            var mounts = config.Mounts?.ToList() ?? [];
            // Docker gives anonymous volumes real names. Keep those names when recreating or restoring.
            foreach (ContainerMountSpec volume in ContainerMountMapper.FromInspect(inspect.Mounts, config.Mounts)
                         .Where(mount => mount.Kind == MountKind.Volume && !string.IsNullOrWhiteSpace(mount.Source)))
            {
                Mount? configured = mounts.FirstOrDefault(mount =>
                    ContainerMountParser.MountTargetsEqual(mount.Target, volume.Target));
                List<string> existingBinds = binds.Where(bind => LegacyMountHasTarget(bind, volume.Target)).ToList();
                if (!string.IsNullOrWhiteSpace(configured?.Source) ||
                    existingBinds.Any(bind => !string.IsNullOrWhiteSpace(ContainerMountParser.ParseLegacy(bind).Source)))
                    continue;
                if (configured == null)
                    mounts.Add(ToDockerVolumeMount(volume));
                else
                    configured.Source = volume.Source;
                binds.RemoveAll(existingBinds.Contains);
            }
            config.Binds = binds;
            config.Mounts = mounts;

            return (
                binds.Where(bind => !change.Removed.Any(old => LegacyMountHasTarget(bind, old.Target))).ToList(),
                mounts.Where(mount => !change.Removed.Any(old =>
                        ContainerMountParser.MountTargetsEqual(mount.Target, old.Target)))
                    .Concat(change.Added.Select(ToDockerVolumeMount)).ToList());
        }

        private static Mount ToDockerVolumeMount(ContainerMountSpec volume) => new()
        {
            Type = "volume",
            Source = volume.Source,
            Target = volume.Target,
            ReadOnly = volume.ReadOnly,
            VolumeOptions = new VolumeOptions { NoCopy = volume.VolumeNoCopy }
        };

        private static bool LegacyMountHasTarget(string bind, string target)
        {
            try { return ContainerMountParser.MountTargetsEqual(ContainerMountParser.ParseLegacy(bind).Target, target); }
            catch (FormatException) { return false; }
        }

        private static async Task<MutationResult> DeleteAsync(
            SheetViewModel sheet,
            DiagramSyncPlanItem planItem,
            CancellationToken cancellationToken)
        {
            IDockerService service = sheet.DockerService;
            string id = planItem.RuntimeResourceId;
            if (string.IsNullOrWhiteSpace(id))
                throw new InvalidOperationException("삭제 대상의 검증된 Docker ID가 없습니다.");
            await EnsureManagedOwnershipAsync(
                sheet,
                planItem,
                id,
                cancellationToken);

            switch (planItem.ResourceKind)
            {
                case RuntimeResourceKind.DockerContainer:
                    await service.RemoveContainerAsync(id, cancellationToken);
                    break;
                case RuntimeResourceKind.DockerVolume:
                    await service.RemoveVolumeAsync(
                        id,
                        force: false,
                        cancellationToken: cancellationToken);
                    break;
                case RuntimeResourceKind.DockerNetwork:
                case RuntimeResourceKind.SwarmOverlayNetwork:
                    await service.RemoveNetworkAsync(id, cancellationToken);
                    break;
                case RuntimeResourceKind.SwarmService:
                    object raw = await service.InspectSwarmServiceRawAsync(id);
                    SwarmServiceEditSnapshot snapshot = SwarmServiceSpecReader.Read(raw);
                    string currentVersion = snapshot.Version.ToString(
                        System.Globalization.CultureInfo.InvariantCulture);
                    if (!string.Equals(snapshot.ServiceId, id, StringComparison.OrdinalIgnoreCase) ||
                        string.IsNullOrWhiteSpace(planItem.RuntimeVersionToken) ||
                        !string.Equals(currentVersion, planItem.RuntimeVersionToken, StringComparison.Ordinal))
                    {
                        throw new InvalidOperationException(
                            "Swarm service가 계획 확인 후 변경되어 삭제를 중단했습니다.");
                    }
                    cancellationToken.ThrowIfCancellationRequested();
                    await service.RemoveSwarmServiceAsync(id);
                    break;
                case RuntimeResourceKind.SwarmSecret:
                case RuntimeResourceKind.SwarmConfig:
                    if (service is not ISwarmDataResourceMutationService dataMutationService)
                        throw new NotSupportedException("현재 Swarm 연결은 Secret/Config 삭제를 지원하지 않습니다.");
                    await dataMutationService.RemoveSwarmDataResourceAsync(
                        planItem.ResourceKind == RuntimeResourceKind.SwarmSecret
                            ? SwarmDataResourceKind.Secret
                            : SwarmDataResourceKind.Config,
                        id,
                        cancellationToken);
                    break;
                default:
                    throw new NotSupportedException($"{planItem.ResourceKindText} 삭제를 지원하지 않습니다.");
            }

            return new MutationResult(id, $"'{planItem.ResourceName}'을(를) Docker에서 삭제했습니다.");
        }

        private static async Task<string?> PreflightDeletionBatchAsync(
            SheetViewModel sheet,
            IEnumerable<DiagramSyncPlanItem> workItems,
            CancellationToken cancellationToken)
        {
            DiagramSyncPlanItem[] deletions = workItems
                .Where(item => item.Action == DiagramSyncPlanAction.Delete).ToArray();
            HashSet<string> removingContainers = deletions
                .Where(item => item.ResourceKind == RuntimeResourceKind.DockerContainer)
                .Select(item => item.RuntimeResourceId)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (DiagramSyncPlanItem planItem in deletions)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string id = planItem.RuntimeResourceId;
                if (string.IsNullOrWhiteSpace(id))
                    return $"'{planItem.ResourceName}' 삭제 대상의 검증된 Docker ID가 없습니다.";

                try
                {
                    await EnsureManagedOwnershipAsync(
                        sheet,
                        planItem,
                        id,
                        cancellationToken);

                    switch (planItem.ResourceKind)
                    {
                        case RuntimeResourceKind.DockerVolume:
                            List<VolumeUsageInfo> usage = await sheet.DockerService.GetVolumeUsageDetailsAsync(
                                id,
                                cancellationToken);
                            string[] users = usage.Where(user => !removingContainers.Contains(user.ContainerId))
                                .Select(user => user.ContainerName).Distinct(StringComparer.Ordinal).ToArray();
                            if (users.Length > 0)
                            {
                                return $"'{planItem.ResourceName}' 볼륨을 사용하는 컨테이너가 있어 삭제 계획을 실행하지 않았습니다: " +
                                       string.Join(", ", users);
                            }
                            break;

                        case RuntimeResourceKind.DockerNetwork:
                        case RuntimeResourceKind.SwarmOverlayNetwork:
                            NetworkResponse network = await sheet.DockerService.InspectNetworkAsync(
                                id,
                                cancellationToken);
                            int connectedContainers = network.Containers?.Keys.Count(
                                containerId => !removingContainers.Contains(containerId)) ?? 0;
                            if (connectedContainers > 0)
                            {
                                return $"'{planItem.ResourceName}' 네트워크에 {connectedContainers}개 컨테이너가 연결되어 있어 삭제 계획을 실행하지 않았습니다.";
                            }
                            break;

                        case RuntimeResourceKind.SwarmService:
                            object raw = await sheet.DockerService.InspectSwarmServiceRawAsync(id);
                            SwarmServiceEditSnapshot snapshot = SwarmServiceSpecReader.Read(raw);
                            string currentVersion = snapshot.Version.ToString(
                                System.Globalization.CultureInfo.InvariantCulture);
                            if (!string.Equals(snapshot.ServiceId, id, StringComparison.OrdinalIgnoreCase) ||
                                string.IsNullOrWhiteSpace(planItem.RuntimeVersionToken) ||
                                !string.Equals(
                                    currentVersion,
                                    planItem.RuntimeVersionToken,
                                    StringComparison.Ordinal))
                            {
                                return $"'{planItem.ResourceName}' Swarm service가 계획 확인 후 변경되어 전체 삭제 계획을 중단했습니다.";
                            }
                            break;
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    return $"'{planItem.ResourceName}' 삭제 사전 점검에 실패하여 Docker를 변경하지 않았습니다: {ex.GetBaseException().Message}";
                }
            }

            return null;
        }

        private static async Task<MutationResult> CreateContainerAsync(
            SheetViewModel sheet,
            NodeViewModel node,
            DiagramSyncPlanItem planItem,
            IProgress<DiagramSyncExecutionProgress>? progress,
            int completedCount,
            int totalCount,
            CancellationToken cancellationToken)
        {
            IDockerService service = sheet.DockerService;
            List<ContainerMountSpec> mounts = DockerGroupConnections.ResolveRuntimeMounts(
                sheet, node, out var appliedGroupMounts);
            (string image, string tag) = DockerImageReferenceParser.Split(node.ImageName, "latest");
            if (string.IsNullOrWhiteSpace(image))
                throw new InvalidOperationException($"'{node.Name}' 컨테이너의 이미지가 비어 있습니다.");

            try
            {
                progress?.Report(new DiagramSyncExecutionProgress(
                    completedCount,
                    totalCount,
                    node.Name,
                    $"이미지 다운로드: {image}:{tag}"));
                await service.PullImageAsync(image, tag, cancellationToken: cancellationToken);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception pullError)
            {
                List<DockerImage> localImages = await service.GetImagesAsync();
                bool availableLocally = localImages.Any(candidate =>
                    string.Equals(candidate.Repository, image, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(candidate.Tag, tag, StringComparison.OrdinalIgnoreCase));
                if (!availableLocally)
                {
                    throw new InvalidOperationException(
                        $"이미지 '{image}:{tag}'를 다운로드할 수 없고 로컬에도 없습니다.",
                        pullError);
                }
            }

            try
            {
                DockerImage? resolvedImage = (await service.GetImagesAsync()).FirstOrDefault(candidate =>
                    string.Equals(candidate.Repository, image, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(candidate.Tag, tag, StringComparison.OrdinalIgnoreCase));
                node.ImageDigest = resolvedImage?.Digest ?? string.Empty;
            }
            catch (Exception digestError)
            {
                AppLog.WarningThrottled(
                    "sync-image-digest",
                    $"이미지 '{image}:{tag}' 다이제스트 확인 실패",
                    digestError);
            }

            GroupViewModel[] networks = sheet.Groups
                .Where(group => group.Type == GroupType.Network &&
                                group.ResourceKind != RuntimeResourceKind.SwarmOverlayNetwork &&
                                group.ContainedNodes.Contains(node))
                .OrderBy(group => group.Title, StringComparer.CurrentCultureIgnoreCase)
                .ToArray();
            GroupViewModel? primary = SelectPrimaryContainerNetwork(networks, node.ContainerNetworkMode);
            string primaryNetwork = primary != null
                ? RequireDockerNetworkId(primary)
                : await ResolveStandaloneNetworkModeAsync(service, node.ContainerNetworkMode, cancellationToken);
            var labels = ManagedLabels(sheet, planItem);
            progress?.Report(new DiagramSyncExecutionProgress(
                completedCount,
                totalCount,
                node.Name,
                networks.Length == 0
                    ? $"컨테이너 실행: {node.Name}"
                    : $"컨테이너 실행 및 네트워크 연결: {node.Name}"));
            string containerId = await service.CreateAndStartContainerAsync(
                node.Name,
                image,
                tag,
                node.PortBindings?.ToList() ?? [],
                node.EnvironmentVariables?.ToList() ?? [],
                mounts,
                string.IsNullOrWhiteSpace(node.RestartPolicy) ? "no" : node.RestartPolicy,
                node.ContainerMemoryMb,
                node.ContainerCpuCount,
                command: node.ContainerCommand,
                tty: node.ContainerTty,
                networkName: primaryNetwork,
                labels: labels,
                cancellationToken: cancellationToken,
                primaryNetworkOptions: primary == null ? null : node.GetNetworkOptions(primary));

            try
            {
                foreach (GroupViewModel network in networks.Where(network => network != primary))
                {
                    progress?.Report(new DiagramSyncExecutionProgress(
                        completedCount,
                        totalCount,
                        node.Name,
                        $"추가 네트워크 연결: {network.DockerNetworkName}"));
                    await service.ConnectNetworkAsync(
                        RequireDockerNetworkId(network),
                        containerId,
                        node.GetNetworkOptions(network),
                        cancellationToken);
                }
            }
            catch (Exception connectionError)
            {
                try
                {
                    await service.RemoveContainerAsync(containerId, CancellationToken.None);
                }
                catch (Exception cleanupError)
                {
                    string cleanupMessage =
                        $"추가 네트워크 연결 실패 후 생성된 컨테이너를 정리하지 못했습니다: {cleanupError.GetBaseException().Message}";
                    ResidualCleanupTarget? target = CreateResidualCleanupTarget(
                        sheet,
                        planItem,
                        containerId,
                        cleanupMessage);
                    ResidualCleanupOperation? cleanupOperation = target == null
                        ? null
                        : CreateResidualCleanupOperation(
                            sheet,
                            [target],
                            $"'{node.Name}' 컨테이너 생성 실패 후 잔여 리소스 정리",
                            cleanupMessage);
                    throw new ContainerSynchronizationMutationException(
                        $"컨테이너는 생성됐지만 추가 네트워크 연결과 자동 정리에 실패했습니다. {connectionError.GetBaseException().Message}",
                        containerId,
                        cleanupOperation,
                        connectionError);
                }
                throw;
            }

            node.ContainerId = containerId;
            node.ApplyRuntimeState(
                RuntimeConnectionState.Connected,
                RuntimeLifecycleState.Running,
                "running");
            return new MutationResult(containerId, $"'{node.Name}' 컨테이너를 생성하고 시작했습니다.",
                AppliedGroupMounts: appliedGroupMounts);
        }

        private async Task<MutationResult> CreateSwarmServiceAsync(
            SheetViewModel sheet,
            NodeViewModel node,
            DiagramSyncPlanItem planItem,
            CancellationToken cancellationToken)
        {
            if (sheet.DockerService is not ISwarmServiceMutationService mutationService)
                throw new NotSupportedException("현재 Swarm 연결은 service 생성을 지원하지 않습니다.");

            SwarmServiceCreateOptions? design = SwarmServiceDesignSerializer.Deserialize(
                node.SwarmServiceDesignJson);
            SwarmServiceSpecOptions spec = BuildSwarmServiceSpec(sheet, node, baseline: null);
            await ValidateSwarmIngressAsync(sheet, spec, cancellationToken);
            SwarmReferences references = BuildSwarmReferences(sheet, node);
            var options = new SwarmServiceCreateOptions
            {
                Spec = spec,
                PlacementConstraints = design?.PlacementConstraints ?? Array.Empty<string>(),
                Secrets = references.ApplySecrets
                    ? references.Secrets
                    : design?.Secrets ?? Array.Empty<SwarmServiceResourceReferenceOptions>(),
                Configs = references.ApplyConfigs
                    ? references.Configs
                    : design?.Configs ?? Array.Empty<SwarmServiceResourceReferenceOptions>()
            };
            SwarmServiceMutationResult result = await mutationService.CreateSwarmServiceAsync(
                options,
                cancellationToken);
            ApplySwarmNodeSummary(node, spec, result.ServiceId);
            string warning = result.Warnings.Count == 0
                ? string.Empty
                : $" 경고: {string.Join(" / ", result.Warnings)}";
            return new MutationResult(
                result.ServiceId,
                $"'{node.Name}' Swarm 서비스를 생성했습니다.{warning}");
        }

        private static SwarmServiceSpecOptions BuildSwarmServiceSpec(
            SheetViewModel sheet,
            NodeViewModel node,
            SwarmServiceSpecOptions? baseline)
        {
            SwarmServiceCreateOptions? design = SwarmServiceDesignSerializer.Deserialize(
                node.SwarmServiceDesignJson);
            SwarmServiceSpecOptions source = design?.Spec ?? baseline ?? new SwarmServiceSpecOptions();
            bool global = node.SwarmMode.Equals("global", StringComparison.OrdinalIgnoreCase);
            var labels = new Dictionary<string, string>(source.Labels)
            {
                ["com.dockerdiagram.managed"] = "true",
                ["com.dockerdiagram.sheet"] = sheet.SheetId,
                ["com.dockerdiagram.binding"] = node.SyncBindingId
            };
            var edited = new SwarmServiceSpecOptions
            {
                Name = node.Name.Trim(),
                Image = node.ImageName.Trim(),
                Mode = global ? SwarmServiceModeKind.Global : SwarmServiceModeKind.Replicated,
                Replicas = global ? null : node.TargetSwarmReplicas,
                Command = source.Command,
                Arguments = source.Arguments,
                EnvironmentVariables = node.EnvironmentVariables?.ToArray() ?? [],
                Labels = labels,
                PublishedPorts = source.PublishedPorts,
                Mounts = source.Mounts,
                Networks = source.Networks,
                RestartPolicy = new SwarmRestartPolicyOptions
                {
                    Condition = ParseSwarmRestartCondition(node.RestartPolicy),
                    Delay = source.RestartPolicy.Delay,
                    MaxAttempts = source.RestartPolicy.MaxAttempts,
                    Window = source.RestartPolicy.Window
                },
                UpdatePolicy = source.UpdatePolicy,
                RollbackPolicy = source.RollbackPolicy
            };

            ConnectorViewModel[] related = sheet.Connectors
                .Where(connector => ReferenceEquals(connector.Source, node) ||
                                    ReferenceEquals(connector.Target, node))
                .ToArray();
            ConnectorViewModel[] ports = related
                .Where(connector => connector.RelationType == RelationType.SwarmPublishedPort)
                .ToArray();
            ConnectorViewModel[] mounts = related
                .Where(connector => connector.RelationType == RelationType.VolumeMount)
                .ToArray();
            GroupViewModel[] overlayGroups = sheet.Groups
                .Where(group => group.ResourceKind == RuntimeResourceKind.SwarmOverlayNetwork &&
                                group.ContainedNodes.Contains(node))
                .ToArray();
            var topology = new SwarmDiagramTopologyInput
            {
                HasDiagramPublishedPorts = (design == null && baseline == null) ||
                                           node.SwarmDiagramManagesPublishedPorts ||
                                           ports.Length > 0,
                PublishedPorts = ports.Select(connector => connector.GetSwarmPublishedPortOptions()).ToArray(),
                HasDiagramMounts = (design == null && baseline == null) ||
                                   node.SwarmDiagramManagesMounts ||
                                   mounts.Length > 0,
                Mounts = mounts.Select(connector => BuildSwarmMount(connector, node)).ToArray(),
                HasDiagramNetworks = (design == null && baseline == null) ||
                                     node.SwarmDiagramManagesNetworks ||
                                     overlayGroups.Length > 0,
                Networks = overlayGroups.Select(group => new SwarmNetworkAttachmentOptions(
                    RequireDockerNetworkId(group))).ToArray()
            };
            SwarmServiceSpecOptions compiled = SwarmDiagramTopologyCompiler.Apply(edited, topology);
            return baseline == null
                ? compiled
                : SwarmServiceEditFormatter.PreserveHiddenSettings(baseline, compiled);
        }

        private static SwarmMountOptions BuildSwarmMount(
            ConnectorViewModel connector,
            NodeViewModel serviceNode)
        {
            NodeViewModel? volume = ReferenceEquals(connector.Source, serviceNode)
                ? connector.Target as NodeViewModel
                : connector.Source as NodeViewModel;
            if (volume?.ResourceKind != RuntimeResourceKind.SwarmVolume)
                throw new InvalidOperationException("Swarm volume mount 연결의 볼륨 노드가 올바르지 않습니다.");
            if (string.IsNullOrWhiteSpace(connector.MountPath))
                throw new InvalidOperationException($"'{volume.Name}' 볼륨의 mount target이 비어 있습니다.");

            return new SwarmMountOptions(
                SwarmMountKind.Volume,
                volume.EffectiveVolumeName,
                connector.MountPath.Trim(),
                connector.MountReadOnly,
                string.IsNullOrWhiteSpace(volume.Driver) ? "local" : volume.Driver,
                new Dictionary<string, string>(volume.VolumeDriverOptions),
                new Dictionary<string, string>(volume.VolumeLabels));
        }

        private static SwarmReferences BuildSwarmReferences(
            SheetViewModel sheet,
            NodeViewModel serviceNode)
        {
            ConnectorViewModel[] related = sheet.Connectors
                .Where(connector => ReferenceEquals(connector.Source, serviceNode) ||
                                    ReferenceEquals(connector.Target, serviceNode))
                .ToArray();
            List<SwarmServiceResourceReferenceOptions> secrets = BuildSwarmReferences(
                related,
                serviceNode,
                RelationType.SwarmSecretReference,
                RuntimeResourceKind.SwarmSecret);
            List<SwarmServiceResourceReferenceOptions> configs = BuildSwarmReferences(
                related,
                serviceNode,
                RelationType.SwarmConfigReference,
                RuntimeResourceKind.SwarmConfig);
            return new SwarmReferences(
                serviceNode.SwarmDiagramManagesSecrets ||
                related.Any(connector => connector.RelationType == RelationType.SwarmSecretReference),
                secrets,
                serviceNode.SwarmDiagramManagesConfigs ||
                related.Any(connector => connector.RelationType == RelationType.SwarmConfigReference),
                configs);
        }

        private static List<SwarmServiceResourceReferenceOptions> BuildSwarmReferences(
            IEnumerable<ConnectorViewModel> connectors,
            NodeViewModel serviceNode,
            RelationType relationType,
            RuntimeResourceKind expectedKind)
        {
            var result = new List<SwarmServiceResourceReferenceOptions>();
            foreach (ConnectorViewModel connector in connectors.Where(candidate =>
                         candidate.RelationType == relationType))
            {
                NodeViewModel? resource = ReferenceEquals(connector.Source, serviceNode)
                    ? connector.Target as NodeViewModel
                    : connector.Source as NodeViewModel;
                if (resource?.ResourceKind != expectedKind)
                    throw new InvalidOperationException("Swarm Secret/Config 참조 대상의 종류가 올바르지 않습니다.");
                string resourceId = !string.IsNullOrWhiteSpace(resource.RuntimeResourceId)
                    ? resource.RuntimeResourceId
                    : resource.ContainerId;
                if (string.IsNullOrWhiteSpace(resourceId))
                    throw new InvalidOperationException($"'{resource.Name}'의 Swarm ID가 없습니다.");
                result.Add(connector.GetSwarmResourceReferenceOptions(resourceId, resource.Name));
            }
            return result;
        }

        private async Task ValidateSwarmIngressAsync(
            SheetViewModel sheet,
            SwarmServiceSpecOptions spec,
            CancellationToken cancellationToken)
        {
            if (!SwarmIngressNetworkSupport.RequiresIngress(spec))
                return;
            List<DockerNetworkGroup> networks = await sheet.DockerService.GetNetworksAsync(cancellationToken);
            if (SwarmIngressNetworkSupport.HasIngressNetwork(networks))
                return;

            if (_dialogService == null || !_dialogService.ShowConfirm(
                    "이 계획은 ingress publish mode를 사용하지만 Docker가 관리하는 ingress 네트워크가 없습니다.\n\n" +
                    "지금 routing mesh용 ingress 네트워크를 다시 생성한 뒤 계획 적용을 계속할까요?",
                    "Repair Swarm Ingress"))
            {
                throw new InvalidOperationException(
                    "ingress 네트워크가 없어 동기화를 중단했습니다. 포트 publish mode를 Host로 변경하거나 ingress 복구를 승인하세요.");
            }

            await sheet.DockerService.CreateNetworkAsync(
                new NetworkCreateOptions
                {
                    Name = "ingress",
                    Driver = "overlay",
                    Ingress = true
                },
                cancellationToken);
            networks = await sheet.DockerService.GetNetworksAsync(cancellationToken);
            if (!SwarmIngressNetworkSupport.HasIngressNetwork(networks))
                throw new InvalidOperationException("Docker API가 ingress 네트워크 생성을 완료하지 못했습니다.");

            _dialogService.ShowInfo(
                "Swarm routing mesh용 ingress 네트워크를 복구했습니다. 동기화 계획 적용을 계속합니다.",
                "Ingress Repaired");
        }

        private static void ApplySwarmNodeSummary(
            NodeViewModel node,
            SwarmServiceSpecOptions spec,
            string serviceId)
        {
            node.ContainerId = serviceId;
            node.Name = spec.Name;
            node.ImageName = spec.Image;
            node.SwarmMode = SwarmServiceNodeProjection.ModeText(spec);
            node.SwarmDesiredReplicas = spec.Replicas ?? 0;
            node.TargetSwarmReplicas = spec.Replicas ?? 0;
            node.PortBindings = SwarmServiceNodeProjection.PortBindings(spec);
            node.PortInfo = SwarmServiceNodeProjection.InitialSummary(spec);
            node.EnvironmentVariables = spec.EnvironmentVariables.ToList();
            node.RestartPolicy = SwarmServiceNodeProjection.RestartText(spec.RestartPolicy);
            bool shouldRun = spec.Mode == SwarmServiceModeKind.Global || (spec.Replicas ?? 0) > 0;
            node.ApplyRuntimeState(
                RuntimeConnectionState.Connected,
                shouldRun ? RuntimeLifecycleState.Running : RuntimeLifecycleState.Stopped,
                SwarmServiceNodeProjection.InitialSummary(spec));
        }

        private static NetworkCreateOptions BuildNetworkOptions(
            GroupViewModel group,
            SheetViewModel sheet,
            DiagramSyncPlanItem planItem)
        {
            var labels = new Dictionary<string, string>(group.Labels);
            AddManagedLabels(labels, sheet, planItem);
            return new NetworkCreateOptions
            {
                Name = group.DockerNetworkName,
                Driver = planItem.ResourceKind == RuntimeResourceKind.SwarmOverlayNetwork
                    ? "overlay"
                    : string.IsNullOrWhiteSpace(group.Driver) ? "bridge" : group.Driver,
                Subnet = group.Subnet,
                Gateway = group.Gateway,
                IpRange = group.IpRange,
                Internal = group.Internal,
                Attachable = planItem.ResourceKind == RuntimeResourceKind.SwarmOverlayNetwork || group.Attachable,
                EnableIPv6 = group.EnableIPv6,
                Labels = labels,
                DriverOptions = new Dictionary<string, string>(group.DriverOptions),
                AuxAddresses = new Dictionary<string, string>(group.AuxAddresses)
            };
        }

        private static VolumeCreateOptions BuildVolumeOptions(
            NodeViewModel node,
            SheetViewModel sheet,
            DiagramSyncPlanItem planItem)
        {
            var labels = new Dictionary<string, string>(node.VolumeLabels);
            AddManagedLabels(labels, sheet, planItem);
            return new VolumeCreateOptions
            {
                Name = node.Name,
                DockerVolumeName = node.EffectiveVolumeName,
                Driver = string.IsNullOrWhiteSpace(node.Driver) || node.Driver == "-"
                    ? "local"
                    : node.Driver,
                Labels = labels,
                DriverOptions = new Dictionary<string, string>(node.VolumeDriverOptions)
            };
        }

        private static Dictionary<string, string> ManagedLabels(
            SheetViewModel sheet,
            DiagramSyncPlanItem planItem)
        {
            var labels = new Dictionary<string, string>();
            AddManagedLabels(labels, sheet, planItem);
            return labels;
        }

        private static void AddManagedLabels(
            Dictionary<string, string> labels,
            SheetViewModel sheet,
            DiagramSyncPlanItem planItem)
        {
            labels["com.dockerdiagram.managed"] = "true";
            labels["com.dockerdiagram.sheet"] = sheet.SheetId;
            labels["com.dockerdiagram.binding"] = planItem.BindingId;
        }

        private static string MakeSafeSnapshotTag(string resourceName)
        {
            string normalized = new string((resourceName ?? string.Empty)
                .Trim()
                .ToLowerInvariant()
                .Select(character =>
                    character is >= 'a' and <= 'z' or >= '0' and <= '9'
                        ? character
                        : '-')
                .ToArray())
                .Trim('-');
            if (string.IsNullOrWhiteSpace(normalized))
                normalized = "container";
            return normalized.Length <= 40 ? normalized : normalized[..40];
        }

        private static SwarmRestartCondition ParseSwarmRestartCondition(string value) =>
            value?.Trim().ToLowerInvariant() switch
            {
                "none" or "no" => SwarmRestartCondition.None,
                "on-failure" or "onfailure" => SwarmRestartCondition.OnFailure,
                _ => SwarmRestartCondition.Any
            };

        private static string RequireDockerNetworkId(GroupViewModel group) =>
            !string.IsNullOrWhiteSpace(group.DockerNetworkId)
                ? group.DockerNetworkId
                : throw new InvalidOperationException($"'{group.Title}' 네트워크의 Docker ID가 없습니다.");

        internal static GroupViewModel? SelectPrimaryContainerNetwork(
            IReadOnlyList<GroupViewModel> networks, string mode)
        {
            if (string.Equals(mode, DockerNetworkSafety.Bridge, StringComparison.OrdinalIgnoreCase))
                return null;
            if (string.IsNullOrWhiteSpace(mode))
                return networks.FirstOrDefault();

            return networks.FirstOrDefault(group =>
                string.Equals(group.DockerNetworkId, mode, StringComparison.OrdinalIgnoreCase))
                ?? networks.FirstOrDefault(group => string.Equals(group.NetworkOptionsKey, mode, StringComparison.Ordinal))
                ?? networks.FirstOrDefault(group => string.Equals(group.DockerNetworkName, mode, StringComparison.Ordinal))
                ?? networks.FirstOrDefault();
        }

        private static async Task<string> ResolveStandaloneNetworkModeAsync(
            IDockerService service, string mode, CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(mode) || mode == "default" || DockerNetworkSafety.IsBuiltInContainerNetwork(mode))
                return mode;
            const string containerPrefix = "container:";
            if (mode.StartsWith(containerPrefix, StringComparison.Ordinal))
            {
                string id = mode[containerPrefix.Length..];
                if ((await service.GetContainersAsync(cancellationToken)).Any(container =>
                        string.Equals(container.Id, id, StringComparison.OrdinalIgnoreCase)))
                    return mode;
            }
            else if ((await service.GetNetworksAsync(cancellationToken)).Any(network =>
                         string.Equals(network.Id, mode, StringComparison.OrdinalIgnoreCase)))
            {
                return mode;
            }
            throw new InvalidOperationException($"'{mode}'에 해당하는 Docker ID를 확인할 수 없습니다.");
        }

        private static T RequireItem<T>(
            ConnectableItemViewModel? item,
            DiagramSyncPlanItem planItem)
            where T : ConnectableItemViewModel => item as T
            ?? throw new InvalidOperationException(
                $"'{planItem.ResourceName}'의 로컬 설계 요소를 찾지 못했습니다.");

        private static void CompleteBinding(
            DiagramResourceBinding binding,
            ConnectableItemViewModel? item,
            DiagramSyncPlanItem planItem,
            string runtimeResourceId,
            string appliedRuntimeVersionToken)
        {
            DateTime verifiedAtUtc = DateTime.UtcNow;
            binding.SyncState = DiagramResourceSyncState.Synchronized;
            binding.RuntimeResourceId = runtimeResourceId;
            if (binding.Ownership == DiagramResourceOwnership.ExternalReference)
                binding.ExternalReference = runtimeResourceId;
            binding.RuntimeResourceName = planItem.ResourceName;
            if (item is NodeViewModel imageNode &&
                planItem.ResourceKind is RuntimeResourceKind.DockerContainer or RuntimeResourceKind.SwarmService)
            {
                binding.ImageReference = imageNode.ImageName;
                binding.ImageDigest = imageNode.ImageDigest;
            }
            binding.LastAppliedFingerprint = planItem.DesiredFingerprint;
            binding.LastObservedRuntimeVersionToken = appliedRuntimeVersionToken;
            binding.LastVerifiedAtUtc = verifiedAtUtc;
            binding.HasEverApplied = true;
            binding.LastError = string.Empty;

            if (item == null)
                return;
            item.ResourceOwnership = binding.Ownership;
            item.ResourceSyncState = DiagramResourceSyncState.Synchronized;
            item.RuntimeResourceId = runtimeResourceId;
            item.LastAppliedFingerprint = planItem.DesiredFingerprint;
            item.LastSyncVerifiedAtUtc = verifiedAtUtc;
            item.HasEverApplied = true;
            item.LastSyncError = string.Empty;
            item.BindingState = RuntimeBindingState.Bound;

            if (item is NodeViewModel node)
            {
                if (planItem.ResourceKind is RuntimeResourceKind.DockerContainer or RuntimeResourceKind.SwarmService)
                    node.ContainerId = runtimeResourceId;
                node.SetDockerConnection(true);
            }
            else if (item is GroupViewModel group)
            {
                group.IsDockerConnected = true;
            }
        }

        private static async Task<string> TryReadAppliedRuntimeVersionTokenAsync(
            IDockerService service,
            RuntimeResourceKind kind,
            string runtimeResourceId)
        {
            if (string.IsNullOrWhiteSpace(runtimeResourceId))
                return string.Empty;

            try
            {
                switch (kind)
                {
                    case RuntimeResourceKind.DockerContainer:
                        ContainerInspectResponse inspect = await service.InspectContainerAsync(
                            runtimeResourceId,
                            CancellationToken.None);
                        return DiagramSynchronizationPlanner.CreateContainerRuntimeVersion(inspect);
                    case RuntimeResourceKind.SwarmService:
                        object raw = await service.InspectSwarmServiceRawAsync(runtimeResourceId);
                        return SwarmServiceSpecReader.Read(raw).Version.ToString(
                            System.Globalization.CultureInfo.InvariantCulture);
                    default:
                        return string.Empty;
                }
            }
            catch (Exception ex)
            {
                // 적용 직후 기준을 확보하지 못했는데 빈 값으로 저장하면 다음 비교에서
                // 외부 변경을 정상 상태로 오인할 수 있다. 명시적 미검증 토큰을 남겨
                // 다음 비교가 반드시 충돌로 멈추도록 한다.
                AppLog.WarningThrottled(
                    $"sync-applied-version-{kind}",
                    $"적용된 {kind} 버전 기준 확인 실패",
                    ex.GetBaseException());
                return $"unverified:{kind}";
            }
        }

        private static void RestorePendingState(
            DiagramResourceBinding binding,
            ConnectableItemViewModel? item,
            DiagramSyncPlanAction action)
        {
            DiagramResourceSyncState state = action switch
            {
                DiagramSyncPlanAction.Create => DiagramResourceSyncState.CreatePending,
                DiagramSyncPlanAction.Update => DiagramResourceSyncState.UpdatePending,
                DiagramSyncPlanAction.Delete => DiagramResourceSyncState.DeletePending,
                _ => DiagramResourceSyncState.Failed
            };
            binding.SyncState = state;
            if (item != null)
                item.ResourceSyncState = state;
        }

        private static void ReconcileNoChangeItems(
            SheetViewModel sheet,
            DiagramSyncPlan plan,
            Dictionary<string, ConnectableItemViewModel> itemsByBinding,
            Dictionary<string, DiagramResourceBinding> bindingsById)
        {
            DateTime verifiedAtUtc = DateTime.UtcNow;
            foreach (DiagramSyncPlanItem planItem in plan.Items.Where(item =>
                         item.Action == DiagramSyncPlanAction.NoChange))
            {
                if (!bindingsById.TryGetValue(planItem.BindingId, out DiagramResourceBinding? binding))
                    continue;

                if (binding.SyncState == DiagramResourceSyncState.DeletePending)
                {
                    sheet.ResourceBindings.Remove(binding);
                    continue;
                }

                binding.RuntimeResourceId = planItem.RuntimeResourceId;
                binding.LastVerifiedAtUtc = verifiedAtUtc;
                binding.LastError = string.Empty;
                if (!string.IsNullOrWhiteSpace(planItem.RuntimeVersionToken))
                    binding.LastObservedRuntimeVersionToken = planItem.RuntimeVersionToken;
                if (binding.Ownership != DiagramResourceOwnership.LocalOnly)
                    binding.SyncState = DiagramResourceSyncState.Synchronized;

                if (!itemsByBinding.TryGetValue(planItem.BindingId, out ConnectableItemViewModel? item))
                    continue;
                item.RuntimeResourceId = planItem.RuntimeResourceId;
                item.LastSyncVerifiedAtUtc = verifiedAtUtc;
                item.LastSyncError = string.Empty;
                if (item.ResourceOwnership != DiagramResourceOwnership.LocalOnly)
                    item.ResourceSyncState = DiagramResourceSyncState.Synchronized;
                if (item.ResourceOwnership != DiagramResourceOwnership.LocalOnly)
                    item.BindingState = RuntimeBindingState.Bound;
                if (item is NodeViewModel node)
                {
                    if (planItem.ResourceKind is RuntimeResourceKind.DockerContainer or RuntimeResourceKind.SwarmService)
                        node.ContainerId = planItem.RuntimeResourceId;
                    node.SetDockerConnection(true);
                }
                else if (item is GroupViewModel group)
                {
                    group.IsDockerConnected = true;
                }
            }
        }

        private static void ClearPreviousIssues(
            SheetViewModel sheet,
            IEnumerable<DiagramSyncPlanItem> items)
        {
            HashSet<string> bindingIds = items
                .Select(item => item.BindingId)
                .ToHashSet(StringComparer.Ordinal);
            foreach (DiagramSyncIssue issue in sheet.SyncIssues
                         .Where(issue => bindingIds.Contains(issue.BindingId))
                         .ToList())
            {
                sheet.SyncIssues.Remove(issue);
            }
        }

        private static async Task<ResidualCleanupOperation?> RollbackCreatedResourcesAsync(
            SheetViewModel sheet,
            IReadOnlyList<DiagramSyncPlanItem> workItems,
            List<DiagramSyncExecutionItemResult> results,
            Dictionary<string, ConnectableItemViewModel> itemsByBinding,
            Dictionary<string, DiagramResourceBinding> bindingsById,
            IProgress<DiagramSyncExecutionProgress>? progress)
        {
            DiagramSyncPlanItem[] createdItems = workItems
                .Where(item => item.Action == DiagramSyncPlanAction.Create &&
                               results.Any(result =>
                                   result.BindingId == item.BindingId &&
                                   result.Status == DiagramSyncExecutionStatus.Succeeded))
                .OrderByDescending(ActionExecutionOrder)
                .ToArray();
            if (createdItems.Length == 0)
                return null;

            var residualTargets = new List<ResidualCleanupTarget>();
            for (int index = 0; index < createdItems.Length; index++)
            {
                DiagramSyncPlanItem planItem = createdItems[index];
                DiagramSyncExecutionItemResult succeeded = results.Last(result =>
                    result.BindingId == planItem.BindingId &&
                    result.Status == DiagramSyncExecutionStatus.Succeeded);
                string runtimeId = succeeded.RuntimeResourceId;
                string? volumeVersion = planItem.ResourceKind == RuntimeResourceKind.DockerVolume
                    ? (itemsByBinding.GetValueOrDefault(planItem.BindingId) as NodeViewModel)?.VolumeRuntimeVersion ?? string.Empty
                    : null;
                progress?.Report(new DiagramSyncExecutionProgress(
                    index,
                    createdItems.Length,
                    planItem.ResourceName,
                    $"실패 복구: '{planItem.ResourceName}' 정리 중"));

                try
                {
                    await EnsureManagedOwnershipAsync(sheet, planItem, runtimeId, createdVolumeVersion: volumeVersion);
                    await RemoveCreatedResourceAsync(sheet.DockerService, planItem, runtimeId);
                    if (bindingsById.TryGetValue(planItem.BindingId, out DiagramResourceBinding? binding))
                    {
                        itemsByBinding.TryGetValue(
                            planItem.BindingId,
                            out ConnectableItemViewModel? item);
                        ResetCreatedResource(binding, item, planItem);
                    }

                    ReplaceExecutionResult(
                        results,
                        succeeded,
                        Result(
                            planItem,
                            DiagramSyncExecutionStatus.RolledBack,
                            "후속 작업 실패로 이번 실행에서 생성한 리소스를 정리했습니다.",
                            runtimeId));
                }
                catch (Exception cleanupError)
                {
                    string message = cleanupError.GetBaseException().Message;
                    if (bindingsById.TryGetValue(planItem.BindingId, out DiagramResourceBinding? binding))
                    {
                        binding.SyncState = DiagramResourceSyncState.Failed;
                        binding.LastError = message;
                        if (itemsByBinding.TryGetValue(planItem.BindingId, out ConnectableItemViewModel? item))
                        {
                            item.ResourceSyncState = DiagramResourceSyncState.Failed;
                            item.LastSyncError = message;
                        }
                    }

                    ReplaceExecutionResult(
                        results,
                        succeeded,
                        FailedResult(
                            planItem,
                            $"리소스 생성 후 자동 정리에 실패했습니다: {message}"));
                    ResidualCleanupTarget? target = CreateResidualCleanupTarget(
                        sheet,
                        planItem,
                        runtimeId,
                        message,
                        volumeVersion);
                    if (target != null)
                        residualTargets.Add(target);
                }
            }

            if (residualTargets.Count == 0)
                return null;

            return CreateResidualCleanupOperation(
                sheet,
                residualTargets,
                $"'{sheet.Title}' 시트 동기화 실패 후 잔여 리소스 정리",
                "동기화 적용 실패 후 일부 생성 리소스를 자동으로 정리하지 못했습니다.");
        }

        private static async Task<ResidualCleanupOperation?> RollbackUpdatedResourcesAsync(
            SheetViewModel sheet,
            IReadOnlyList<DiagramSyncPlanItem> workItems,
            List<DiagramSyncExecutionItemResult> results,
            Dictionary<string, Func<Task>> rollbacks,
            Dictionary<string, ConnectableItemViewModel> itemsByBinding,
            Dictionary<string, DiagramResourceBinding> bindingsById,
            IProgress<DiagramSyncExecutionProgress>? progress)
        {
            ResidualCleanupOperation? residualCleanup = null;
            DiagramSyncPlanItem[] updatedItems = workItems
                .Where(item => item.Action == DiagramSyncPlanAction.Update &&
                               rollbacks.ContainsKey(item.BindingId) &&
                               results.Any(result =>
                                   result.BindingId == item.BindingId &&
                                   result.Status == DiagramSyncExecutionStatus.Succeeded))
                .Reverse()
                .ToArray();

            for (int index = 0; index < updatedItems.Length; index++)
            {
                DiagramSyncPlanItem planItem = updatedItems[index];
                DiagramSyncExecutionItemResult succeeded = results.Last(result =>
                    result.BindingId == planItem.BindingId &&
                    result.Status == DiagramSyncExecutionStatus.Succeeded);
                progress?.Report(new DiagramSyncExecutionProgress(
                    index,
                    updatedItems.Length,
                    planItem.ResourceName,
                    $"실패 복구: '{planItem.ResourceName}' 이전 설정 복원 중"));

                bindingsById.TryGetValue(planItem.BindingId, out DiagramResourceBinding? binding);
                itemsByBinding.TryGetValue(planItem.BindingId, out ConnectableItemViewModel? item);
                try
                {
                    await rollbacks[planItem.BindingId]();
                    if (binding != null)
                    {
                        binding.SyncState = DiagramResourceSyncState.UpdatePending;
                        if (item is NodeViewModel restoredNode &&
                            !string.IsNullOrWhiteSpace(restoredNode.ContainerId))
                        {
                            binding.RuntimeResourceId = restoredNode.ContainerId;
                            if (binding.Ownership == DiagramResourceOwnership.ExternalReference)
                                binding.ExternalReference = restoredNode.ContainerId;
                            restoredNode.RuntimeResourceId = restoredNode.ContainerId;
                            restoredNode.BindingState = RuntimeBindingState.Bound;
                            restoredNode.SetDockerConnection(true);
                        }
                        binding.LastAppliedFingerprint = planItem.ActualFingerprint;
                        binding.LastObservedRuntimeVersionToken = string.Empty;
                        binding.LastVerifiedAtUtc = null;
                        binding.LastError = string.Empty;
                    }
                    if (item != null)
                    {
                        item.ResourceSyncState = DiagramResourceSyncState.UpdatePending;
                        item.LastAppliedFingerprint = planItem.ActualFingerprint;
                        item.LastSyncVerifiedAtUtc = null;
                        item.LastSyncError = string.Empty;
                    }
                    ReplaceExecutionResult(
                        results,
                        succeeded,
                        Result(
                            planItem,
                            DiagramSyncExecutionStatus.RolledBack,
                            planItem.ResourceKind == RuntimeResourceKind.DockerContainer
                                ? "후속 작업 실패로 교체 전 컨테이너를 복원했습니다."
                                : "후속 작업 실패로 이전 Swarm 서비스 설정을 복원했습니다.",
                            binding?.RuntimeResourceId ?? planItem.RuntimeResourceId));
                }
                catch (ContainerSynchronizationMutationException rollbackError)
                {
                    string message = rollbackError.Message;
                    residualCleanup = MergeResidualCleanupOperations(
                        residualCleanup,
                        rollbackError.CleanupOperation);
                    if (binding != null)
                    {
                        binding.SyncState = DiagramResourceSyncState.UpdatePending;
                        binding.RuntimeResourceId = rollbackError.CurrentRuntimeResourceId;
                        binding.LastError = message;
                    }
                    if (item is NodeViewModel failedNode)
                    {
                        failedNode.ResourceSyncState = DiagramResourceSyncState.UpdatePending;
                        failedNode.ContainerId = rollbackError.CurrentRuntimeResourceId;
                        failedNode.RuntimeResourceId = rollbackError.CurrentRuntimeResourceId;
                        failedNode.BindingState = string.IsNullOrWhiteSpace(rollbackError.CurrentRuntimeResourceId)
                            ? RuntimeBindingState.Missing
                            : RuntimeBindingState.Bound;
                        failedNode.SetDockerConnection(!string.IsNullOrWhiteSpace(rollbackError.CurrentRuntimeResourceId));
                        failedNode.LastSyncError = message;
                    }
                    sheet.SyncIssues.Add(new DiagramSyncIssue
                    {
                        Kind = DiagramSyncIssueKind.Failure,
                        LocalResourceId = planItem.LocalResourceId,
                        BindingId = planItem.BindingId,
                        Message = message,
                        DetectedAtUtc = DateTime.UtcNow
                    });
                    ReplaceExecutionResult(
                        results,
                        succeeded,
                        FailedResult(planItem, message));
                }
                catch (Exception rollbackError)
                {
                    string message = rollbackError.GetBaseException().Message;
                    if (binding != null)
                    {
                        binding.SyncState = DiagramResourceSyncState.UpdatePending;
                        binding.LastError = message;
                    }
                    if (item != null)
                    {
                        item.ResourceSyncState = DiagramResourceSyncState.UpdatePending;
                        item.LastSyncError = message;
                    }
                    sheet.SyncIssues.Add(new DiagramSyncIssue
                    {
                        Kind = DiagramSyncIssueKind.Failure,
                        LocalResourceId = planItem.LocalResourceId,
                        BindingId = planItem.BindingId,
                        Message = planItem.ResourceKind == RuntimeResourceKind.DockerContainer
                            ? $"교체 전 컨테이너 자동 복구 실패: {message}"
                            : $"이전 Swarm 서비스 설정 자동 복구 실패: {message}",
                        DetectedAtUtc = DateTime.UtcNow
                    });
                    ReplaceExecutionResult(
                        results,
                        succeeded,
                        FailedResult(
                            planItem,
                            planItem.ResourceKind == RuntimeResourceKind.DockerContainer
                                ? $"교체 전 컨테이너 자동 복구에 실패했습니다: {message}"
                                : $"이전 Swarm 서비스 설정 자동 복구에 실패했습니다: {message}"));
                }
            }

            return residualCleanup;
        }

        private static ResidualCleanupOperation? CreateFailedDeletionCleanup(
            SheetViewModel sheet,
            IReadOnlyList<DiagramSyncPlanItem> workItems,
            IReadOnlyList<DiagramSyncExecutionItemResult> results)
        {
            var targets = new List<ResidualCleanupTarget>();
            foreach (DiagramSyncExecutionItemResult failed in results.Where(result =>
                         result.Status == DiagramSyncExecutionStatus.Failed &&
                         result.Action == DiagramSyncPlanAction.Delete))
            {
                DiagramSyncPlanItem? planItem = workItems.FirstOrDefault(item =>
                    string.Equals(item.BindingId, failed.BindingId, StringComparison.Ordinal));
                if (planItem == null)
                    continue;
                ResidualCleanupTarget? target = CreateResidualCleanupTarget(
                    sheet,
                    planItem,
                    planItem.RuntimeResourceId,
                    failed.Message);
                if (target != null)
                    targets.Add(target);
            }

            return targets.Count == 0
                ? null
                : CreateResidualCleanupOperation(
                    sheet,
                    targets,
                    $"'{sheet.Title}' 시트에서 실패한 Docker 삭제 작업",
                    "사용자가 확인한 삭제 작업 중 일부를 완료하지 못했습니다.");
        }

        private static ResidualCleanupOperation? MergeResidualCleanupOperations(
            ResidualCleanupOperation? first,
            ResidualCleanupOperation? second)
        {
            if (first == null)
                return second;
            if (second == null)
                return first;

            first.Targets.AddRange(second.Targets);
            first.UpdatedAtUtc = DateTimeOffset.UtcNow;
            first.InitialFailureMessage =
                "동기화 적용 실패 후 자동으로 정리하지 못한 생성·삭제 리소스가 있습니다.";
            return first;
        }

        private static ResidualCleanupOperation CreateResidualCleanupOperation(
            SheetViewModel sheet,
            List<ResidualCleanupTarget> targets,
            string description,
            string initialFailureMessage)
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            return new ResidualCleanupOperation
            {
                Origin = ResidualCleanupOrigin.DiagramSynchronization,
                Description = description,
                InitialFailureMessage = initialFailureMessage,
                CreatedAtUtc = now,
                UpdatedAtUtc = now,
                ConnectionProfileId = sheet.Profile.ProfileId,
                ConnectionIdentity = ResidualCleanupConnectionIdentity.Create(sheet.Profile),
                ConnectionName = sheet.Profile.Name,
                ConnectionType = sheet.Profile.Type,
                RuntimeKind = sheet.Profile.RuntimeKind,
                SheetTitle = sheet.Title,
                Targets = targets
            };
        }

        private static async Task EnsureManagedOwnershipAsync(
            SheetViewModel sheet,
            DiagramSyncPlanItem planItem,
            string runtimeId,
            CancellationToken cancellationToken = default,
            string? createdVolumeVersion = null)
        {
            DiagramResourceBinding? binding = sheet.ResourceBindings.FirstOrDefault(candidate =>
                string.Equals(candidate.BindingId, planItem.BindingId, StringComparison.Ordinal));
            bool explicitlyClaimed = binding != null &&
                                     DiagramSynchronizationOwnership.IsExplicitlyClaimed(
                                         binding,
                                         runtimeId);
            bool deleting = planItem.Action == DiagramSyncPlanAction.Delete;
            string expectedContainerVersion = deleting && planItem.ResourceKind == RuntimeResourceKind.DockerContainer
                ? planItem.RuntimeVersionToken : string.Empty;
            string? expectedVolumeVersion = deleting && planItem.ResourceKind == RuntimeResourceKind.DockerVolume
                ? planItem.RuntimeVersionToken : createdVolumeVersion;
            if (explicitlyClaimed && expectedVolumeVersion == null && string.IsNullOrWhiteSpace(expectedContainerVersion))
                return;

            IDictionary<string, string>? labels = planItem.ResourceKind switch
            {
                RuntimeResourceKind.DockerContainer =>
                    await InspectContainerLabelsForOwnershipAsync(
                        sheet.DockerService,
                        runtimeId,
                        expectedContainerVersion),
                RuntimeResourceKind.DockerVolume =>
                    await InspectVolumeLabelsForOwnershipAsync(sheet.DockerService, runtimeId,
                        expectedVolumeVersion, cancellationToken),
                RuntimeResourceKind.DockerNetwork or RuntimeResourceKind.SwarmOverlayNetwork =>
                    (await sheet.DockerService.InspectNetworkAsync(runtimeId, CancellationToken.None)).Labels,
                RuntimeResourceKind.SwarmService =>
                    (await sheet.DockerService.GetSwarmServicesAsync())
                    .FirstOrDefault(service => service.Id.Equals(runtimeId, StringComparison.OrdinalIgnoreCase))
                    ?.Labels,
                RuntimeResourceKind.SwarmSecret when
                    sheet.DockerService is ISwarmDataResourceQueryService secretQuery =>
                    (await secretQuery.GetSwarmDataResourcesAsync(
                        SwarmDataResourceKind.Secret,
                        CancellationToken.None))
                    .FirstOrDefault(resource => resource.Id.Equals(runtimeId, StringComparison.OrdinalIgnoreCase))
                    ?.Labels.ToDictionary(pair => pair.Key, pair => pair.Value),
                RuntimeResourceKind.SwarmConfig when
                    sheet.DockerService is ISwarmDataResourceQueryService configQuery =>
                    (await configQuery.GetSwarmDataResourcesAsync(
                        SwarmDataResourceKind.Config,
                        CancellationToken.None))
                    .FirstOrDefault(resource => resource.Id.Equals(runtimeId, StringComparison.OrdinalIgnoreCase))
                    ?.Labels.ToDictionary(pair => pair.Key, pair => pair.Value),
                _ => null
            };

            // 명시적으로 가져온 컨테이너도 삭제 직전 버전 검증은 수행합니다.
            // 라벨이 없는 외부 리소스라는 이유로 검증 뒤 다시 거부하지는 않습니다.
            if (explicitlyClaimed)
                return;

            bool owned = labels != null &&
                         labels.TryGetValue("com.dockerdiagram.sheet", out string? sheetId) &&
                         string.Equals(sheetId, sheet.SheetId, StringComparison.Ordinal) &&
                         labels.TryGetValue("com.dockerdiagram.binding", out string? bindingId) &&
                         string.Equals(bindingId, planItem.BindingId, StringComparison.Ordinal);
            if (!owned)
                throw new InvalidOperationException("현재 리소스의 DockerDiagram 소유권 라벨이 일치하지 않습니다.");
        }

        private static async Task<IDictionary<string, string>?> InspectVolumeLabelsForOwnershipAsync(
            IVolumeService dockerService, string name, string? expectedVersion, CancellationToken cancellationToken)
        {
            VolumeResponse volume = await dockerService.InspectVolumeAsync(name, cancellationToken);
            if (expectedVersion != null && !DiagramSynchronizationOwnership.MatchesVolumeCreationVersion(volume, name, expectedVersion))
                throw new VolumeIdentityChangedException($"볼륨 '{name}'이 교체되었거나 생성·소유 정보를 확인할 수 없어 삭제를 중단했습니다.");

            return volume.Labels;
        }

        private static async Task<IDictionary<string, string>?> InspectContainerLabelsForOwnershipAsync(
            IDockerService dockerService,
            string runtimeId,
            string expectedVersion)
        {
            ContainerInspectResponse inspect = await dockerService.InspectContainerAsync(
                runtimeId,
                CancellationToken.None);
            if (!string.IsNullOrWhiteSpace(expectedVersion))
            {
                string currentVersion =
                    DiagramSynchronizationPlanner.CreateContainerRuntimeVersion(inspect);
                if (!string.Equals(currentVersion, expectedVersion, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException(
                        "컨테이너가 계획 확인 후 변경되어 삭제를 중단했습니다.");
                }
            }

            return inspect.Config?.Labels;
        }

        private static async Task RemoveCreatedResourceAsync(
            IDockerService service,
            DiagramSyncPlanItem planItem,
            string runtimeId)
        {
            switch (planItem.ResourceKind)
            {
                case RuntimeResourceKind.DockerContainer:
                    await service.RemoveContainerAsync(runtimeId, CancellationToken.None);
                    break;
                case RuntimeResourceKind.DockerVolume:
                    await service.RemoveVolumeAsync(runtimeId, false, CancellationToken.None);
                    break;
                case RuntimeResourceKind.DockerNetwork:
                case RuntimeResourceKind.SwarmOverlayNetwork:
                    await service.RemoveNetworkAsync(runtimeId, CancellationToken.None);
                    break;
                case RuntimeResourceKind.SwarmService:
                    await service.RemoveSwarmServiceAsync(runtimeId);
                    break;
                default:
                    throw new NotSupportedException("이 리소스 종류는 자동 정리를 지원하지 않습니다.");
            }
        }

        private static void ResetCreatedResource(
            DiagramResourceBinding binding,
            ConnectableItemViewModel? item,
            DiagramSyncPlanItem planItem)
        {
            binding.RuntimeResourceId = string.Empty;
            binding.SyncState = DiagramResourceSyncState.CreatePending;
            binding.HasEverApplied = false;
            binding.LastVerifiedAtUtc = null;
            binding.LastAppliedFingerprint = string.Empty;
            binding.AppliedGroupMounts = null;
            binding.LastObservedRuntimeVersionToken = string.Empty;
            binding.LastError = string.Empty;
            if (item == null)
                return;

            item.RuntimeResourceId = string.Empty;
            item.ResourceSyncState = DiagramResourceSyncState.CreatePending;
            item.HasEverApplied = false;
            item.LastSyncVerifiedAtUtc = null;
            item.LastAppliedFingerprint = string.Empty;
            item.LastSyncError = string.Empty;
            item.BindingState = RuntimeBindingState.Draft;
            if (item is NodeViewModel node)
            {
                if (planItem.ResourceKind is RuntimeResourceKind.DockerContainer or RuntimeResourceKind.SwarmService)
                    node.ContainerId = string.Empty;
                if (planItem.ResourceKind == RuntimeResourceKind.DockerVolume)
                    node.VolumeRuntimeVersion = string.Empty;
                node.SetDockerConnection(false);
            }
            else if (item is GroupViewModel group)
            {
                group.IsDockerConnected = false;
            }
        }

        private static ResidualCleanupTarget? CreateResidualCleanupTarget(
            SheetViewModel sheet,
            DiagramSyncPlanItem planItem,
            string runtimeId,
            string message,
            string? createdVolumeVersion = null)
        {
            ResidualCleanupResourceKind? kind = planItem.ResourceKind switch
            {
                RuntimeResourceKind.DockerContainer => ResidualCleanupResourceKind.Container,
                RuntimeResourceKind.SwarmService => ResidualCleanupResourceKind.SwarmService,
                RuntimeResourceKind.DockerVolume => ResidualCleanupResourceKind.Volume,
                RuntimeResourceKind.DockerNetwork or RuntimeResourceKind.SwarmOverlayNetwork => ResidualCleanupResourceKind.Network,
                _ => null
            };
            if (kind == null)
                return null;

            return new ResidualCleanupTarget
            {
                ResourceKind = kind.Value,
                ResourceId = runtimeId,
                ResourceName = planItem.ResourceName,
                CleanupOrder = planItem.ResourceKind is RuntimeResourceKind.DockerContainer or RuntimeResourceKind.SwarmService ? 0 :
                    planItem.ResourceKind == RuntimeResourceKind.DockerVolume ? 1 : 2,
                CreatedByOperation = true,
                // 시트 라벨만 확인하면 같은 이름의 다른 관리 리소스까지 정리할 수
                // 있다. 동기화 바인딩은 시트 안에서 영구적으로 고유하므로 ID와
                // binding 라벨을 함께 확인한다.
                OwnershipLabelKey = "com.dockerdiagram.binding",
                OwnershipLabelValue = planItem.BindingId,
                RequiresOwnershipVerification = true,
                VolumeRuntimeVersion = kind == ResidualCleanupResourceKind.Volume
                    ? createdVolumeVersion ?? planItem.RuntimeVersionToken : string.Empty,
                State = ResidualCleanupState.Failed,
                AttemptCount = 1,
                LastError = message,
                LastAttemptedAtUtc = DateTimeOffset.UtcNow
            };
        }

        private static ResidualCleanupOperation CreateSnapshotCleanupOperation(
            SheetViewModel sheet,
            DiagramSyncPlanItem planItem,
            string imageId,
            string imageReference,
            string message)
        {
            var target = new ResidualCleanupTarget
            {
                ResourceKind = ResidualCleanupResourceKind.Image,
                ResourceId = imageId,
                ResourceName = imageReference,
                CleanupOrder = 9,
                CreatedByOperation = true,
                RequiresOwnershipVerification = false,
                State = ResidualCleanupState.Failed,
                AttemptCount = 1,
                LastError = message,
                LastAttemptedAtUtc = DateTimeOffset.UtcNow
            };
            return CreateResidualCleanupOperation(
                sheet,
                [target],
                $"'{planItem.ResourceName}' 컨테이너 교체 snapshot 정리",
                message);
        }

        private static void ReplaceExecutionResult(
            List<DiagramSyncExecutionItemResult> results,
            DiagramSyncExecutionItemResult previous,
            DiagramSyncExecutionItemResult replacement)
        {
            int index = results.IndexOf(previous);
            if (index >= 0)
                results[index] = replacement;
        }

        private static int ActionExecutionOrder(DiagramSyncPlanItem item) =>
            (item.Action, item.ResourceKind) switch
            {
                (DiagramSyncPlanAction.Create, RuntimeResourceKind.DockerNetwork or RuntimeResourceKind.SwarmOverlayNetwork) => 0,
                (DiagramSyncPlanAction.Create, RuntimeResourceKind.DockerVolume) => 1,
                (DiagramSyncPlanAction.Create, RuntimeResourceKind.SwarmSecret or RuntimeResourceKind.SwarmConfig) => 2,
                (DiagramSyncPlanAction.Create, RuntimeResourceKind.DockerContainer or RuntimeResourceKind.SwarmService) => 3,
                (DiagramSyncPlanAction.Update, _) => 4,
                (DiagramSyncPlanAction.Delete, RuntimeResourceKind.DockerContainer or RuntimeResourceKind.SwarmService) => 5,
                (DiagramSyncPlanAction.Delete, RuntimeResourceKind.SwarmSecret or RuntimeResourceKind.SwarmConfig) => 6,
                (DiagramSyncPlanAction.Delete, RuntimeResourceKind.DockerVolume) => 7,
                (DiagramSyncPlanAction.Delete, RuntimeResourceKind.DockerNetwork or RuntimeResourceKind.SwarmOverlayNetwork) => 8,
                _ => 9
            };

        private static DiagramSyncExecutionResult Rejected(
            DiagramSyncPlan plan,
            DateTime startedAtUtc,
            string message) => new()
        {
            PlanId = plan.PlanId,
            SheetId = plan.SheetId,
            SheetTitle = plan.SheetTitle,
            StartedAtUtc = startedAtUtc,
            FinishedAtUtc = DateTime.UtcNow,
            Items =
            [
                new DiagramSyncExecutionItemResult
                {
                    ResourceName = plan.SheetTitle,
                    Status = DiagramSyncExecutionStatus.Rejected,
                    Message = message
                }
            ],
            SummaryMessage = message
        };

        private static DiagramSyncExecutionItemResult FailedResult(
            DiagramSyncPlanItem item,
            string message) => Result(
                item,
                DiagramSyncExecutionStatus.Failed,
                message);

        private static DiagramSyncExecutionItemResult Result(
            DiagramSyncPlanItem item,
            DiagramSyncExecutionStatus status,
            string message,
            string runtimeResourceId = "") => new()
        {
            BindingId = item.BindingId,
            ResourceName = item.ResourceName,
            ResourceKind = item.ResourceKind,
            Action = item.Action,
            Status = status,
            Message = message,
            RuntimeResourceId = runtimeResourceId
        };

        private sealed record MutationResult(
            string RuntimeResourceId,
            string Message,
            Func<Task>? Rollback = null,
            Func<Task>? Finalize = null,
            List<ContainerMountSpec>? AppliedGroupMounts = null);

        private sealed class VolumeIdentityChangedException(string message) : InvalidOperationException(message);

        private sealed class SnapshotCleanupException : Exception
        {
            public SnapshotCleanupException(
                string imageId,
                string imageReference,
                Exception innerException)
                : base("교체용 snapshot 이미지를 정리하지 못했습니다.", innerException)
            {
                ImageId = imageId;
                ImageReference = imageReference;
            }

            public string ImageId { get; }
            public string ImageReference { get; }
        }

        private sealed class ContainerSynchronizationMutationException : Exception
        {
            public ContainerSynchronizationMutationException(
                string message,
                string currentRuntimeResourceId,
                ResidualCleanupOperation? cleanupOperation,
                Exception innerException)
                : base(message, innerException)
            {
                CurrentRuntimeResourceId = currentRuntimeResourceId;
                CleanupOperation = cleanupOperation;
            }

            public string CurrentRuntimeResourceId { get; }
            public ResidualCleanupOperation? CleanupOperation { get; }
        }

        private sealed record SwarmReferences(
            bool ApplySecrets,
            IReadOnlyList<SwarmServiceResourceReferenceOptions> Secrets,
            bool ApplyConfigs,
            IReadOnlyList<SwarmServiceResourceReferenceOptions> Configs);
    }
}
