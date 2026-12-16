using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Input;
using System.Windows.Media;
using DockerDiagram.ApplicationServices;
using DockerDiagram.Common;
using DockerDiagram.Contracts;
using DockerDiagram.Infrastructure;
using DockerDiagram.Models;

namespace DockerDiagram.ViewModels
{
    /// <summary>
    /// 캔버스 위에서 여러 노드를 묶어주는 **그룹(Group)** 화면 요소를 관리하는 뷰모델 클래스입니다.
    /// 단순히 시각적인 정리를 위한 '일반 폴더(General)' 역할뿐만 아니라, 컨테이너들을 묶어 
    /// 실제 도커 통신망을 구성하고 제어하는 **'도커 네트워크(Network)'**의 핵심 역할도 함께 수행합니다.
    /// </summary>
    public partial class GroupViewModel : ConnectableItemViewModel
    {
        public const double MinimumWidth = 300;
        public const double MinimumHeight = 200;

        #region Fields & Services
        private readonly INetworkService _networkService;
        private readonly IDialogService _dialogService;

        private string _title = "Group";
        private string _driver = "bridge";
        private bool _isDockerConnected = true;
        private int _zIndex;

        private string _borderColor = "#555";
        private string _headerColor = "White";
        private string _headerFontColor = "#333";
        private double _strokeThickness = 2;
        private DoubleCollection? _strokeDashArray = [4, 2];
        private readonly HashSet<NodeViewModel> _layoutAttachedNodes =
            new(ReferenceEqualityComparer.Instance);
        #endregion

        #region Basic Properties
        public string Title
        {
            get => _title;
            set
            {
                if (SetProperty(ref _title, value)) RaiseModified();
            }
        }
        public override string Name
        {
            get => Title;
            set => Title = value;
        }
        public GroupType Type { get; }
        public string Driver
        {
            get => _driver;
            set
            {
                if (SetProperty(ref _driver, value)) RaiseModified();
            }
        } // 네트워크 드라이버 정보
        public string Subnet { get; set; } = "";
        public string Gateway { get; set; } = "";
        public string IpRange { get; set; } = "";
        public bool Internal { get; set; }
        public bool Attachable { get; set; }
        public bool EnableIPv6 { get; set; }
        public bool External { get; set; }
        public string ComposeNetworkName { get; set; } = "";
        public string ComposeRawNetworkYaml { get; set; } = "";
        public Dictionary<string, string> Labels { get; set; } = [];
        public Dictionary<string, string> DriverOptions { get; set; } = [];
        public Dictionary<string, string> AuxAddresses { get; set; } = [];
        public string DockerNetworkName => string.IsNullOrWhiteSpace(ComposeNetworkName) ? Title : ComposeNetworkName;
        internal string DockerNetworkId => Type != GroupType.Network || IsDraft
            ? string.Empty
            : !string.IsNullOrWhiteSpace(RuntimeResourceId)
                ? RuntimeResourceId
                : !string.IsNullOrWhiteSpace(Id) && !Guid.TryParse(Id, out _) ? Id : string.Empty;
        internal string NetworkOptionsKey => string.IsNullOrWhiteSpace(SyncBindingId) ? Id : SyncBindingId;
        public int ZIndex { get => _zIndex; set => SetProperty(ref _zIndex, value); }
        public bool IsDockerConnected
        {
            get => _isDockerConnected;
            set
            {
                if (SetProperty(ref _isDockerConnected, value))
                {
                    OnPropertyChanged(nameof(IsDockerDisconnected));
                }
            }
        }

        public bool IsDockerDisconnected => Type == GroupType.Network && !IsDraft && !IsDockerConnected;

        protected override void OnRuntimeMetadataChanged(string propertyName)
        {
            base.OnRuntimeMetadataChanged(propertyName);
            OnPropertyChanged(nameof(IsDockerDisconnected));
        }

