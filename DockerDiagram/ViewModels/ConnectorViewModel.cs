using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using DockerDiagram.ApplicationServices;
using DockerDiagram.Common;
using DockerDiagram.Contracts;
using DockerDiagram.Diagram;
using DockerDiagram.Models;

namespace DockerDiagram.ViewModels
{
    /// <summary>
    /// 노드(Node)나 그룹(Group) 사이를 잇는 시각적인 연결선(Connector) 상태를 관리하는 뷰모델입니다.
    /// 직각 라우팅 알고리즘을 이용해 최단 거리로 꺾이는 예쁜 선을 계산하고 화면에 그립니다.
    /// </summary>
    public class ConnectorViewModel : ViewModelBase
    {
        public string Id { get; internal set; } = Guid.NewGuid().ToString("N");

        #region Fields & Services
        private readonly IDialogService _dialogService;

        private PointCollection _points = [];
        private PointCollection _arrowPoints = [];
        private PointCollection _sourceArrowPoints = [];
        private int _zIndex = 50;
        private bool _isSelected;
        private bool _isBidirectional;
        private bool _isAttached;
        private bool _applyingConnectionEdit;
        private string _sourceDataLabel = string.Empty;
        private string _targetDataLabel = string.Empty;

        private RelationType _relationType;
        private string? _mountPath;
        private MountKind _mountKind = MountKind.Volume;
        private bool _mountReadOnly;
        private string _mountOptions = string.Empty;
        private string? _ipAddress;
        private string _publishedPort = string.Empty;
        private string _targetPort = string.Empty;
        private string _protocol = "tcp";
        private string _publishMode = "ingress";
        private string _swarmReferenceTarget = string.Empty;
        private string _swarmReferenceUid = "0";
        private string _swarmReferenceGid = "0";
        private string _swarmReferenceMode = "0444";
        #endregion

        #region Events
        /// <summary>
        /// 데이터가 변경되었음을 부모(시트)에게 알려 도화지 상단에 "수정됨(*)" 표시를 띄우기 위한 이벤트입니다.
        /// </summary>
        public event EventHandler? OnModified;
        internal event EventHandler? EndpointsChanged;
        #endregion

        #region Connection Properties
        // --- 연결선의 양 끝점 (어떤 객체들을 잇고 있는가) ---
        public IConnectableItem Source { get; private set; }
        public IConnectableItem Target { get; private set; }

        // --- 선이 출발하고 도착하는 방향 (상, 하, 좌, 우) ---
        public PortDirection SourceDir { get; private set; }
        public PortDirection TargetDir { get; private set; }

        // 노드나 그룹의 경계선 상에서 선이 출발/도착할 정확한 X, Y 좌표를 계산하여 반환합니다.
        public Point SourcePos => ConnectorRoutePlanner.GetBorderPoint(Source, SourceDir);
        public Point TargetPos => ConnectorRoutePlanner.GetBorderPoint(Target, TargetDir);
        #endregion

        #region Visual Properties
        /// <summary>
        /// 화면에 그려질 선이 꺾이는 지점(좌표)들의 모음입니다.
        /// </summary>
        public PointCollection Points { get => _points; set => SetProperty(ref _points, value); }

        /// <summary>
        /// 선 끝부분에 그려질 화살표 머리(삼각형)의 좌표 모음입니다.
        /// </summary>
        public PointCollection ArrowPoints { get => _arrowPoints; set => SetProperty(ref _arrowPoints, value); }

        /// <summary>
        /// 양방향 연결일 때 시작점에 표시할 화살표 머리입니다.
        /// </summary>
        public PointCollection SourceArrowPoints { get => _sourceArrowPoints; set => SetProperty(ref _sourceArrowPoints, value); }

        public double SourceLabelX => GetEndpointLabelPosition(sourceSide: true).X;
        public double SourceLabelY => GetEndpointLabelPosition(sourceSide: true).Y;
        public double TargetLabelX => GetEndpointLabelPosition(sourceSide: false).X;
        public double TargetLabelY => GetEndpointLabelPosition(sourceSide: false).Y;

