using System.Text.Json.Serialization;

namespace DockerDiagram.Models
{
    /// <summary>
    /// 실패한 작업의 자동 롤백 이후 Docker에 남을 수 있는 리소스 종류입니다.
    /// </summary>
    public enum ResidualCleanupResourceKind
    {
        Container = 0,
        Volume = 1,
        Network = 2,
        SwarmService = 3,
        Image = 4
    }

    public enum ResidualCleanupAction
    {
        DeleteResource,
        RestoreNetworkConnection
    }

    public static class ResidualCleanupOwnership
    {
        public const string OperationLabelKey = "com.dockerdiagram.cleanup-operation";
    }

    /// <summary>
    /// 잔여 리소스 정리 항목의 현재 처리 상태입니다.
    /// </summary>
    public enum ResidualCleanupState
    {
        Pending,
        Cleaning,
        Removed,
        AlreadyAbsent,
        Blocked,
        Failed
    }

    /// <summary>
    /// 잔여 리소스를 발생시킨 원래 작업을 구분합니다.
    /// </summary>
    public enum ResidualCleanupOrigin
    {
        Unknown = 0,
        StackTemplateDeployment = 1,
        ContainerReplacement = 2,
        VolumeRecreation = 3,
        NetworkOptionUpdate = 4,
        TemporaryDockerOperation = 5,
        DiagramSynchronization = 6,
        SheetDeletion = 7
    }

    /// <summary>
    /// 한 번의 실패 작업에서 정리하지 못한 Docker 리소스 묶음입니다.
    /// 연결 프로필의 인증 정보는 보관하지 않고 식별과 안내에 필요한 정보만 저장합니다.
    /// </summary>
    public sealed class ResidualCleanupOperation
    {
        private List<ResidualCleanupTarget> _targets = [];

        public string OperationId { get; set; } = Guid.NewGuid().ToString("N");
        public ResidualCleanupOrigin Origin { get; set; }
        public string Description { get; set; } = string.Empty;
        public string InitialFailureMessage { get; set; } = string.Empty;
        public DateTimeOffset CreatedAtUtc { get; set; } = DateTimeOffset.UtcNow;
        public DateTimeOffset UpdatedAtUtc { get; set; } = DateTimeOffset.UtcNow;

        public string ConnectionProfileId { get; set; } = string.Empty;
        public string ConnectionIdentity { get; set; } = string.Empty;
        public string ConnectionName { get; set; } = string.Empty;
        public EndpointType ConnectionType { get; set; } = EndpointType.Local;
        public RuntimeKind RuntimeKind { get; set; } = RuntimeKind.DockerEngine;
        public string SheetTitle { get; set; } = string.Empty;

        public List<ResidualCleanupTarget> Targets
        {
            get => _targets;
            set => _targets = value ?? [];
        }

        [JsonIgnore]
        public int UnresolvedCount => Targets.Count(target => !target.IsResolved);

        [JsonIgnore]
        public bool IsResolved => Targets.All(target => target.IsResolved);

        [JsonIgnore]
        public DateTimeOffset CreatedAtLocal => CreatedAtUtc.ToLocalTime();
    }

    /// <summary>
    /// 다시 정리할 수 있는 개별 Docker 리소스와 마지막 정리 결과입니다.
    /// </summary>
    public sealed class ResidualCleanupTarget
    {
        public string TargetId { get; set; } = Guid.NewGuid().ToString("N");
        public ResidualCleanupResourceKind ResourceKind { get; set; }
        public ResidualCleanupAction Action { get; set; } = ResidualCleanupAction.DeleteResource;
        public string ResourceId { get; set; } = string.Empty;
        public string ResourceName { get; set; } = string.Empty;
        public string RelatedResourceId { get; set; } = string.Empty;
        public ContainerNetworkOptions? NetworkConnectionOptions { get; set; }
        public int CleanupOrder { get; set; }
        public bool CreatedByOperation { get; set; } = true;
        public string OwnershipLabelKey { get; set; } = string.Empty;
        public string OwnershipLabelValue { get; set; } = string.Empty;
        public string OwnershipResourceKey { get; set; } = string.Empty;
        public bool RequiresOwnershipVerification { get; set; }
        public string VolumeRuntimeVersion { get; set; } = string.Empty;

        public ResidualCleanupState State { get; set; } = ResidualCleanupState.Pending;
        public int AttemptCount { get; set; }
        public string LastError { get; set; } = string.Empty;
        public DateTimeOffset? LastAttemptedAtUtc { get; set; }
        public DateTimeOffset? ResolvedAtUtc { get; set; }

        [JsonIgnore]
        public string DisplayIdentifier => !string.IsNullOrWhiteSpace(ResourceName)
            ? ResourceName
            : ResourceId;

        [JsonIgnore]
        public bool IsResolved => State is
            ResidualCleanupState.Removed or
            ResidualCleanupState.AlreadyAbsent;

        [JsonIgnore]
        public bool CanRetry =>
            (Action == ResidualCleanupAction.RestoreNetworkConnection || CreatedByOperation) &&
            State is ResidualCleanupState.Pending or
                ResidualCleanupState.Blocked or
                ResidualCleanupState.Failed;
    }

    public sealed record ResidualCleanupProgress(
        string TargetId,
        int CompletedCount,
        int TotalCount,
        string Message);

    public sealed record ResidualCleanupAttemptResult(
        string OperationId,
        int AttemptedCount,
        int RemovedCount,
        int AlreadyAbsentCount,
        int BlockedCount,
        int FailedCount)
    {
        public bool AllResolved => AttemptedCount > 0 &&
                                   RemovedCount + AlreadyAbsentCount == AttemptedCount;
    }
}