        public NetworkCreateOptions ToNetworkCreateOptions()
        {
            return new NetworkCreateOptions
            {
                Name = Title,
                Driver = string.IsNullOrWhiteSpace(Driver) ? "bridge" : Driver,
                Subnet = Subnet,
                Gateway = Gateway,
                IpRange = IpRange,
                Internal = Internal,
                Attachable = Attachable,
                EnableIPv6 = EnableIPv6,
                External = External,
                ComposeNetworkName = ComposeNetworkName,
                ComposeRawNetworkYaml = ComposeRawNetworkYaml,
                Labels = new Dictionary<string, string>(Labels),
                DriverOptions = new Dictionary<string, string>(DriverOptions),
                AuxAddresses = new Dictionary<string, string>(AuxAddresses)
            };
        }

        public void ApplyNetworkDesignOptions(NetworkCreateOptions options)
        {
            ArgumentNullException.ThrowIfNull(options);
            string previousNetworkName = DockerNetworkName;
            Title = options.Name;
            Driver = string.IsNullOrWhiteSpace(options.Driver) ? "bridge" : options.Driver;
            Subnet = options.Subnet;
            Gateway = options.Gateway;
            IpRange = options.IpRange;
            Internal = options.Internal;
            Attachable = options.Attachable;
            EnableIPv6 = options.EnableIPv6;
            External = options.External;
            ComposeNetworkName = options.ComposeNetworkName;
            ComposeRawNetworkYaml = options.ComposeRawNetworkYaml;
            Labels = new Dictionary<string, string>(options.Labels);
            DriverOptions = new Dictionary<string, string>(options.DriverOptions);
            AuxAddresses = new Dictionary<string, string>(options.AuxAddresses);
            foreach (NodeViewModel node in ContainedNodes.Where(node =>
                         string.Equals(
                             node.ContainerNetworkMode,
                             previousNetworkName,
                             StringComparison.OrdinalIgnoreCase)))
            {
                node.ContainerNetworkMode = DockerNetworkName;
            }
            OnPropertyChanged(nameof(DockerNetworkName));
            OnPropertyChanged(nameof(NetworkSubnetSummary));
            OnPropertyChanged(nameof(NetworkGatewaySummary));
            OnPropertyChanged(nameof(NetworkIPv6Text));
            OnPropertyChanged(nameof(NetworkInternalText));
            OnPropertyChanged(nameof(NetworkAttachableText));
            RaiseModified();
        }
        #endregion

        #region Layout Properties
        public double Area => Width * Height;
        public override bool UsePointRouting => true;

        protected override double NormalizeWidth(double value) =>
            Math.Max(MinimumWidth, value);

        protected override double NormalizeHeight(double value) =>
            Math.Max(MinimumHeight, value);

        protected override void OnBoundsChanged(string propertyName)
        {
            if (propertyName == nameof(X) ||
                propertyName == nameof(Width) ||
                propertyName == nameof(Height))
                ParentSheet?.UpdateGroupLayering();
        }
        #endregion

        #region Design Properties
        public string BorderColor { get => _borderColor; set => SetProperty(ref _borderColor, value); }
        public string HeaderColor { get => _headerColor; set => SetProperty(ref _headerColor, value); }
        public string HeaderFontColor { get => _headerFontColor; set => SetProperty(ref _headerFontColor, value); }
        public double StrokeThickness { get => _strokeThickness; set => SetProperty(ref _strokeThickness, value); }
        public DoubleCollection? StrokeDashArray { get => _strokeDashArray; set => SetProperty(ref _strokeDashArray, value); }
        #endregion

        #region Collections
        // 포함된 노드들
        public ObservableCollection<NodeViewModel> ContainedNodes { get; } = [];
        #endregion

        #region Commands
        public ICommand ArrangeCommand { get; }
        public ICommand StartAllCommand { get; }
        public ICommand StopAllCommand { get; }
        #endregion