        // --- 화면 겹침(Z축) 순서 ---
        public int ZIndex { get => _zIndex; set => SetProperty(ref _zIndex, value); }

        /// <summary>
        /// 사용자가 화면에서 이 선을 클릭해서 선택했는지 여부입니다.
        /// </summary>
        public bool IsSelected
        {
            get => _isSelected;
            set
            {
                if (SetProperty(ref _isSelected, value))
                {
                    // 선이 선택되면 다른 노드나 그룹의 위로 확실하게 돋보이도록 Z-Index를 극단적으로(65536) 끌어올립니다.
                    ZIndex = value ? 65536 : 50;
                }
            }
        }

        public bool IsBidirectional
        {
            get => _isBidirectional;
            set
            {
                if (SetProperty(ref _isBidirectional, value))
                {
                    CalculateArrowHeads();
                    OnPropertyChanged(nameof(SourceLabelX));
                    OnPropertyChanged(nameof(SourceLabelY));
                    OnPropertyChanged(nameof(TargetLabelX));
                    OnPropertyChanged(nameof(TargetLabelY));
                    NotifyModified();
                }
            }
        }
        #endregion

        #region Data Properties
        // ====================================================================
        // --- 연결 데이터 (선이 품고 있는 추가 속성들) ---
        // 이 값들이 바뀔 때마다 OnModified 이벤트를 발생시켜 저장할 거리가 생겼음을 알립니다.
        // ====================================================================

        public RelationType RelationType
        {
            get => _relationType;
            set
            {
                if (SetProperty(ref _relationType, value))
                {
                    OnPropertyChanged(nameof(StrokeColor));
                    OnPropertyChanged(nameof(SourceDisplayLabel));
                    OnPropertyChanged(nameof(TargetDisplayLabel));
                    OnPropertyChanged(nameof(HasSourceDisplayLabel));
                    OnPropertyChanged(nameof(HasTargetDisplayLabel));
                    OnPropertyChanged(nameof(CanReverseDirection));
                    OnPropertyChanged(nameof(CanChangeDirectionMode));
                    OnPropertyChanged(nameof(RelationTypeDisplayName));
                    OnPropertyChanged(nameof(CanEditDataLabels));
                    OnPropertyChanged(nameof(MountPathLabel));
                    NotifyPublishedPortValidationChanged();
                    NotifySwarmReferenceValidationChanged();
                    NotifyModified();
                }
            }
        }

        public string? MountPath
        {
            get => _mountPath;
            set
            {
                if (SetProperty(ref _mountPath, value))
                {
                    OnPropertyChanged(nameof(TargetDisplayLabel));
                    OnPropertyChanged(nameof(HasTargetDisplayLabel));
                    NotifyModified();
                }
            }
        }

        public MountKind MountKind
        {
            get => _mountKind;
            set
            {
                if (SetProperty(ref _mountKind, value))
                {
                    OnPropertyChanged(nameof(SourceDisplayLabel));
                    OnPropertyChanged(nameof(HasSourceDisplayLabel));
                    OnPropertyChanged(nameof(StrokeColor));
                    OnPropertyChanged(nameof(MountKindDisplayName));
                    NotifyModified();
                }
            }
        }

        public bool MountReadOnly
        {
            get => _mountReadOnly;
            set
            {
                if (SetProperty(ref _mountReadOnly, value))
                {
                    OnPropertyChanged(nameof(SourceDisplayLabel));
                    OnPropertyChanged(nameof(HasSourceDisplayLabel));
                    OnPropertyChanged(nameof(MountAccessModeDisplayName));
                    NotifyModified();
                }
            }
        }

        public string MountOptions
        {
            get => _mountOptions;
            set
            {
                if (SetProperty(ref _mountOptions, value ?? string.Empty))
                {
                    OnPropertyChanged(nameof(MountAdditionalOptions));
                    NotifyModified();
                }
            }
        }

        public string MountAccessModeDisplayName => MountReadOnly ? "읽기 전용 (ro)" : "읽기/쓰기 (rw)";

