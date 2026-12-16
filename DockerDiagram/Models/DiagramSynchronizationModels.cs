using System;
using System.Text.Json.Serialization;

namespace DockerDiagram.Models
{
    /// <summary>
    /// 시트가 Docker 동기화에 참여하는지 여부입니다.
    /// Docker 연결 가능 여부와는 별개이며, 사용자가 명시적으로 전환합니다.
    /// </summary>
    public enum SheetSyncParticipation
    {
        Excluded,
        Included
    }

    /// <summary>
    /// 동기화에 참여하는 시트의 현재 작업 상태입니다.
    /// 시트의 동기화 모드와 별도로 적용 진행 및 오류를 기록합니다.
    /// </summary>
    public enum SheetSyncCondition
    {
        Clean,
        Dirty,
        Applying,
        Conflict,
        Failed
    }

    /// <summary>
    /// 하단 시트 탭에서 사용할 단순화된 상태입니다.
    /// </summary>
    public enum SheetSyncDisplayState
    {
        Unsynchronized,
        Pending,
        Synchronized,
        Problem,
        Offline
    }

    /// <summary>
    /// 다이어그램 리소스와 Docker 리소스 사이의 소유 관계입니다.
    /// 외부 참조는 조회하거나 연결할 수 있지만 DockerDiagram이 생성·삭제하지 않습니다.
    /// </summary>
    public enum DiagramResourceOwnership
    {
        LocalOnly,
        Managed,
        ExternalReference
    }

    /// <summary>
    /// 개별 리소스의 설계와 Docker 상태 사이에 필요한 작업입니다.
    /// 실제 실행 상태(RuntimeLifecycleState) 및 연결 상태(RuntimeBindingState)와는 별개입니다.
    /// </summary>
    public enum DiagramResourceSyncState
    {
        LocalOnly,
        Synchronized,
        CreatePending,
        UpdatePending,
        DeletePending,
        Applying,
        Conflict,
        Failed
    }

    public enum DiagramSyncIssueKind
    {
        Conflict,
        Failure
    }

    /// <summary>
    /// 시트가 알고 있는 Docker 리소스 바인딩입니다.
    /// 캔버스에서 삭제된 리소스도 DeletePending 상태로 남겨 안전하게 적용하거나 취소할 수 있습니다.
    /// </summary>
    public sealed class DiagramResourceBinding
    {
        public string BindingId { get; set; } = Guid.NewGuid().ToString("N");
        public string LocalResourceId { get; set; } = string.Empty;
        public RuntimeResourceKind ResourceKind { get; set; } = RuntimeResourceKind.Unspecified;
        public DiagramResourceOwnership Ownership { get; set; } = DiagramResourceOwnership.LocalOnly;
        public DiagramResourceSyncState SyncState { get; set; } = DiagramResourceSyncState.LocalOnly;
        public string RuntimeResourceId { get; set; } = string.Empty;
        public string RuntimeResourceName { get; set; } = string.Empty;
        public string OwnershipLabel { get; set; } = string.Empty;
        public string ExternalReference { get; set; } = string.Empty;
        public string ImageReference { get; set; } = string.Empty;
        public string ImageDigest { get; set; } = string.Empty;
        public string LastAppliedFingerprint { get; set; } = string.Empty;
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<ContainerMountSpec>? AppliedGroupMounts { get; set; }
        /// <summary>
        /// 마지막 명시적 비교에서 확인한 Docker 설정 버전입니다.
        /// 컨테이너는 inspect 설정 지문, Swarm 서비스는 service version을 저장합니다.
        /// </summary>
        public string LastObservedRuntimeVersionToken { get; set; } = string.Empty;
        public DateTime? LastVerifiedAtUtc { get; set; }
        public bool HasEverApplied { get; set; }
        public string LastError { get; set; } = string.Empty;

        [JsonIgnore]
        public bool IsManaged => Ownership == DiagramResourceOwnership.Managed;

        [JsonIgnore]
        public bool IsPendingDeletion => SyncState == DiagramResourceSyncState.DeletePending;

        internal DiagramResourceBinding Clone()
        {
            var copy = (DiagramResourceBinding)MemberwiseClone();
            copy.AppliedGroupMounts = AppliedGroupMounts?.Select(mount => mount.Clone()).ToList();
            return copy;
        }
    }

    /// <summary>
    /// 충돌과 적용 실패를 시트 단위로 보존하기 위한 항목입니다.
    /// </summary>
    public sealed class DiagramSyncIssue
    {
        public string IssueId { get; set; } = Guid.NewGuid().ToString("N");
        public DiagramSyncIssueKind Kind { get; set; }
        public string LocalResourceId { get; set; } = string.Empty;
        public string BindingId { get; set; } = string.Empty;
        public string Message { get; set; } = string.Empty;
        public DateTime DetectedAtUtc { get; set; } = DateTime.UtcNow;
    }
}