        #region Constructor
        /// <summary>
        /// 지정된 위치와 크기, 타입(일반/네트워크)을 바탕으로 새로운 그룹 객체를 생성하고 초기화합니다.
        /// </summary>
        // 그룹 종류는 생성 시 확정합니다.
        public GroupViewModel(double x, double y, double w, double h,
                              INetworkService networkService,
                              IDialogService dialogService,
                              string title = "새 그룹",
                              GroupType type = GroupType.General) // 기본값은 일반 폴더
            : base(x, y, Math.Max(MinimumWidth, w), Math.Max(MinimumHeight, h))
        {
            _networkService = networkService;
            _dialogService = dialogService;

            // 이전 버전이 자동으로 붙인 기본 영문 이름은 사용자 지정 이름으로 보지 않고 한글 기본값으로 이관합니다.
            Title = string.Equals(title, "New Group", StringComparison.Ordinal)
                ? "새 그룹"
                : title;
            Type = type; // 타입 확정!
            if (type == GroupType.Network)
                SyncBindingId = Guid.NewGuid().ToString("N");

            ArrangeCommand = new RelayCommand(_ => ArrangeNodes());
            StartAllCommand = new AsyncRelayCommand(StartAllContainers);
            StopAllCommand = new AsyncRelayCommand(StopAllContainers);

            // 타입이 확정되었으니, 그에 맞는 옷(색상)을 입혀줍니다.
            UpdateAppearance();
            IsDockerConnected = type != GroupType.Network ? true : false;
        }
        #endregion

        #region Appearance Methods
        /// <summary>
        /// 그룹의 타입(일반 폴더 또는 네트워크)에 맞춰 테두리 색상, 배경색, 점선/실선 등의 시각적 디자인을 자동으로 변경합니다.
        /// </summary>
        private void UpdateAppearance()
        {
            if (Type == GroupType.Network)
            {
                BorderColor = "#9B59B6"; // 보라색 실선
                HeaderColor = "#9B59B6";
                HeaderFontColor = "White";
                StrokeThickness = 2;
                StrokeDashArray = null;
            }
            else
            {
                BorderColor = "#555"; // 회색 점선
                HeaderColor = "White";
                HeaderFontColor = "#333";
                StrokeThickness = 2;
                StrokeDashArray = [4, 2];
            }
        }

        public async Task<bool> ReconnectDockerResourceAsync()
        {
            if (Type != GroupType.Network)
            {
                IsDockerConnected = true;
                return true;
            }

            try
            {
                string networkId = DockerNetworkId;
                if (string.IsNullOrWhiteSpace(networkId))
                {
                    _dialogService.ShowInfo(
                        "저장된 Docker 네트워크 ID가 없어 자동으로 연결할 수 없습니다. Docker의 네트워크 상태를 확인한 뒤 시트에 다시 추가해 주세요.",
                        "Reconnect");
                    IsDockerConnected = false;
                    return false;
                }

                var networks = await _networkService.GetNetworksAsync();
                var match = networks.FirstOrDefault(network =>
                    string.Equals(network.Id, networkId, StringComparison.OrdinalIgnoreCase));

                if (match == null)
                {
                    _dialogService.ShowInfo($"Docker에서 '{Title}' 네트워크를 찾지 못했습니다.", "Reconnect");
                    IsDockerConnected = false;
                    return false;
                }

                RuntimeResourceId = match.Id;
                if (!External && string.IsNullOrWhiteSpace(ComposeNetworkName))
                    Title = match.Name;
                else
                    ComposeNetworkName = match.Name;
                Driver = match.Driver;
                IsDockerConnected = true;
                return true;
            }
            catch (Exception ex)
            {
                IsDockerConnected = false;
                _dialogService.ShowError($"Reconnect 실패: {ex.Message}", "Reconnect");
                return false;
            }
        }
        #endregion