        public string MountAdditionalOptions
        {
            get
            {
                string[] options = MountOptions
                    .Split(['·', ',', ';'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                    .Where(option => !string.Equals(option, "rw", StringComparison.OrdinalIgnoreCase) &&
                                     !string.Equals(option, "ro", StringComparison.OrdinalIgnoreCase))
                    .ToArray();
                return string.Join(", ", options);
            }
            set => MountOptions = value?.Trim() ?? string.Empty;
        }

        public string? IpAddress
        {
            get => _ipAddress;
            set
            {
                if (SetProperty(ref _ipAddress, value)) NotifyModified();
            }
        }

        public string SourceDataLabel
        {
            get => _sourceDataLabel;
            set
            {
                if (SetProperty(ref _sourceDataLabel, value ?? string.Empty))
                {
                    OnPropertyChanged(nameof(SourceDisplayLabel));
                    OnPropertyChanged(nameof(HasSourceDisplayLabel));
                    OnPropertyChanged(nameof(SourceLabelX));
                    OnPropertyChanged(nameof(SourceLabelY));
                    NotifyModified();
                }
            }
        }

        public string TargetDataLabel
        {
            get => _targetDataLabel;
            set
            {
                if (SetProperty(ref _targetDataLabel, value ?? string.Empty))
                {
                    OnPropertyChanged(nameof(TargetDisplayLabel));
                    OnPropertyChanged(nameof(HasTargetDisplayLabel));
                    OnPropertyChanged(nameof(TargetLabelX));
                    OnPropertyChanged(nameof(TargetLabelY));
                    NotifyModified();
                }
            }
        }

        public string PublishedPort
        {
            get => _publishedPort;
            set
            {
                if (SetProperty(ref _publishedPort, value ?? string.Empty))
                {
                    OnPropertyChanged(nameof(SourceDisplayLabel));
                    OnPropertyChanged(nameof(HasSourceDisplayLabel));
                    OnPropertyChanged(nameof(SourceLabelX));
                    OnPropertyChanged(nameof(SourceLabelY));
                    NotifyPublishedPortValidationChanged();
                    NotifyModified();
                }
            }
        }

        public string TargetPort
        {
            get => _targetPort;
            set
            {
                if (SetProperty(ref _targetPort, value ?? string.Empty))
                {
                    OnPropertyChanged(nameof(TargetDisplayLabel));
                    OnPropertyChanged(nameof(HasTargetDisplayLabel));
                    OnPropertyChanged(nameof(TargetLabelX));
                    OnPropertyChanged(nameof(TargetLabelY));
                    NotifyPublishedPortValidationChanged();
                    NotifyModified();
                }
            }
        }

        public string Protocol
        {
            get => _protocol;
            set
            {
                if (SetProperty(ref _protocol, string.IsNullOrWhiteSpace(value) ? "tcp" : value.ToLowerInvariant()))
                {
                    OnPropertyChanged(nameof(TargetDisplayLabel));
                    OnPropertyChanged(nameof(HasTargetDisplayLabel));
                    OnPropertyChanged(nameof(TargetLabelX));
                    OnPropertyChanged(nameof(TargetLabelY));
                    NotifyPublishedPortValidationChanged();
                    NotifyModified();
                }
            }
        }

        public string PublishMode
        {
            get => _publishMode;
            set
            {
                if (SetProperty(ref _publishMode, string.IsNullOrWhiteSpace(value) ? "ingress" : value.ToLowerInvariant()))
                {
                    OnPropertyChanged(nameof(SourceDisplayLabel));
                    OnPropertyChanged(nameof(HasSourceDisplayLabel));
                    OnPropertyChanged(nameof(SourceLabelX));
                    OnPropertyChanged(nameof(SourceLabelY));
                    NotifyPublishedPortValidationChanged();
                    NotifyModified();
                }
            }
        }

        public string PublishedPortValidationMessage =>
            RelationType == RelationType.SwarmPublishedPort &&
            !SwarmPublishedPortInputParser.TryParse(
                PublishedPort,
                TargetPort,
                Protocol,
                PublishMode,
                out _,
                out string error)
                ? error
                : string.Empty;

        public bool HasPublishedPortValidationError =>
            !string.IsNullOrWhiteSpace(PublishedPortValidationMessage);

        public SwarmPublishedPortOptions GetSwarmPublishedPortOptions() =>
            SwarmPublishedPortInputParser.Parse(
                PublishedPort,
                TargetPort,
                Protocol,
                PublishMode);

        public string SwarmReferenceTarget
        {
            get => _swarmReferenceTarget;
            set
            {
                if (SetProperty(ref _swarmReferenceTarget, value ?? string.Empty))
                {
                    OnPropertyChanged(nameof(SourceDisplayLabel));
                    OnPropertyChanged(nameof(HasSourceDisplayLabel));
                    OnPropertyChanged(nameof(SourceLabelX));
                    OnPropertyChanged(nameof(SourceLabelY));
                    NotifySwarmReferenceValidationChanged();
                    NotifyModified();
                }
            }
        }

        public string SwarmReferenceUid
        {
            get => _swarmReferenceUid;
            set
            {
                if (SetProperty(ref _swarmReferenceUid, value ?? string.Empty))
                {
                    NotifySwarmReferenceValidationChanged();
                    NotifyModified();
                }
            }
        }

        public string SwarmReferenceGid
        {
            get => _swarmReferenceGid;
            set
            {
                if (SetProperty(ref _swarmReferenceGid, value ?? string.Empty))
                {
                    NotifySwarmReferenceValidationChanged();
                    NotifyModified();
                }
            }
        }

        public string SwarmReferenceMode
        {
            get => _swarmReferenceMode;
            set
            {
                if (SetProperty(ref _swarmReferenceMode, value ?? string.Empty))
                {
                    NotifySwarmReferenceValidationChanged();
                    NotifyModified();
                }
            }
        }

        public string SwarmReferenceValidationMessage =>
            IsSwarmDataReference &&
            !SwarmResourceReferenceInputParser.TryParse(
                SwarmReferenceTarget,
                SwarmReferenceUid,
                SwarmReferenceGid,
                SwarmReferenceMode,
                out _,
                out string error)
                ? error
                : string.Empty;

        public bool HasSwarmReferenceValidationError =>
            !string.IsNullOrWhiteSpace(SwarmReferenceValidationMessage);

        public SwarmServiceResourceReferenceOptions GetSwarmResourceReferenceOptions(
            string resourceId,
            string resourceName)
        {
            SwarmResourceTargetOptions target = SwarmResourceReferenceInputParser.Parse(
                SwarmReferenceTarget,
                SwarmReferenceUid,
                SwarmReferenceGid,
                SwarmReferenceMode);
            return new SwarmServiceResourceReferenceOptions(
                resourceId,
                resourceName,
                target.FileName,
                target.Uid,
                target.Gid,
                target.Mode);
        }

        private bool IsSwarmDataReference =>
            RelationType is RelationType.SwarmSecretReference or RelationType.SwarmConfigReference;

        // 마운트 종류와 컨테이너 경로는 연결선 위에 반복 표시하지 않고
        // 연결선 편집기와 컨테이너 상세 화면에서 확인합니다.
        public string SourceDisplayLabel => RelationType == RelationType.VolumeMount
            ? string.Empty
            : RelationType == RelationType.SwarmPublishedPort
                ? $"public {(string.IsNullOrWhiteSpace(PublishedPort) ? "auto" : PublishedPort)} ({PublishMode})"
                : IsSwarmDataReference
                    ? $"target {SwarmReferenceTarget}"
                    : SourceDataLabel;
        public string TargetDisplayLabel => RelationType == RelationType.VolumeMount
            ? string.Empty
            : RelationType == RelationType.SwarmPublishedPort
                ? (string.IsNullOrWhiteSpace(TargetPort) ? Protocol : $"{TargetPort}/{Protocol}")
                : TargetDataLabel;
        public bool HasSourceDisplayLabel => !string.IsNullOrWhiteSpace(SourceDisplayLabel);
        public bool HasTargetDisplayLabel => !string.IsNullOrWhiteSpace(TargetDisplayLabel);
        public bool CanReverseDirection => RelationType is not RelationType.SwarmPublishedPort
            and not RelationType.SwarmSecretReference
            and not RelationType.SwarmConfigReference
            and not RelationType.KubernetesOwner
            and not RelationType.KubernetesSelector
            and not RelationType.KubernetesVolumeClaim
            and not RelationType.KubernetesConfigReference
            and not RelationType.KubernetesSecretReference
            and not RelationType.ContainerToGroup
            and not RelationType.GroupVolumeMount;
        public bool CanChangeDirectionMode => CanReverseDirection;
        public bool CanEditDataLabels =>
            RelationType is RelationType.Dependency or RelationType.NetworkAttach or RelationType.DiagramFlow
                or RelationType.ContainerToGroup or RelationType.GroupVolumeMount;

        public string MountPathLabel => RelationType == RelationType.ContainerToGroup
            ? "볼륨 기본 디렉터리"
            : "컨테이너 경로";

        public string RelationTypeDisplayName => RelationType switch
        {
            RelationType.Dependency => "실행 의존성",
            RelationType.VolumeMount => "스토리지 마운트",
            RelationType.NetworkAttach => "네트워크 연결",
            RelationType.DiagramFlow => "설명용 연결",
            RelationType.ContainerToGroup => "그룹 구성원 의존성 및 마운트",
            RelationType.GroupVolumeMount => "그룹 컨테이너 볼륨 마운트",
            RelationType.SwarmPublishedPort => "Swarm 공개 포트",
            RelationType.SwarmSecretReference => "Swarm Secret 참조",
            RelationType.SwarmConfigReference => "Swarm Config 참조",
            RelationType.KubernetesOwner => "Kubernetes 소유 관계",
            RelationType.KubernetesSelector => "Kubernetes Selector",
            RelationType.KubernetesVolumeClaim => "Kubernetes PVC 마운트",
            RelationType.KubernetesConfigReference => "Kubernetes ConfigMap 참조",
            RelationType.KubernetesSecretReference => "Kubernetes Secret 참조",
            _ => RelationType.ToString()
        };

        public string MountKindDisplayName => MountKind switch
        {
            MountKind.Bind => "바인드 마운트",
            MountKind.Tmpfs => "tmpfs",
            _ => "이름 있는 볼륨"
        };

        private void NotifyPublishedPortValidationChanged()
        {
            OnPropertyChanged(nameof(PublishedPortValidationMessage));
            OnPropertyChanged(nameof(HasPublishedPortValidationError));
        }

        private void NotifySwarmReferenceValidationChanged()
        {
            OnPropertyChanged(nameof(SwarmReferenceValidationMessage));
            OnPropertyChanged(nameof(HasSwarmReferenceValidationError));
        }

        public string StrokeColor => RelationType switch
        {
            RelationType.KubernetesVolumeClaim => "#E65100",
            RelationType.VolumeMount when MountKind == MountKind.Bind => "#2563EB",
            RelationType.VolumeMount when MountKind == MountKind.Tmpfs => "#7C3AED",
            RelationType.VolumeMount or RelationType.NetworkAttach => "#111111",
            RelationType.SwarmPublishedPort => "#287BAE",
            RelationType.SwarmSecretReference => "#C08A00",
            RelationType.SwarmConfigReference => "#4D7C6F",
            RelationType.KubernetesOwner => "#326CE5",
            RelationType.KubernetesSelector => "#0B8043",
            RelationType.KubernetesConfigReference => "#4D7C6F",
            RelationType.KubernetesSecretReference => "#C08A00",
            _ => "#111111"
        };
        #endregion

        #region Constructor
        public ConnectorViewModel(
            IConnectableItem source,
            IConnectableItem target,
            PortDirection sDir,
            PortDirection tDir,
            IDialogService dialogService)
        {
            Source = source;
            Target = target;
            SourceDir = sDir;
            TargetDir = tDir;
            _dialogService = dialogService;

            // 연결된 대상이 이동하면 경로를 다시 계산합니다.
            // 이 연결선도 즉각적으로 따라가면서 경로를 다시 계산하도록 '위치 변경 이벤트'에 귀를 열어둡니다.
            Attach();

            CalculateRoute(); // 최초 생성 시 경로 계산
        }
        #endregion

        #region Public Methods
        /// <summary>
        /// 선의 출발지나 도착지가 다른 노드로 아예 변경되었을 때 호출됩니다.
        /// </summary>
        public void UpdateConnection(IConnectableItem newSource, PortDirection newSDir, IConnectableItem newTarget, PortDirection newTDir)
        {
            bool endpointsChanged = !ReferenceEquals(Source, newSource) || !ReferenceEquals(Target, newTarget);

            // 기존 대상의 이벤트 구독을 해제합니다.
            // 이렇게 하지 않으면 옛날 노드가 움직일 때마다 이 선이 불필요하게 다시 계산되는 "좀비(Zombie)" 현상이 발생합니다.
            Detach();

            // 새로운 대상으로 교체
            Source = newSource;
            Target = newTarget;
            SourceDir = newSDir;
            TargetDir = newTDir;
            if (endpointsChanged) EndpointsChanged?.Invoke(this, EventArgs.Empty);

            OnPropertyChanged(nameof(Source));
            OnPropertyChanged(nameof(Target));
            OnPropertyChanged(nameof(SourceDir));
            OnPropertyChanged(nameof(TargetDir));

            // 새로운 대상의 이동 이벤트에 다시 귀를 기울입니다.(+=)
            Attach();

            CalculateRoute(); // 교체된 타겟을 기준으로 경로 재계산
            NotifyModified();
        }

        private void NotifyModified()
        {
            if (!_applyingConnectionEdit)
                OnModified?.Invoke(this, EventArgs.Empty);
        }

        internal readonly record struct ConnectionEdit(
            IConnectableItem Source, PortDirection SourceDir, IConnectableItem Target, PortDirection TargetDir,
            RelationType Relation, string? MountPath, MountKind MountKind, bool MountReadOnly, string MountOptions,
            bool IsBidirectional, string SourceLabel, string TargetLabel);

        internal ConnectionEdit CaptureConnectionEdit() =>
            new(Source, SourceDir, Target, TargetDir, RelationType, MountPath, MountKind, MountReadOnly, MountOptions,
                IsBidirectional, SourceDataLabel, TargetDataLabel);

        internal void ApplyConnectionEdit(ConnectionEdit edit)
        {
            _applyingConnectionEdit = true;
            try
            {
                RelationType = edit.Relation;
                MountPath = edit.MountPath;
                MountKind = edit.MountKind;
                MountReadOnly = edit.MountReadOnly;
                MountOptions = edit.MountOptions;
                IsBidirectional = edit.IsBidirectional;
                SourceDataLabel = edit.SourceLabel;
                TargetDataLabel = edit.TargetLabel;
                UpdateConnection(edit.Source, edit.SourceDir, edit.Target, edit.TargetDir);
            }
            finally
            {
                _applyingConnectionEdit = false;
            }
            NotifyModified();
        }

        public void ReverseDirection()
        {
            if (IsBidirectional)
            {
                (_sourceDataLabel, _targetDataLabel) = (_targetDataLabel, _sourceDataLabel);
                OnPropertyChanged(nameof(SourceDataLabel));
                OnPropertyChanged(nameof(TargetDataLabel));
            }

            UpdateConnection(Target, TargetDir, Source, SourceDir);
        }

        public void RefreshRoute() => CalculateRoute();

        internal void Attach()
        {
            if (_isAttached) return;

            Source.OnPositionChanged += OnNodePositionChanged;
            if (!ReferenceEquals(Source, Target))
                Target.OnPositionChanged += OnNodePositionChanged;
            _isAttached = true;
        }

        internal void Detach()
        {
            if (!_isAttached) return;

            Source.OnPositionChanged -= OnNodePositionChanged;
            if (!ReferenceEquals(Source, Target))
                Target.OnPositionChanged -= OnNodePositionChanged;
            _isAttached = false;
        }
        #endregion

        #region Private Routing Methods
        /// <summary>
        /// OrthogonalRouter를 이용해 두 객체 사이의 가장 짧고 꺾임이 자연스러운 경로를 계산합니다.
        /// </summary>
        private void CalculateRoute()
        {
            if (Source == null || Target == null) return;

            ConnectorRoutePlan route = ConnectorRoutePlanner.Calculate(Source, Target);
            SourceDir = route.SourceDirection;
            TargetDir = route.TargetDirection;
            Points = route.Points;

            OnPropertyChanged(nameof(SourcePos));
            OnPropertyChanged(nameof(TargetPos));
            OnPropertyChanged(nameof(SourceLabelX));
            OnPropertyChanged(nameof(SourceLabelY));
            OnPropertyChanged(nameof(TargetLabelX));
            OnPropertyChanged(nameof(TargetLabelY));
            CalculateArrowHeads();
        }

        private Point GetEndpointLabelPosition(bool sourceSide)
        {
            if (Points == null || Points.Count < 2) return new Point();

            Point endpoint = sourceSide ? Points[0] : Points[^1];
            Point adjacent = sourceSide ? Points[1] : Points[^2];
            Vector inward = adjacent - endpoint;
            if (inward.Length <= 0) return endpoint;
            inward.Normalize();

            Point anchor = endpoint + (inward * 22);
            string label = sourceSide ? SourceDisplayLabel : TargetDisplayLabel;
            double estimatedWidth = EstimateLabelWidth(label);
            const double estimatedHeight = 22;

            if (Math.Abs(inward.X) >= Math.Abs(inward.Y))
            {
                double x = inward.X >= 0 ? anchor.X : anchor.X - estimatedWidth;
                double y = IsBidirectional && !sourceSide
                    ? anchor.Y + 4
                    : anchor.Y - estimatedHeight - 4;
                return new Point(x, y);
            }

            double verticalX = IsBidirectional && !sourceSide
                ? anchor.X - estimatedWidth - 8
                : anchor.X + 8;
            double verticalY = inward.Y >= 0 ? anchor.Y : anchor.Y - estimatedHeight;
            return new Point(verticalX, verticalY);
        }

        private static double EstimateLabelWidth(string label)
        {
            if (string.IsNullOrEmpty(label)) return 24;

            double textWidth = label.Sum(character => character > 0xFF ? 10.5 : 6.5);
            return Math.Clamp(textWidth + 10, 24, 150);
        }

        /// <summary>
        /// 선의 가장 끝부분에 그려질 화살표(세모) 모양의 꼭짓점 3개 좌표를 계산합니다.
        /// </summary>
        private void CalculateArrowHeads()
        {
            if (Points == null || Points.Count < 2)
            {
                ArrowPoints = [];
                SourceArrowPoints = [];
                return;
            }

            ArrowPoints = CreateArrowHead(Points[^1], Points[^2]);
            SourceArrowPoints = IsBidirectional
                ? CreateArrowHead(Points[0], Points[1])
                : [];
        }

        private static PointCollection CreateArrowHead(Point tip, Point adjacentPoint)
        {
            Vector direction = tip - adjacentPoint;
            if (direction.Length > 0)
            {
                direction.Normalize();
            }

            double arrowLength = 10;
            double arrowWidth = 4;

            Point basePoint = tip - (direction * arrowLength);
            Vector perpendicular = new Vector(-direction.Y, direction.X);

            return
            [
                tip,
                basePoint + (perpendicular * arrowWidth),
                basePoint - (perpendicular * arrowWidth)
            ];
        }
        #endregion

        #region Event Handlers
        private void OnNodePositionChanged(object? sender, EventArgs e)
        {
            if ((Source as ConnectableItemViewModel)?.ParentSheet?.IsLayoutUpdating == true ||
                (Target as ConnectableItemViewModel)?.ParentSheet?.IsLayoutUpdating == true)
            {
                return;
            }
            CalculateRoute();
        }
        #endregion
    }
}
