namespace DockerDiagram.Models
{
    public enum DiagramSyncPlanAction
    {
        NoChange,
        Create,
        Update,
        Delete,
        Conflict,
        Unavailable,
        Unsupported
    }

    /// <summary>
    /// 한 리소스의 로컬 설계와 Docker 조회 결과를 비교한 읽기 전용 계획입니다.
    /// 실제 생성·수정·삭제는 이후 적용 단계에서 이 계획을 다시 검증한 뒤 수행합니다.
    /// </summary>
    public sealed class DiagramSyncPlanItem
    {
        public string BindingId { get; init; } = string.Empty;
        public string LocalResourceId { get; init; } = string.Empty;
        public RuntimeResourceKind ResourceKind { get; init; }
        public string ResourceName { get; init; } = string.Empty;
        public string RuntimeResourceId { get; init; } = string.Empty;
        public DiagramResourceOwnership Ownership { get; init; }
        public DiagramResourceSyncState CurrentState { get; init; }
        public DiagramSyncPlanAction Action { get; init; }
        public string Summary { get; init; } = string.Empty;
        public string DesiredFingerprint { get; init; } = string.Empty;
        public string ActualFingerprint { get; init; } = string.Empty;
        public string RuntimeVersionToken { get; init; } = string.Empty;
        public bool RuntimeResourceMissing { get; init; }
        internal string? LegacyNetworkBaselineDetails { get; init; }

        public bool RequiresApply => Action is
            DiagramSyncPlanAction.Create or
            DiagramSyncPlanAction.Update or
            DiagramSyncPlanAction.Delete;
        public bool IsBlocking => Action is
            DiagramSyncPlanAction.Conflict or
            DiagramSyncPlanAction.Unavailable or
            DiagramSyncPlanAction.Unsupported;

        public string ActionText => Action switch
        {
            DiagramSyncPlanAction.NoChange => "변경 없음",
            DiagramSyncPlanAction.Create => "생성",
            DiagramSyncPlanAction.Update => "수정",
            DiagramSyncPlanAction.Delete => "삭제",
            DiagramSyncPlanAction.Conflict => "충돌",
            DiagramSyncPlanAction.Unavailable => "연결 필요",
            DiagramSyncPlanAction.Unsupported => "지원 안 함",
            _ => Action.ToString()
        };

        public string ActionBackground => Action switch
        {
            DiagramSyncPlanAction.Create => "#E2F4E8",
            DiagramSyncPlanAction.Update => "#E7EEF8",
            DiagramSyncPlanAction.Delete => "#FBE8EA",
            DiagramSyncPlanAction.Conflict => "#FFF1D6",
            DiagramSyncPlanAction.Unavailable or DiagramSyncPlanAction.Unsupported => "#EFEAF8",
            _ => "#E9EDF1"
        };

        public string ActionForeground => Action switch
        {
            DiagramSyncPlanAction.Create => "#24723B",
            DiagramSyncPlanAction.Update => "#245E91",
            DiagramSyncPlanAction.Delete => "#A23541",
            DiagramSyncPlanAction.Conflict => "#9A5A00",
            DiagramSyncPlanAction.Unavailable or DiagramSyncPlanAction.Unsupported => "#684A8B",
            _ => "#59636F"
        };

        public string OwnershipText => Ownership switch
        {
            DiagramResourceOwnership.Managed => "관리",
            DiagramResourceOwnership.ExternalReference => "외부 참조",
            _ => "로컬 전용"
        };

        public string ResourceKindText => DiagramSyncResourceLabels.GetLabel(ResourceKind);
    }

    public sealed class DiagramSyncPlan
    {
        public string PlanId { get; init; } = Guid.NewGuid().ToString("N");
        public string SheetId { get; init; } = string.Empty;
        public string SheetTitle { get; init; } = string.Empty;
        public long DesiredRevision { get; init; }
        public long AppliedRevision { get; init; }
        public bool IsStale { get; init; }
        public DateTime GeneratedAtUtc { get; init; } = DateTime.UtcNow;
        public bool IsConnectionAvailable { get; init; }
        public string ConnectionMessage { get; init; } = string.Empty;
        public IReadOnlyList<DiagramSyncPlanItem> Items { get; init; } = [];