        #region Node Management Methods
        /// <summary>
        /// 이 그룹 안에 특정 노드(컨테이너 등)를 포함시킵니다. 
        /// 일반 온라인 시트의 네트워크 그룹은 Docker에 즉시 연결합니다.
        /// 동기화 대상 또는 오프라인 시트에서는 로컬 소속만 바꾸고 이후 계획 적용까지 기다립니다.
        /// </summary>
        public async Task AddNodeAsync(NodeViewModel node, bool isRestoring = false)
        {
            if (!ContainedNodes.Contains(node))
            {
                bool applyToRuntime = ShouldApplyNetworkMembershipToRuntime(node, isRestoring);
                using IDisposable? runtimeMutation = applyToRuntime && Type == GroupType.Network
                    ? ParentSheet?.BeginRuntimeMutation()
                    : null;
                if (CanChangeDockerNetworkMembership(node, applyToRuntime))
                {
                    if (string.IsNullOrWhiteSpace(DockerNetworkId))
                        throw new InvalidOperationException("Docker 네트워크 ID를 확인할 수 없습니다.");
                    if (!await node.ValidateNetworkOptionsBeforeConnectAsync(_networkService, NetworkOptionsKey, DockerNetworkId))
                    {
                        return;
                    }
                }

                // 옵션 검증을 기다리는 동안 리소스 상태가 바뀔 수 있습니다.
                if (CanChangeDockerNetworkMembership(node, applyToRuntime))
                {
                    try
                    {
                        await _networkService.ConnectNetworkAsync(DockerNetworkId, node.ContainerId,
                            node.GetNetworkOptions(this));
                    }
                    catch (Exception ex)
                    {
                        // 1. 도커 엔진 특성상 무시 가능한 에러 (이미 연결된 상태)
                        if (DockerErrorClassifier.IsConflict(ex) && await IsDockerMemberAsync(node))
                        {
                            AppLog.Info($"'{node.Name}' 컨테이너는 이미 '{Title}' 네트워크에 연결되어 있습니다.");
                        }
                        // 2. 🚨 진짜 통신 에러 발생 시 (UI 알림 후 상위로 전파)
                        else
                        {
                            AppLog.Error($"'{node.Name}' 컨테이너의 '{Title}' 네트워크 연결 실패", ex);
                            _dialogService.ShowError($"'{node.Name}' 컨테이너를 '{this.Title}' 네트워크에 연결하는 중 오류가 발생했습니다.\n{ex.Message}", "네트워크 오류");
                            throw; // AsyncRelayCommand나 최상위 이벤트 핸들러가 이 예외를 캐치할 수 있도록 던짐
                        }
                    }
                }

                ContainedNodes.Add(node);
                RaiseModified();
            }
        }

        /// <summary>
        /// 이 그룹에서 특정 노드를 빼냅니다.
        /// 일반 온라인 시트의 네트워크 그룹은 Docker에서 즉시 분리합니다.
        /// 동기화 대상 또는 오프라인 시트에서는 로컬 소속만 바꾸고 이후 계획 적용까지 기다립니다.
        /// </summary>
        public async Task RemoveNodeAsync(NodeViewModel node, bool isRestoring = false)
        {
            if (ContainedNodes.Contains(node))
            {
                bool applyToRuntime = ShouldApplyNetworkMembershipToRuntime(node, isRestoring);
                using IDisposable? runtimeMutation = applyToRuntime && Type == GroupType.Network
                    ? ParentSheet?.BeginRuntimeMutation()
                    : null;
                if (CanChangeDockerNetworkMembership(node, applyToRuntime))
                {
                    if (string.IsNullOrWhiteSpace(DockerNetworkId))
                        throw new InvalidOperationException("Docker 네트워크 ID를 확인할 수 없습니다.");
                    try
                    {
                        await _networkService.DisconnectNetworkAsync(DockerNetworkId, node.ContainerId);
                    }
                    catch (Exception ex)
                    {
                        // 1. 도커 엔진 특성상 무시 가능한 에러 (애초에 연결되어 있지 않은 상태)
                        if (DockerErrorClassifier.IsNotConnected(ex))
                        {
                            AppLog.Info($"'{node.Name}' 컨테이너는 '{Title}' 네트워크에 연결되어 있지 않습니다.");
                        }
                        // 2. 🚨 진짜 통신 에러 발생 시 (UI 알림 후 상위로 전파)
                        else
                        {
                            AppLog.Error($"'{node.Name}' 컨테이너의 '{Title}' 네트워크 해제 실패", ex);
                            _dialogService.ShowError($"'{node.Name}' 컨테이너를 '{this.Title}' 네트워크에서 해제하는 중 오류가 발생했습니다.\n{ex.Message}", "네트워크 오류");
                            throw; // AsyncRelayCommand나 최상위 이벤트 핸들러가 이 예외를 캐치할 수 있도록 던짐
                        }
                    }
                }

                ContainedNodes.Remove(node);
                RaiseModified();
            }
        }

