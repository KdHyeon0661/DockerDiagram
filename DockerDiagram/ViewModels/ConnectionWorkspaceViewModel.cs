using System.Collections.ObjectModel;
using DockerDiagram.Common;
using DockerDiagram.Contracts;
using DockerDiagram.Models;

namespace DockerDiagram.ViewModels
{
    /// <summary>
    /// 하나의 Docker 접속 대상(Local 또는 SSH)과 그 안에 속한 여러 맵/시트를 묶는 상위 탭 모델입니다.
    /// </summary>
    public class ConnectionWorkspaceViewModel(ConnectionProfile profile, IDockerService dockerService) : ViewModelBase
    {
        internal const string SshConnectionRequiredMessage =
            "연결 관리에서 SSH 키를 선택하고 저장된 연결에 다시 연결해 주세요.";
        private string _displayName = string.IsNullOrWhiteSpace(profile.Name) ? "Docker" : profile.Name;
        private SheetViewModel? _activeSheet;
        private RuntimeConnectionState _connectionState = RuntimeConnectionState.Unknown;
        private string _statusText = "확인 중";

        public ConnectionProfile Profile { get; } = profile;
        public IDockerService DockerService { get; } = dockerService;
        public ObservableCollection<SheetViewModel> Sheets { get; } = [];
        public RuntimeKind RuntimeKind => Profile.RuntimeKind;
        internal bool IsLocalDocker => !Profile.RequiresRuntimeAttachment && Profile.Type == EndpointType.Local &&
            RuntimeKind is RuntimeKind.DockerEngine or RuntimeKind.DockerSwarm;
        public bool RequiresSshConnection => Profile.Type == EndpointType.SshRemote && !Profile.HasLiveSshTunnel &&
            RuntimeKind is RuntimeKind.DockerEngine or RuntimeKind.DockerSwarm;

        public bool CanReconnect => RequiresSshConnection ||
            (Profile.RequiresRuntimeAttachment && RuntimeKind != RuntimeKind.Kubernetes);

        public bool CanAttachDockerContext => Profile.Type == EndpointType.DockerContext &&
            Profile.RequiresRuntimeAttachment && RuntimeKind != RuntimeKind.Kubernetes;

        internal void NotifySshConnectionChanged()
        {
            OnPropertyChanged(nameof(RequiresSshConnection));
            OnPropertyChanged(nameof(CanReconnect));
            OnPropertyChanged(nameof(CanAttachDockerContext));
            OnPropertyChanged(nameof(HostSummary));
        }

        public string DisplayName
        {
            get => _displayName;
            set => SetProperty(ref _displayName, value);
        }

        public SheetViewModel? ActiveSheet
        {
            get => _activeSheet;
            set => SetProperty(ref _activeSheet, value);
        }

        /// <summary>
        /// 워크스페이스가 바라보는 Docker 엔드포인트의 연결 상태입니다.
        /// 개별 시트의 동기화 참여 여부와는 별개로 관리합니다.
        /// </summary>
        public RuntimeConnectionState ConnectionState
        {
            get => _connectionState;
            set
            {
                if (!SetProperty(ref _connectionState, value)) return;
                OnPropertyChanged(nameof(IsOnline));
                OnPropertyChanged(nameof(IsOffline));
                OnPropertyChanged(nameof(CanOpenDockerDesktopConnection));
                OnPropertyChanged(nameof(ConnectionStatusBackground));
                OnPropertyChanged(nameof(ConnectionStatusForeground));
                OnPropertyChanged(nameof(ConnectionIndicatorBrush));
            }
        }

        public bool IsOnline => ConnectionState == RuntimeConnectionState.Connected;
        public bool IsOffline => ConnectionState == RuntimeConnectionState.Disconnected;
        public bool CanOpenDockerDesktopConnection => IsLocalDocker && IsOffline;
        public string ConnectionStatusBackground => ConnectionState switch
        {
            RuntimeConnectionState.Connected => "#E2F4E8",
            RuntimeConnectionState.Disconnected => "#FBE8EA",
            _ => "#FFF1D6"
        };
        public string ConnectionStatusForeground => ConnectionState switch
        {
            RuntimeConnectionState.Connected => "#24723B",
            RuntimeConnectionState.Disconnected => "#A23541",
            _ => "#9A5A00"
        };
        public string ConnectionIndicatorBrush => ConnectionState switch
        {
            RuntimeConnectionState.Connected => "#2E9D55",
            RuntimeConnectionState.Disconnected => "#8A96A3",
            _ => "#D99A24"
        };

        public string KindLabel => Profile.Type switch
        {
            EndpointType.Local => "LOCAL",
            EndpointType.SshRemote => "SSH",
            EndpointType.DockerContext => "CONTEXT",
            _ => Profile.Type.ToString()
        };

        public string RuntimeLabel => RuntimeKind switch
        {
            RuntimeKind.DockerEngine => "Docker",
            RuntimeKind.DockerSwarm => "Swarm",
            RuntimeKind.Kubernetes => "Kubernetes",
            _ => RuntimeKind.ToString()
        };
        public string ConnectionToolTip => $"{RuntimeLabel} 연결 상태";

        public string HostSummary => RuntimeKind == RuntimeKind.Kubernetes
            ? Profile.KubernetesContextName ?? "Kubernetes · 연결 안 됨"
            : Profile.Type switch
        {
            EndpointType.Local => "로컬 Docker",
            EndpointType.SshRemote => $"{Profile.SshUsername}@{Profile.HostIp}:{Profile.SshPort}",
            EndpointType.DockerContext => Profile.DockerEndpoint ?? "Docker Context",
            _ => Profile.Type.ToString()
        };
        internal void BindKubernetesTarget(ConnectionProfile target)
        {
            if (RuntimeKind != RuntimeKind.Kubernetes ||
                (Profile.HasKubernetesTarget && !Profile.RequiresRuntimeAttachment) || !target.HasKubernetesTarget)
                throw new InvalidOperationException("연결 대상이 없는 Kubernetes 워크스페이스만 연결할 수 있습니다.");

            var profiles = Sheets.Select(sheet => sheet.Profile).Prepend(Profile);
            if (DockerService is DockerDiagram.Infrastructure.DockerApiService api)
                profiles = profiles.Append(api.CurrentProfile);

            foreach (ConnectionProfile profile in profiles)
            {
                profile.KubernetesContextName = target.KubernetesContextName;
                profile.KubernetesServer = target.KubernetesServer;
                profile.KubernetesNamespace = target.KubernetesNamespace;
                profile.RequiresRuntimeAttachment = false;
                profile.RuntimeAttachmentError = null;
            }
            DisplayName = target.Name;
            OnPropertyChanged(nameof(HostSummary));
        }

        public string StatusText
        {
            get => _statusText;
            set => SetProperty(ref _statusText, value ?? string.Empty);
        }
    }
}
