namespace DockerDiagram.Models
{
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

        public string ResourceKindText => ResourceKind switch
        {
            RuntimeResourceKind.DockerContainer => "컨테이너",
            RuntimeResourceKind.DockerVolume => "볼륨",
            RuntimeResourceKind.DockerNetwork => "네트워크",
            RuntimeResourceKind.SwarmService => "Swarm 서비스",
            RuntimeResourceKind.SwarmVolume => "Swarm 볼륨",
            RuntimeResourceKind.SwarmOverlayNetwork => "Overlay 네트워크",
            RuntimeResourceKind.SwarmSecret => "Swarm Secret",
            RuntimeResourceKind.SwarmConfig => "Swarm Config",
            _ => ResourceKind.ToString()
        };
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
        public string SummaryText =>
            $"성공 {SucceededCount} · 정리 {RolledBackCount} · 실패 {FailedCount} · 미실행 {SkippedCount} · 취소/중단 {CancelledCount + RejectedCount}";
        public DateTime FinishedAtLocal => FinishedAtUtc.ToLocalTime();
    }
}