        private bool ShouldApplyNetworkMembershipToRuntime(NodeViewModel node, bool isRestoring) =>
            !isRestoring &&
            (ParentSheet == null ||
             (!ParentSheet.IsRuntimeUnavailable &&
              !IsDraft &&
              !node.IsDraft &&
              ResourceOwnership != DiagramResourceOwnership.LocalOnly &&
              node.ResourceOwnership != DiagramResourceOwnership.LocalOnly));

        private bool CanChangeDockerNetworkMembership(NodeViewModel node, bool applyToRuntime) =>
            applyToRuntime && !IsDraft && Type == GroupType.Network &&
            ResourceKind != RuntimeResourceKind.SwarmOverlayNetwork &&
            !string.IsNullOrEmpty(node.ContainerId);

        internal bool WillChangeDockerNetworkMembership(NodeViewModel node) =>
            CanChangeDockerNetworkMembership(node, ShouldApplyNetworkMembershipToRuntime(node, isRestoring: false));

        private async Task<bool> IsDockerMemberAsync(NodeViewModel node)
        {
            if (_networkService is not IContainerService containers) return false;
            var inspect = await containers.InspectContainerAsync(node.ContainerId);
            return inspect.NetworkSettings?.Networks?.Values.Any(network =>
                string.Equals(network.NetworkID, DockerNetworkId, StringComparison.OrdinalIgnoreCase)) == true;
        }

        /// <summary>
        /// 사용자가 마우스로 그룹 전체를 드래그할 때, 그룹 자체의 위치뿐만 아니라 내부에 포함된 모든 자식 노드들의 위치도 함께 이동시킵니다.
        /// </summary>
        public void MoveBy(double dx, double dy)
        {
            var movingNodes = new HashSet<NodeViewModel>(
                ContainedNodes,
                ReferenceEqualityComparer.Instance);
            movingNodes.UnionWith(_layoutAttachedNodes);

            if (ParentSheet is SheetViewModel sheet)
            {
                var updates = new List<CanvasPositionUpdate>(movingNodes.Count + 1)
                {
                    new(this, X + dx, Y + dy)
                };
                updates.AddRange(movingNodes.Select(node =>
                    new CanvasPositionUpdate(node, node.X + dx, node.Y + dy)));
                sheet.ApplyInteractivePositions(updates);
                return;
            }

            SetPosition(X + dx, Y + dy);
            foreach (NodeViewModel node in movingNodes)
                node.SetPosition(node.X + dx, node.Y + dy);
        }

        public IReadOnlyCollection<NodeViewModel> GetNodesMovedWithGroup()
        {
            var nodes = new HashSet<NodeViewModel>(
                ContainedNodes,
                ReferenceEqualityComparer.Instance);
            nodes.UnionWith(_layoutAttachedNodes);
            return nodes.ToList();
        }

        /// <summary>
        /// Docker 네트워크 멤버십은 바꾸지 않으면서, 자동 배치상 네트워크 내부에 놓인
        /// 보조 노드(예: 볼륨)를 그룹 드래그에만 함께 이동시킵니다.
        /// </summary>
        internal bool IsLayoutAttached(NodeViewModel node) => _layoutAttachedNodes.Contains(node);

        public void SetLayoutAttachedNodes(IEnumerable<NodeViewModel> nodes)
        {
            _layoutAttachedNodes.Clear();
            foreach (NodeViewModel node in nodes)
            {
                if (!ContainedNodes.Contains(node)) _layoutAttachedNodes.Add(node);
            }
        }
        #endregion

