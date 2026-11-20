using DockerDiagram.Common;
using DockerDiagram.Models;

namespace DockerDiagram.ViewModels
{
    public sealed class ResidualCleanupTargetRowViewModel : ViewModelBase
    {
        private bool _isSelected;

        public ResidualCleanupTargetRowViewModel(ResidualCleanupTarget target)
        {
            Target = target ?? throw new ArgumentNullException(nameof(target));
            _isSelected = target.CanRetry;
        }

        public ResidualCleanupTarget Target { get; }

        public bool IsSelected
        {
            get => _isSelected;
            set => SetProperty(ref _isSelected, value);
        }

        public bool CanSelect => Target.CanRetry;
        public string TargetId => Target.TargetId;
        public string Identifier => Target.Action == ResidualCleanupAction.RestoreNetworkConnection
            ? $"{Target.DisplayIdentifier} → {Target.RelatedResourceId}"
            : Target.DisplayIdentifier;
        public int AttemptCount => Target.AttemptCount;
        public string Error => Target.LastError;

        public string ActionText => Target.Action switch
        {
            ResidualCleanupAction.RestoreNetworkConnection => "연결 복구",
            _ => "리소스 삭제"
        };

        public string ResourceKindText => Target.ResourceKind switch
        {
            ResidualCleanupResourceKind.Container => "컨테이너",
            ResidualCleanupResourceKind.SwarmService => "Swarm 서비스",
            ResidualCleanupResourceKind.Volume => "볼륨",
            ResidualCleanupResourceKind.Network => "네트워크",
            ResidualCleanupResourceKind.Image => "이미지",
            _ => Target.ResourceKind.ToString()
        };

        public string StateText => (Target.Action, Target.State) switch
        {
            (ResidualCleanupAction.RestoreNetworkConnection, ResidualCleanupState.Pending) => "복구 대기",
            (ResidualCleanupAction.RestoreNetworkConnection, ResidualCleanupState.Cleaning) => "복구 중",
            (ResidualCleanupAction.RestoreNetworkConnection, ResidualCleanupState.Removed) => "복구 완료",
            (_, ResidualCleanupState.Pending) when Target.RequiresOwnershipVerification => "소유권 확인 필요",
            (_, ResidualCleanupState.Pending) => "정리 대기",
            (_, ResidualCleanupState.Cleaning) => "정리 중",
            (_, ResidualCleanupState.Removed) => "정리 완료",
            (_, ResidualCleanupState.AlreadyAbsent) => "이미 없음",
            (_, ResidualCleanupState.Blocked) => "차단됨",
            (_, ResidualCleanupState.Failed) => "재시도 실패",
            _ => Target.State.ToString()
        };
    }
}