        public int CreateCount => Items.Count(item => item.Action == DiagramSyncPlanAction.Create);
        public int UpdateCount => Items.Count(item => item.Action == DiagramSyncPlanAction.Update);
        public int DeleteCount => Items.Count(item => item.Action == DiagramSyncPlanAction.Delete);
        public int ImagePreparationCount => Items.Count(NeedsImagePreparation);
        public int ConflictCount => Items.Count(item => item.IsBlocking);
        public int NoChangeCount => Items.Count(item => item.Action == DiagramSyncPlanAction.NoChange);
        public bool HasChanges => Items.Any(item => item.RequiresApply);
        public bool HasBlockingItems => IsStale || Items.Any(item => item.IsBlocking);
        public bool CanApply => IsConnectionAvailable && !HasBlockingItems;
        public DateTime GeneratedAtLocal => GeneratedAtUtc.ToLocalTime();
        public string SummaryText
        {
            get
            {
                int created = 0, updated = 0, deleted = 0, images = 0, conflicts = 0, unchanged = 0;
                foreach (DiagramSyncPlanItem item in Items)
                {
                    switch (item.Action)
                    {
                        case DiagramSyncPlanAction.Create: created++; break;
                        case DiagramSyncPlanAction.Update: updated++; break;
                        case DiagramSyncPlanAction.Delete: deleted++; break;
                        case DiagramSyncPlanAction.NoChange: unchanged++; break;
                    }
                    if (NeedsImagePreparation(item)) images++;
                    if (item.IsBlocking) conflicts++;
                }
                return $"생성 {created} · 수정 {updated} · 삭제 {deleted} · 이미지 준비 {images} · 충돌/확인 {conflicts} · 변경 없음 {unchanged}";
            }
        }

        private static bool NeedsImagePreparation(DiagramSyncPlanItem item) =>
            item.ResourceKind == RuntimeResourceKind.DockerContainer &&
            item.Action is DiagramSyncPlanAction.Create or DiagramSyncPlanAction.Update;
    }

    public enum DiagramSyncExecutionStatus
    {
        Succeeded,
        RolledBack,
        Failed,
        Skipped,
        Cancelled,
        Rejected
    }

    public sealed class DiagramSyncExecutionItemResult
    {
        public string BindingId { get; init; } = string.Empty;
        public string ResourceName { get; init; } = string.Empty;
        public RuntimeResourceKind ResourceKind { get; init; }
        public DiagramSyncPlanAction Action { get; init; }
        public DiagramSyncExecutionStatus Status { get; init; }
        public string Message { get; init; } = string.Empty;
        public string RuntimeResourceId { get; init; } = string.Empty;

        public string StatusText => Status switch
        {
            DiagramSyncExecutionStatus.Succeeded => "성공",
            DiagramSyncExecutionStatus.RolledBack => "정리됨",
            DiagramSyncExecutionStatus.Failed => "실패",
            DiagramSyncExecutionStatus.Skipped => "미실행",
            DiagramSyncExecutionStatus.Cancelled => "취소됨",
            DiagramSyncExecutionStatus.Rejected => "적용 중단",
            _ => Status.ToString()
        };

        public string StatusBackground => Status switch
        {
            DiagramSyncExecutionStatus.Succeeded => "#E2F4E8",
            DiagramSyncExecutionStatus.RolledBack => "#E9EDF1",
            DiagramSyncExecutionStatus.Failed => "#FBE8EA",
            DiagramSyncExecutionStatus.Cancelled or DiagramSyncExecutionStatus.Rejected => "#FFF1D6",
            _ => "#E9EDF1"
        };