        #region Arrangement & Execution Methods
        /// <summary>
        /// 그룹 내부에 포함된 노드와 하위 그룹들을 겹치지 않게 트리(Tree) 구조로 분석하여,
        /// 지정된 열(Column) 개수에 맞춰 예쁘게 바둑판 배열로 자동 정렬합니다.
        /// </summary>
        private void ArrangeNodes()
        {
            if (ContainedNodes.Count == 0) return;

            if (_dialogService.TryShowArrangeDialog(out int cols))
            {
                double padding = 20;
                double headerHeight = 20;
                double gap = 20;
                double nestIndent = 20;

                double maxNodeW = ContainedNodes.Any() ? ContainedNodes.Max(n => n.Width) : 100;
                double maxNodeH = ContainedNodes.Any() ? ContainedNodes.Max(n => n.Height) : 50;

                var allGroups = new List<GroupViewModel> { this };
                if (ParentSheet != null)
                {
                    // 현재 그룹 안에 완전히 포함된 하위 그룹(자식 그룹)들 찾기
                    foreach (var g in ParentSheet.Groups)
                    {
                        if (g != this && g.ContainedNodes.Any() &&
                            g.ContainedNodes.All(n => this.ContainedNodes.Contains(n)))
                        {
                            allGroups.Add(g);
                        }
                    }
                }

                var nodeToGroup = new Dictionary<NodeViewModel, GroupViewModel>();
                foreach (var node in ContainedNodes)
                {
                    var parentGroup = allGroups
                        .Where(g => g.ContainedNodes.Contains(node))
                        .OrderBy(g => g.ContainedNodes.Count)
                        .First();
                    nodeToGroup[node] = parentGroup;
                }

                var groupTree = new Dictionary<GroupViewModel, List<GroupViewModel>>();
                foreach (var g in allGroups) { groupTree[g] = []; }

                foreach (var g in allGroups)
                {
                    if (g == this) continue;
                    var parentGroup = allGroups
                        .Where(p => p != g && p.ContainedNodes.Count > g.ContainedNodes.Count &&
                                    g.ContainedNodes.All(n => p.ContainedNodes.Contains(n)))
                        .OrderBy(p => p.ContainedNodes.Count)
                        .FirstOrDefault() ?? this;

                    groupTree[parentGroup].Add(g);
                }

                int maxDepth = 0;
                void CalcMaxDepth(GroupViewModel g, int currentDepth)
                {
                    maxDepth = Math.Max(maxDepth, currentDepth);
                    foreach (var child in groupTree[g]) CalcMaxDepth(child, currentDepth + 1);
                }
                CalcMaxDepth(this, 0); // 재귀 호출로 트리 최대 깊이 계산

                double globalNodeGridWidth = (cols * maxNodeW) + (gap * (cols - 1));
                double globalNodeStartX = this.X + padding + (maxDepth * nestIndent);

                double LayoutTree(GroupViewModel currentGroup, double startY, int depth)
                {
                    int depthFromBottom = maxDepth - depth;

                    currentGroup.X = globalNodeStartX - padding - (depthFromBottom * nestIndent);
                    currentGroup.Y = startY;
                    currentGroup.Width = globalNodeGridWidth + (padding * 2) + (depthFromBottom * nestIndent * 2);

                    double currentYPos = startY + headerHeight + padding;
                    bool hasElements = false;

                    foreach (var childGroup in groupTree[currentGroup])
                    {
                        currentYPos = LayoutTree(childGroup, currentYPos, depth + 1);
                        hasElements = true;
                    }

                    var directNodes = ContainedNodes.Where(n => nodeToGroup[n] == currentGroup).ToList();
                    if (directNodes.Count != 0)
                    {
                        hasElements = true;
                        int col = 0;
                        foreach (var node in directNodes)
                        {
                            node.X = globalNodeStartX + (col * (maxNodeW + gap));
                            node.Y = currentYPos;

                            col++;
                            if (col >= cols)
                            {
                                col = 0;
                                currentYPos += maxNodeH + gap;
                            }
                        }
                        if (col > 0) currentYPos += maxNodeH + gap;
                    }

                    if (hasElements)
                    {
                        currentYPos -= gap;
                    }

                    currentGroup.Height = currentYPos - startY + padding;

                    return currentGroup.Y + currentGroup.Height + gap;
                }

                // 최상위 루트 노드부터 재귀 정렬 시작
                LayoutTree(this, this.Y, 0);

                this.Width = Math.Max(this.Width, MinimumWidth);
                this.Height = Math.Max(this.Height, MinimumHeight);

                RaiseModified();
            }
        }

