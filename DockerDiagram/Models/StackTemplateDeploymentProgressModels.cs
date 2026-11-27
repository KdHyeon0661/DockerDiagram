namespace DockerDiagram.Models
{
    /// <summary>
    /// 스택 템플릿 배포가 거치는 사용자 표시 단계입니다.
    /// 값의 순서는 정상 배포 흐름을 따르며 롤백과 종료 상태는 마지막에 둡니다.
    /// </summary>
    public enum StackTemplateDeploymentStage
    {
        Preparing,
        Validating,
        CreatingNetworks,
        CreatingVolumes,
        CreatingDiagram,
        PullingImages,
        CreatingContainers,
        ConnectingNetworks,
        Synchronizing,
        RollingBack,
        Completed,
        Canceled,
        Failed
    }

    public enum StackTemplateDeploymentResourceKind
    {
        None,
        Template,
        Network,
        Volume,
        Image,
        Container
    }

    public enum StackTemplateDeploymentItemState
    {
        Pending,
        Running,
        Succeeded,
        Skipped,
        Failed,
        Canceled
    }

    public enum StackTemplateDeploymentLogLevel
    {
        Trace,
        Information,
        Warning,
        Error
    }

    public enum StackTemplateDeploymentOutcome
    {
        InProgress,
        Succeeded,
        Canceled,
        Failed
    }

    public enum StackTemplateCleanupOutcome
    {
        Pending,
        Removed,
        AlreadyAbsent,
        Blocked,
        Failed
    }

    /// <summary>
    /// Docker 생성 요청과 응답 사이의 상태입니다. Uncertain은 엔진이 리소스를
    /// 생성했을 수 있지만 클라이언트가 성공 응답을 받지 못한 경우를 뜻합니다.
    /// </summary>
    public enum StackTemplateResourceCreationState
    {
        Pending,
        Confirmed,
        Uncertain,
        Recovered,
        NotFound
    }

    public sealed class StackTemplateResourceCreationIntent
    {
        public string IntentId { get; set; } = Guid.NewGuid().ToString("N");
        public StackTemplateDeploymentResourceKind ResourceKind { get; set; }
        public string ResourceKey { get; set; } = string.Empty;
        public string ResourceName { get; set; } = string.Empty;
        public string ResourceId { get; set; } = string.Empty;
        public StackTemplateResourceCreationState State { get; set; } =
            StackTemplateResourceCreationState.Pending;
        public string LastError { get; set; } = string.Empty;
        public DateTimeOffset CreatedAtUtc { get; set; } = DateTimeOffset.UtcNow;
        public DateTimeOffset? ResolvedAtUtc { get; set; }
    }

    /// <summary>
    /// 한 시점의 전체 배포 진행 상태입니다.
    /// CompletedUnits는 현재 항목을 제외하고 완전히 끝난 작업 수를 나타냅니다.
    /// </summary>
    public sealed record StackTemplateDeploymentProgress(
        StackTemplateDeploymentStage Stage,
        string Message,
        int CompletedUnits,
        int TotalUnits,
        StackTemplateDeploymentResourceKind ResourceKind = StackTemplateDeploymentResourceKind.None,
        string ResourceName = "",
        string Detail = "",
        double? CurrentItemPercent = null,
        bool IsCancellationRequested = false,
        DateTimeOffset? TimestampUtc = null)
    {
        public DateTimeOffset OccurredAtUtc { get; } = TimestampUtc ?? DateTimeOffset.UtcNow;

        public int NormalizedCompletedUnits => Math.Clamp(CompletedUnits, 0, Math.Max(0, TotalUnits));

        public double? NormalizedCurrentItemPercent => CurrentItemPercent.HasValue
            ? Math.Clamp(CurrentItemPercent.Value, 0, 100)
            : null;

        public double? OverallPercent
        {
            get
            {
                if (TotalUnits <= 0) return null;

                double currentFraction = NormalizedCurrentItemPercent.GetValueOrDefault() / 100d;
                double completed = Math.Min(TotalUnits, NormalizedCompletedUnits + currentFraction);
                return Math.Clamp(completed / TotalUnits * 100d, 0, 100);
            }
        }

        public bool IsIndeterminate => !OverallPercent.HasValue;
    }

    public sealed record StackTemplateDeploymentLogEntry(
        long Sequence,
        DateTimeOffset TimestampUtc,
        StackTemplateDeploymentLogLevel Level,
        StackTemplateDeploymentStage Stage,
        string Message,
        StackTemplateDeploymentResourceKind ResourceKind = StackTemplateDeploymentResourceKind.None,
        string ResourceName = "",
        string Detail = "");

    public static class StackTemplateDeploymentLogPolicy
    {
        public const int DefaultMaxEntries = 750;
    }

    /// <summary>
    /// 진행 화면의 단계 목록과 최종 생성 결과에 사용하는 개별 작업 상태입니다.
    /// </summary>
    public sealed class StackTemplateDeploymentItemResult
    {
        public string ItemId { get; set; } = Guid.NewGuid().ToString("N");
        public StackTemplateDeploymentStage Stage { get; set; }
        public StackTemplateDeploymentResourceKind ResourceKind { get; set; }
        public string ResourceId { get; set; } = string.Empty;
        public string ResourceName { get; set; } = string.Empty;
        public StackTemplateDeploymentItemState State { get; set; } =
            StackTemplateDeploymentItemState.Pending;
        public string Message { get; set; } = string.Empty;
        public DateTimeOffset? StartedAtUtc { get; set; }
        public DateTimeOffset? CompletedAtUtc { get; set; }
    }

    /// <summary>
    /// 롤백에서 시도한 개별 Docker 리소스와 결과입니다.
    /// </summary>
    public sealed class StackTemplateCleanupItemResult
    {
        public string ItemId { get; set; } = Guid.NewGuid().ToString("N");
        public StackTemplateDeploymentResourceKind ResourceKind { get; set; }
        public string ResourceId { get; set; } = string.Empty;
        public string ResourceName { get; set; } = string.Empty;
        public string OwnershipResourceKey { get; set; } = string.Empty;
        public int CleanupOrder { get; set; }
        public StackTemplateCleanupOutcome Outcome { get; set; }
        public string Message { get; set; } = string.Empty;
        public DateTimeOffset AttemptedAtUtc { get; set; } = DateTimeOffset.UtcNow;
        public bool AttemptAutomatically { get; set; } = true;

        internal StackTemplateCleanupItemResult CreateSnapshot() =>
            (StackTemplateCleanupItemResult)MemberwiseClone();

        public bool RequiresOwnershipVerification =>
            !AttemptAutomatically && Outcome == StackTemplateCleanupOutcome.Pending;

        public bool WasRemoved => Outcome == StackTemplateCleanupOutcome.Removed;
        public bool WasAlreadyAbsent => Outcome == StackTemplateCleanupOutcome.AlreadyAbsent;
        public bool RequiresUserAction => Outcome is
            StackTemplateCleanupOutcome.Pending or
            StackTemplateCleanupOutcome.Blocked or
            StackTemplateCleanupOutcome.Failed;
    }

    /// <summary>
    /// 취소 또는 실패 뒤 수행한 전체 롤백 결과입니다.
    /// </summary>
    public sealed class StackTemplateCleanupReport
    {
        private List<StackTemplateCleanupItemResult> _items = [];

        public DateTimeOffset StartedAtUtc { get; set; } = DateTimeOffset.UtcNow;
        public DateTimeOffset? CompletedAtUtc { get; set; }
        public string TriggerMessage { get; set; } = string.Empty;

        public List<StackTemplateCleanupItemResult> Items
        {
            get => _items;
            set => _items = value ?? [];
        }

        public int TotalCount => Items.Count;
        public int PendingCount => Items.Count(item => item.Outcome == StackTemplateCleanupOutcome.Pending);
        public int AttemptedCount => TotalCount - PendingCount;
        public int RemovedCount => Items.Count(item => item.Outcome == StackTemplateCleanupOutcome.Removed);
        public int AlreadyAbsentCount => Items.Count(item => item.Outcome == StackTemplateCleanupOutcome.AlreadyAbsent);
        public int BlockedCount => Items.Count(item => item.Outcome == StackTemplateCleanupOutcome.Blocked);
        public int FailedCount => Items.Count(item => item.Outcome == StackTemplateCleanupOutcome.Failed);
        public int UnresolvedCount => Items.Count(item => item.RequiresUserAction);
        public bool HasUnresolvedItems => UnresolvedCount > 0;
        public bool AllResolved => !HasUnresolvedItems;
    }

    /// <summary>
    /// 배포 창을 종료할 때 전달하는 성공·취소·실패 결과와 진단 정보입니다.
    /// </summary>
    public sealed class StackTemplateDeploymentResult
    {
        private List<StackTemplateDeploymentItemResult> _items = [];
        private List<StackTemplateDeploymentLogEntry> _logs = [];

        public string DeploymentId { get; set; } = Guid.NewGuid().ToString("N");
        public string TemplateId { get; set; } = string.Empty;
        public string TemplateName { get; set; } = string.Empty;
        public string ProjectName { get; set; } = string.Empty;
        public StackTemplateDeploymentOutcome Outcome { get; set; }
        public StackTemplateDeploymentStage FinalStage { get; set; }
        public string Message { get; set; } = string.Empty;
        public string FailureMessage { get; set; } = string.Empty;
        public DateTimeOffset StartedAtUtc { get; set; } = DateTimeOffset.UtcNow;
        public DateTimeOffset? CompletedAtUtc { get; set; }
        public StackTemplateCleanupReport? CleanupReport { get; set; }

        public List<StackTemplateDeploymentItemResult> Items
        {
            get => _items;
            set => _items = value ?? [];
        }

        public List<StackTemplateDeploymentLogEntry> Logs
        {
            get => _logs;
            set => _logs = value ?? [];
        }

        public bool Succeeded => Outcome == StackTemplateDeploymentOutcome.Succeeded;
        public bool WasCanceled => Outcome == StackTemplateDeploymentOutcome.Canceled;
        public bool Failed => Outcome == StackTemplateDeploymentOutcome.Failed;
        public bool IsCompleted => Outcome != StackTemplateDeploymentOutcome.InProgress;
        public bool RequiresCleanupAction => CleanupReport?.HasUnresolvedItems == true;
        public TimeSpan Duration => CompletedAtUtc.HasValue && CompletedAtUtc.Value >= StartedAtUtc
            ? CompletedAtUtc.Value - StartedAtUtc
            : TimeSpan.Zero;
    }
}