        public string StatusForeground => Status switch
        {
            DiagramSyncExecutionStatus.Succeeded => "#24723B",
            DiagramSyncExecutionStatus.RolledBack => "#59636F",
            DiagramSyncExecutionStatus.Failed => "#A23541",
            DiagramSyncExecutionStatus.Cancelled or DiagramSyncExecutionStatus.Rejected => "#9A5A00",
            _ => "#59636F"
        };

        public string ActionText => Action switch
        {
            DiagramSyncPlanAction.Create => "생성",
            DiagramSyncPlanAction.Update => "수정",
            DiagramSyncPlanAction.Delete => "삭제",
            _ => "확인"
        };

        public string ResourceKindText => DiagramSyncResourceLabels.GetLabel(ResourceKind);
    }

    public sealed record DiagramSyncExecutionProgress(
        int CompletedCount,
        int TotalCount,
        string ResourceName,
        string Message)
    {
        public double Percent => TotalCount == 0
            ? 100
            : Math.Clamp((double)CompletedCount / TotalCount * 100, 0, 100);
    }

    public sealed class DiagramSyncExecutionResult
    {
        public string PlanId { get; init; } = string.Empty;
        public string SheetId { get; init; } = string.Empty;
        public string SheetTitle { get; init; } = string.Empty;
        public DateTime StartedAtUtc { get; init; }
        public DateTime FinishedAtUtc { get; init; }
        public IReadOnlyList<DiagramSyncExecutionItemResult> Items { get; init; } = [];
        public string SummaryMessage { get; init; } = string.Empty;
        public ResidualCleanupOperation? ResidualCleanup { get; init; }

        public int SucceededCount => Items.Count(item => item.Status == DiagramSyncExecutionStatus.Succeeded);
        public int RolledBackCount => Items.Count(item => item.Status == DiagramSyncExecutionStatus.RolledBack);
        public int FailedCount => Items.Count(item => item.Status == DiagramSyncExecutionStatus.Failed);
        public int SkippedCount => Items.Count(item => item.Status == DiagramSyncExecutionStatus.Skipped);
        public int CancelledCount => Items.Count(item => item.Status == DiagramSyncExecutionStatus.Cancelled);
        public int RejectedCount => Items.Count(item => item.Status == DiagramSyncExecutionStatus.Rejected);
        public bool IsSuccessful => FailedCount == 0 && CancelledCount == 0 && RejectedCount == 0;
        public string SummaryText
        {
            get
            {
                int succeeded = 0, rolledBack = 0, failed = 0, skipped = 0, cancelled = 0;
                foreach (DiagramSyncExecutionItemResult item in Items)
                {
                    switch (item.Status)
                    {
                        case DiagramSyncExecutionStatus.Succeeded: succeeded++; break;
                        case DiagramSyncExecutionStatus.RolledBack: rolledBack++; break;
                        case DiagramSyncExecutionStatus.Failed: failed++; break;
                        case DiagramSyncExecutionStatus.Skipped: skipped++; break;
                        case DiagramSyncExecutionStatus.Cancelled:
                        case DiagramSyncExecutionStatus.Rejected: cancelled++; break;
                    }
                }
                return $"성공 {succeeded} · 정리 {rolledBack} · 실패 {failed} · 미실행 {skipped} · 취소/중단 {cancelled}";
            }
        }
        public DateTime FinishedAtLocal => FinishedAtUtc.ToLocalTime();
    }

    internal static class DiagramSyncResourceLabels
    {
        internal static string GetLabel(RuntimeResourceKind kind) => kind switch
        {
            RuntimeResourceKind.DockerContainer => "컨테이너",
            RuntimeResourceKind.DockerVolume => "볼륨",
            RuntimeResourceKind.DockerNetwork => "네트워크",
            RuntimeResourceKind.SwarmService => "Swarm 서비스",
            RuntimeResourceKind.SwarmVolume => "Swarm 볼륨",
            RuntimeResourceKind.SwarmOverlayNetwork => "Overlay 네트워크",
            RuntimeResourceKind.SwarmSecret => "Swarm Secret",
            RuntimeResourceKind.SwarmConfig => "Swarm Config",
            _ => kind.ToString()
        };
    }
}