        /// <summary>
        /// 그룹에 포함된 모든 컨테이너 노드를 의존성(선 연결) 순서에 맞춰서 순차적으로 시작(Start)합니다.
        /// </summary>
        private Task StartAllContainers() => ControlAllContainersAsync(start: true);

        /// <summary>
        /// 그룹에 포함된 모든 컨테이너 노드를 시작할 때의 역순으로 안전하게 정지(Stop)시킵니다.
        /// </summary>
        private Task StopAllContainers() => ControlAllContainersAsync(start: false);

        private async Task ControlAllContainersAsync(bool start)
        {
            var executionOrder = GetExecutionOrder();
            if (executionOrder == null || executionOrder.Count == 0) return;

            if (!start)
                executionOrder.Reverse();

            var unconfirmed = new List<string>();
            foreach (NodeViewModel node in executionOrder)
            {
                var command = start ? node.StartCommand : node.StopCommand;
                if (command.CanExecute(null))
                {
                    await command.ExecuteAsync(null);
                    await Task.Delay(start ? RuntimeSyncTiming.GroupStartStagger : RuntimeSyncTiming.GroupStopStagger);
                }
                if (!node.IsDockerConnected || node.IsRunning != start)
                    unconfirmed.Add(node.Name);
            }

            string action = start ? "실행" : "정지";
            int confirmed = executionOrder.Count - unconfirmed.Count;
            _dialogService.ShowMessage(unconfirmed.Count == 0
                ? $"전체 {action} 완료"
                : $"{action} 확인 {confirmed}/{executionOrder.Count}\n{action}을 확인하지 못한 컨테이너: {string.Join(", ", unconfirmed)}");
        }

        /// <summary>
        /// 위상 정렬(Topological Sort) 알고리즘을 사용하여 컨테이너 간의 실행 순서(의존성 트리)를 계산합니다.
        /// </summary>
        private List<NodeViewModel>? GetExecutionOrder()
        {
            if (ParentSheet == null) return null;

            var containers = ContainedNodes.Where(n => n.Type == NodeType.Container).ToList();
            if (containers.Count == 0) return null;

            // 의존성을 먼저 방문하고, 방문 중인 노드로 돌아가는 순환 간선만 실행 순서에서 건너뜁니다.
            var members = containers.ToHashSet<NodeViewModel>(ReferenceEqualityComparer.Instance);
            var dependencies = containers.ToDictionary(container => container,
                container => DockerGroupConnections.DependencyTargets(ParentSheet, container)
                    .Where(members.Contains).ToArray());
            var discovered = new HashSet<NodeViewModel>(ReferenceEqualityComparer.Instance);
            var order = new List<NodeViewModel>(containers.Count);
            var pending = new Stack<(NodeViewModel Node, int NextDependency)>();
            foreach (NodeViewModel root in containers)
            {
                if (!discovered.Add(root)) continue;
                pending.Push((root, 0));
                while (pending.TryPop(out var frame))
                {
                    NodeViewModel[] targets = dependencies[frame.Node];
                    if (frame.NextDependency == targets.Length)
                    {
                        order.Add(frame.Node);
                        continue;
                    }

                    NodeViewModel target = targets[frame.NextDependency];
                    pending.Push((frame.Node, frame.NextDependency + 1));
                    if (discovered.Add(target))
                        pending.Push((target, 0));
                }
            }

            return order;
        }
        #endregion
    }
}
