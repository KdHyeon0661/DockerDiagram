using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Input;
using Docker.DotNet.Models;
using DockerDiagram.ApplicationServices;
using DockerDiagram.Common;
using DockerDiagram.Contracts;
using DockerDiagram.Diagram;
using DockerDiagram.Infrastructure;
using DockerDiagram.Models;

namespace DockerDiagram.ViewModels
{
    /// <summary>
    /// 좌측 사이드바의 리소스 탐색기(템플릿, 컨테이너, 이미지 등)를 관리하는 Sub-ViewModel입니다.
    /// </summary>
    public class ResourceExplorerViewModel : ViewModelBase
    {
        private readonly MainViewModel _mainVm;
        private readonly IDockerService _defaultDockerService;
        private readonly IDialogService _dialogService;

        // --- 1. 데이터 컬렉션 ---
        public ObservableCollection<TemplateItem> Templates { get; } = [];
        public ObservableCollection<StackTemplateDefinition> StackTemplates { get; } = [];
        public ObservableCollection<DockerContainer> ExistingContainers { get; } = [];
        public ObservableCollection<DockerVolume> ExistingVolumes { get; } = [];
        public ObservableCollection<DockerNetworkGroup> ExistingNetworks { get; } = [];
        public ObservableCollection<DockerImage> LocalImages { get; } = [];
        public ObservableCollection<DockerComposeProject> ComposeProjects { get; } = [];
        public ObservableCollection<DockerSwarmNode> SwarmNodes { get; } = [];
        public ObservableCollection<SwarmDataResourceSnapshot> SwarmSecrets { get; } = [];
        public ObservableCollection<SwarmDataResourceSnapshot> SwarmConfigs { get; } = [];
        public ObservableCollection<DockerKubernetesNode> KubernetesNodes { get; } = [];
        public ObservableCollection<DockerContainer> KubernetesDeployments { get; } = [];
        public ObservableCollection<DockerContainer> KubernetesReplicaSets { get; } = [];
        public ObservableCollection<DockerContainer> KubernetesServices { get; } = [];
        public ObservableCollection<DockerContainer> KubernetesConfigMaps { get; } = [];
        public ObservableCollection<DockerContainer> KubernetesSecrets { get; } = [];
        public ObservableCollection<DockerContainer> KubernetesIngresses { get; } = [];
        public ObservableCollection<DockerContainer> KubernetesPersistentVolumeClaims { get; } = [];
        public ObservableCollection<ImageSearchResponse> HubSearchResults { get; } = [];

        // --- 2. 검색 및 상태 필드 ---
        private string _containerSearchText = "";
        public string ContainerSearchText { get => _containerSearchText; set { SetProperty(ref _containerSearchText, value); UpdateAvailableItems(); } }

        private string _volumeSearchText = "";
        public string VolumeSearchText { get => _volumeSearchText; set { SetProperty(ref _volumeSearchText, value); UpdateAvailableItems(); } }

        private string _networkSearchText = "";
        public string NetworkSearchText { get => _networkSearchText; set { SetProperty(ref _networkSearchText, value); UpdateAvailableItems(); } }

        private string _imageSearchText = "";
        public string ImageSearchText { get => _imageSearchText; set { SetProperty(ref _imageSearchText, value); UpdateAvailableItems(); } }

        private string _hubSearchTerm = "";
        public string HubSearchTerm { get => _hubSearchTerm; set => SetProperty(ref _hubSearchTerm, value); }

        private bool _isSearchingHub;
        public bool IsSearchingHub { get => _isSearchingHub; set => SetProperty(ref _isSearchingHub, value); }

        private bool _isPulling;
        public bool IsPulling { get => _isPulling; set => SetProperty(ref _isPulling, value); }

        private double _pullProgressValue;
        public double PullProgressValue { get => _pullProgressValue; set => SetProperty(ref _pullProgressValue, value); }

        private string _pullProgressMessage = "";
        public string PullProgressMessage { get => _pullProgressMessage; set => SetProperty(ref _pullProgressMessage, value); }

        private string _lastSyncTime = "Ready";
        public string LastSyncTime { get => _lastSyncTime; set => SetProperty(ref _lastSyncTime, value); }
        public bool IsSwarmRuntime => _mainVm.ActiveSheet?.RuntimeKind == RuntimeKind.DockerSwarm;
        public bool IsKubernetesRuntime => _mainVm.ActiveSheet?.RuntimeKind == RuntimeKind.Kubernetes;
        public bool IsDockerRuntime => !IsSwarmRuntime && !IsKubernetesRuntime;
        public string ResourceHeader => IsSwarmRuntime ? "Swarm Resources" : IsKubernetesRuntime ? "Kubernetes Resources" : "Docker Resources";
        public string PrimaryResourceLabel => IsSwarmRuntime ? "Services" : IsKubernetesRuntime ? "Pods" : "Containers";
        public string PrimaryResourceSearchPlaceholder => IsSwarmRuntime ? "Search services" : IsKubernetesRuntime ? "Search pods" : "Search containers";
        public int KubernetesResourceCount =>
            KubernetesDeployments.Count +
            KubernetesReplicaSets.Count +
            KubernetesServices.Count +
            KubernetesConfigMaps.Count +
            KubernetesSecrets.Count +
            KubernetesIngresses.Count +
            KubernetesPersistentVolumeClaims.Count;

        // --- 3. 로컬 캐시 (필터링 전 원본) ---
        private List<DockerContainer> _rawContainers = [];
        private List<DockerVolume> _rawVolumes = [];
        private List<DockerNetworkGroup> _rawNetworks = [];
        private List<DockerImage> _rawImages = [];
        private List<DockerComposeProject> _rawComposeProjects = [];
        private List<SwarmDataResourceSnapshot> _rawSwarmSecrets = [];
        private List<SwarmDataResourceSnapshot> _rawSwarmConfigs = [];
        private List<DockerContainer> _rawKubernetesDeployments = [];
        private List<DockerContainer> _rawKubernetesReplicaSets = [];
        private List<DockerContainer> _rawKubernetesServices = [];
        private List<DockerContainer> _rawKubernetesConfigMaps = [];
        private List<DockerContainer> _rawKubernetesSecrets = [];
        private List<DockerContainer> _rawKubernetesIngresses = [];
        private List<DockerContainer> _rawKubernetesPersistentVolumeClaims = [];
        private HashSet<string>? _unobservedKubernetesSections;
        private Dictionary<string, int> _usageStats = [];
        private int _availableItemsUpdateDeferral;
        private bool _availableItemsUpdatePending;

        // --- 4. 명령(Commands) ---
        public ICommand DeleteContainerItemCommand { get; }
        public ICommand DeleteVolumeItemCommand { get; }
        public ICommand DeleteNetworkItemCommand { get; }
        public ICommand DeleteSwarmDataResourceItemCommand { get; }
        public ICommand DeleteImageCommand { get; }
        public ICommand TagImageCommand { get; }
        public ICommand PushImageCommand { get; }
        public ICommand SaveImageCommand { get; }
        public ICommand SearchHubCommand { get; }
        public ICommand PullImageCommand { get; }
        public ICommand RefreshRuntimeResourcesCommand { get; }

        public ResourceExplorerViewModel(MainViewModel mainVm, IDockerService defaultDockerService, IDialogService dialogService)
        {
            _mainVm = mainVm;
            _defaultDockerService = defaultDockerService;
            _dialogService = dialogService;

            DeleteContainerItemCommand = new AsyncRelayCommand(DeleteContainerItemAsync);
            DeleteVolumeItemCommand = new AsyncRelayCommand(DeleteVolumeItemAsync);
            DeleteNetworkItemCommand = new AsyncRelayCommand(DeleteNetworkItemAsync);
            DeleteSwarmDataResourceItemCommand = new AsyncRelayCommand(DeleteSwarmDataResourceItemAsync);
            DeleteImageCommand = new AsyncRelayCommand(DeleteImageAsync);
            TagImageCommand = new AsyncRelayCommand(TagImageAsync);
            PushImageCommand = new AsyncRelayCommand(PushImageAsync);
            SaveImageCommand = new AsyncRelayCommand(SaveImageAsync);
            SearchHubCommand = new AsyncRelayCommand(ExecuteSearchHubAsync);
            PullImageCommand = new AsyncRelayCommand(ExecutePullImageAsync);
            RefreshRuntimeResourcesCommand = new AsyncRelayCommand(
                _ => _mainVm.RefreshRuntimeResourcesAsync());

            RefreshTemplates();
            foreach (var template in StackTemplateCatalog.LoadBuiltIn())
                StackTemplates.Add(template);
        }

        // --- 5. 비즈니스 로직 ---

        internal async Task RefreshActiveKubernetesAsync(SheetViewModel sheet, CancellationToken cancellationToken = default)
        {
            IDockerService service = sheet.DockerService;
            if (!IsSyncContextCurrent(sheet, service)) return;

            try
            {
                var inventory = service is DockerApiService dockerApi
                    ? await dockerApi.GetKubernetesInventoryAsync(cancellationToken)
                    : await KubernetesRuntimeInventory.ReadIndividuallyAsync(service, cancellationToken);

                cancellationToken.ThrowIfCancellationRequested();
                if (!IsSyncContextCurrent(sheet, service)) return;

                if (!inventory.AnySectionAvailable)
                    throw new InvalidOperationException("Kubernetes 리소스를 조회할 수 없습니다.");

                string? partialStatus = inventory.FailedSections.Count == 0
                    ? null
                    : $"일부 조회 실패 · {string.Join(", ", inventory.FailedSections)}";
                var failed = inventory.FailedSections.ToHashSet(StringComparer.Ordinal);
                _unobservedKubernetesSections = failed;
                if (!failed.Contains("Pods")) _rawContainers = inventory.Pods;
                if (!failed.Contains("Nodes")) SyncCollection(KubernetesNodes, inventory.Nodes, node => node.Id);
                if (!failed.Contains("Deployments")) _rawKubernetesDeployments = inventory.Deployments;
                if (!failed.Contains("ReplicaSets")) _rawKubernetesReplicaSets = inventory.ReplicaSets;
                if (!failed.Contains("Services")) _rawKubernetesServices = inventory.Services;
                if (!failed.Contains("ConfigMaps")) _rawKubernetesConfigMaps = inventory.ConfigMaps;
                if (!failed.Contains("Secrets")) _rawKubernetesSecrets = inventory.Secrets;
                if (!failed.Contains("Ingresses")) _rawKubernetesIngresses = inventory.Ingresses;
                if (!failed.Contains("PVCs")) _rawKubernetesPersistentVolumeClaims = inventory.Claims;
                _mainVm.SheetManager.SetRuntimeConnectionState(
                    service, RuntimeConnectionState.Connected, partialStatus, RuntimeKind.Kubernetes);

                _rawVolumes = [];
                _rawNetworks = [];
                _rawImages = [];
                SwarmNodes.Clear();
                ClearSwarmDataResources();
                UpdateComposeProjects();
                UpdateAvailableItems();
                UpdateDiagramConnectionStates();
                await RefreshSelectedInspectorDetailsAsync(sheet);
                if (IsSyncContextCurrent(sheet, service))
                    LastSyncTime = partialStatus ?? $"Last updated: {DateTime.Now:HH:mm:ss}";
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                if (!IsSyncContextCurrent(sheet, service)) return;

                _mainVm.SheetManager.SetRuntimeConnectionState(
                    service,
                    RuntimeConnectionState.Disconnected,
                    sheet.Profile.HasKubernetesTarget
                        ? $"Kubernetes 조회 실패 · {ex.GetBaseException().Message}"
                        : "이 시트에 연결할 Kubernetes 컨텍스트를 선택하세요.",
                    RuntimeKind.Kubernetes);
                _rawContainers = [];
                _rawVolumes = [];
                _rawNetworks = [];
                _rawImages = [];
                ComposeProjects.Clear();
                SwarmNodes.Clear();
                ClearSwarmDataResources();
                ClearKubernetesResourceCollections(clearNodes: true);
                UpdateAvailableItems();
                LastSyncTime = "Kubernetes unavailable";
                AppLog.WarningThrottled(
                    "resource-sync-kubernetes", "Kubernetes 리소스 동기화 실패", ex);
            }
        }

        internal void ShowDockerInventory(DockerRuntimeInventory inventory, string status)
        {
            _rawContainers = inventory.Containers ?? [];
            _rawVolumes = inventory.Volumes ?? [];
            _rawNetworks = inventory.Networks ?? [];
            _rawImages = inventory.Images ?? [];
            _rawSwarmSecrets = inventory.Secrets ?? [];
            _rawSwarmConfigs = inventory.Configs ?? [];
            SyncCollection(SwarmNodes, inventory.SwarmNodes ?? [], node => node.Id);

            ClearKubernetesResourceCollections(clearNodes: true);
            UpdateComposeProjects();
            UpdateAvailableItems();
            LastSyncTime = status;
        }

        internal void UpdateDockerDiagramStates(
            ConnectionWorkspaceViewModel workspace,
            DockerRuntimeInventory observed) =>
            UpdateDiagramConnectionStates(
                workspace.Sheets, observed.Containers, observed.Volumes, observed.Networks);

        internal void RemoveDetachedInspectorSelection(SheetViewModel sheet) =>
            _mainVm.Inspector.RemoveDetachedSelection(sheet);

        private bool IsSyncContextCurrent(SheetViewModel? sheet, IDockerService service) =>
            ReferenceEquals(sheet, _mainVm.ActiveSheet) &&
            ReferenceEquals(service, sheet?.DockerService ?? _defaultDockerService);

        /// <summary>
        /// 시트 전환 시 이전 연결의 런타임 목록이 현재 시트의 목록처럼 보이지 않게 합니다.
        /// Docker API는 호출하지 않으며 템플릿과 Docker Hub 검색 결과는 유지합니다.
        /// </summary>
        internal void ResetRuntimeViewWithoutQuery()
        {
            _unobservedKubernetesSections = null;
            _rawContainers = [];
            _rawVolumes = [];
            _rawNetworks = [];
            _rawImages = [];
            _rawComposeProjects.Clear();
            _rawSwarmSecrets = [];
            _rawSwarmConfigs = [];
            _rawKubernetesDeployments.Clear();
            _rawKubernetesReplicaSets.Clear();
            _rawKubernetesServices.Clear();
            _rawKubernetesConfigMaps.Clear();
            _rawKubernetesSecrets.Clear();
            _rawKubernetesIngresses.Clear();
            _rawKubernetesPersistentVolumeClaims.Clear();

            ExistingContainers.Clear();
            ExistingVolumes.Clear();
            ExistingNetworks.Clear();
            LocalImages.Clear();
            ComposeProjects.Clear();
            SwarmNodes.Clear();
            ClearSwarmDataResources();
            ClearKubernetesResourceCollections(clearNodes: true);
            RaiseRuntimeLabelsChanged();
            LastSyncTime = "Docker 리소스 불러오는 중…";
        }

        internal string? GetSelectedContainerId(SheetViewModel? sheet) =>
            _mainVm.Inspector.SelectedElement is NodeViewModel
            {
                Type: NodeType.Container,
                IsSwarmService: false,
                IsKubernetesResource: false,
                IsDraft: false
            } node && ReferenceEquals(node.ParentSheet, sheet) ? node.ContainerId : null;

        internal async Task RefreshSelectedInspectorDetailsAsync(
            SheetViewModel? sheet,
            DockerRuntimeInventory? observed = null,
            bool reuseInventory = true)
        {
            DockerRuntimeInventory? reusable = reuseInventory ? observed : null;
            object? selected = _mainVm.Inspector.SelectedElement;
            if (selected is NodeViewModel selectedNode)
            {
                if (!ReferenceEquals(selectedNode.ParentSheet, sheet) ||
                    !selectedNode.IsDockerConnected ||
                    selectedNode.IsDraft)
                {
                    return;
                }

                if (selectedNode.Type == NodeType.Container)
                {
                    if (selectedNode.IsSwarmService || selectedNode.IsKubernetesResource ||
                        (observed != null && observed.Containers == null))
                        return;

                    // 통계는 별도 2초 타이머가 담당하므로 중복 조회하지 않습니다.
                    await selectedNode.RefreshDetailsAsync(reusable, refreshMonitoring: false);
                }
                else if (selectedNode.Type == NodeType.Volume &&
                         (observed == null || observed.Volumes != null))
                {
                    await selectedNode.RefreshDetailsAsync(reusable, refreshMonitoring: false);
                }

                return;
            }

            if (selected is GroupViewModel selectedNetwork &&
                selectedNetwork.Type == GroupType.Network &&
                ReferenceEquals(selectedNetwork.ParentSheet, sheet) &&
                selectedNetwork.IsDockerConnected &&
                !selectedNetwork.IsDraft &&
                (observed == null || observed.Networks != null))
            {
                await selectedNetwork.RefreshNetworkDetailsAsync();
            }
        }

        public void UpdateAvailableItems()
        {
            if (_availableItemsUpdateDeferral > 0)
            {
                _availableItemsUpdatePending = true;
                return;
            }

            if (_mainVm.Sheets == null) return;
            RaiseRuntimeLabelsChanged();

            // 1. 모든 시트에서 사용 중인 요소들 긁어모으기
            var allNodes = new List<NodeViewModel>();
            foreach (var sheet in _mainVm.Sheets)
            {
                allNodes.AddRange(sheet.Nodes);
                foreach (var group in sheet.Groups)
                {
                    allNodes.AddRange(group.ContainedNodes);
                }
            }

            var usedContainerIds = new HashSet<string>(allNodes.Where(n => n.Type == NodeType.Container).Select(n => n.ContainerId));
            var placed = IsDockerRuntime ? GetPlacedDockerResources() : [];
            var filteredContainers = _rawContainers
                .Where(c => !IsDockerRuntime || !c.IsComposeManaged || c.IsComposeOneOff)
                .Where(c => !placed.Contains(DockerSheetResourceKey.For(c)))
                .Where(c => string.IsNullOrEmpty(ContainerSearchText) || c.Name.Contains(ContainerSearchText, StringComparison.OrdinalIgnoreCase))
                .ToList();
            SyncCollection(ExistingContainers, filteredContainers, c => c.Id);

            var filteredVolumes = _rawVolumes
                .Where(v => !IsDockerRuntime || !v.IsComposeManaged)
                .Where(v => !placed.Contains(DockerSheetResourceKey.For(v)))
                .Where(v => string.IsNullOrEmpty(VolumeSearchText) || v.Name.Contains(VolumeSearchText, StringComparison.OrdinalIgnoreCase))
                .ToList();
            SyncCollection(ExistingVolumes, filteredVolumes, volume => $"{volume.Name}\u001f{volume.RuntimeVersion}");

            var filteredNetworks = _rawNetworks
                .Where(n => !IsDockerRuntime || !n.IsComposeManaged)
                .Where(n => !placed.Contains(DockerSheetResourceKey.For(n)))
                .Where(n => !DockerNetworkSafety.IsProtected(n.Name, n.Ingress))
                .Where(n => string.IsNullOrEmpty(NetworkSearchText) || n.Name.Contains(NetworkSearchText, StringComparison.OrdinalIgnoreCase))
                .ToList();
            SyncCollection(ExistingNetworks, filteredNetworks, n => n.Id);

            var usedSwarmDataIds = new HashSet<string>(
                allNodes
                    .Where(node => node.ResourceKind is RuntimeResourceKind.SwarmSecret or RuntimeResourceKind.SwarmConfig)
                    .Select(node => node.ContainerId)
                    .Where(id => !string.IsNullOrWhiteSpace(id)),
                StringComparer.OrdinalIgnoreCase);
            var usedSwarmSecretNames = new HashSet<string>(
                allNodes.Where(node => node.ResourceKind == RuntimeResourceKind.SwarmSecret).Select(node => node.Name),
                StringComparer.OrdinalIgnoreCase);
            var usedSwarmConfigNames = new HashSet<string>(
                allNodes.Where(node => node.ResourceKind == RuntimeResourceKind.SwarmConfig).Select(node => node.Name),
                StringComparer.OrdinalIgnoreCase);
            SyncCollection(
                SwarmSecrets,
                _rawSwarmSecrets.Where(resource =>
                    !usedSwarmDataIds.Contains(resource.Id) && !usedSwarmSecretNames.Contains(resource.Name)).ToList(),
                resource => resource.Id);
            SyncCollection(
                SwarmConfigs,
                _rawSwarmConfigs.Where(resource =>
                    !usedSwarmDataIds.Contains(resource.Id) && !usedSwarmConfigNames.Contains(resource.Name)).ToList(),
                resource => resource.Id);

            var filteredImages = _rawImages
                .Where(i => string.IsNullOrEmpty(ImageSearchText) || i.Repository.Contains(ImageSearchText, StringComparison.OrdinalIgnoreCase))
                .ToList();
            SyncCollection(LocalImages, filteredImages, i => i.Id);

            SyncCollection(
                KubernetesDeployments,
                FilterKubernetesResources(_rawKubernetesDeployments, usedContainerIds),
                resource => resource.Id);
            SyncCollection(
                KubernetesReplicaSets,
                FilterKubernetesResources(_rawKubernetesReplicaSets, usedContainerIds),
                resource => resource.Id);
            SyncCollection(
                KubernetesServices,
                FilterKubernetesResources(_rawKubernetesServices, usedContainerIds),
                resource => resource.Id);
            SyncCollection(
                KubernetesConfigMaps,
                FilterKubernetesResources(_rawKubernetesConfigMaps, usedContainerIds),
                resource => resource.Id);
            SyncCollection(
                KubernetesSecrets,
                FilterKubernetesResources(_rawKubernetesSecrets, usedContainerIds),
                resource => resource.Id);
            SyncCollection(
                KubernetesIngresses,
                FilterKubernetesResources(_rawKubernetesIngresses, usedContainerIds),
                resource => resource.Id);
            SyncCollection(
                KubernetesPersistentVolumeClaims,
                FilterKubernetesResources(_rawKubernetesPersistentVolumeClaims, usedContainerIds),
                resource => resource.Id);
            OnPropertyChanged(nameof(KubernetesResourceCount));
            UpdateAvailableComposeProjects(placed);
        }

        private List<DockerContainer> FilterKubernetesResources(IEnumerable<DockerContainer> resources, HashSet<string> usedIds)
        {
            return resources
                .Where(resource => !usedIds.Contains(resource.Id))
                .Where(resource => string.IsNullOrWhiteSpace(ContainerSearchText) ||
                                   resource.Name.Contains(ContainerSearchText, StringComparison.OrdinalIgnoreCase) ||
                                   resource.KubernetesKind.Contains(ContainerSearchText, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        private void ClearKubernetesResourceCollections(bool clearNodes)
        {
            _unobservedKubernetesSections = null;
            if (clearNodes)
                KubernetesNodes.Clear();

            _rawKubernetesDeployments.Clear();
            _rawKubernetesReplicaSets.Clear();
            _rawKubernetesServices.Clear();
            _rawKubernetesConfigMaps.Clear();
            _rawKubernetesSecrets.Clear();
            _rawKubernetesIngresses.Clear();
            _rawKubernetesPersistentVolumeClaims.Clear();

            KubernetesDeployments.Clear();
            KubernetesReplicaSets.Clear();
            KubernetesServices.Clear();
            KubernetesConfigMaps.Clear();
            KubernetesSecrets.Clear();
            KubernetesIngresses.Clear();
            KubernetesPersistentVolumeClaims.Clear();
            OnPropertyChanged(nameof(KubernetesResourceCount));
        }

        private void ClearSwarmDataResources()
        {
            _rawSwarmSecrets = [];
            _rawSwarmConfigs = [];
            SwarmSecrets.Clear();
            SwarmConfigs.Clear();
        }

        public IReadOnlyList<SwarmDataResourceSnapshot> GetSwarmDataResources(SwarmDataResourceKind kind) =>
            kind == SwarmDataResourceKind.Secret
                ? _rawSwarmSecrets.ToArray()
                : _rawSwarmConfigs.ToArray();

        internal IReadOnlyList<DockerNetworkGroup> GetSwarmNetworksSnapshot() => _rawNetworks.ToArray();

        internal IDisposable DeferAvailableItemsUpdates()
        {
            _availableItemsUpdateDeferral++;
            return new AvailableItemsUpdateScope(this);
        }

        private void EndAvailableItemsUpdateDeferral()
        {
            if (_availableItemsUpdateDeferral == 0) return;
            _availableItemsUpdateDeferral--;
            if (_availableItemsUpdateDeferral != 0 || !_availableItemsUpdatePending) return;

            _availableItemsUpdatePending = false;
            UpdateAvailableItems();
        }

        private sealed class AvailableItemsUpdateScope : IDisposable
        {
            private ResourceExplorerViewModel? _owner;

            public AvailableItemsUpdateScope(ResourceExplorerViewModel owner) => _owner = owner;

            public void Dispose()
            {
                ResourceExplorerViewModel? owner = Interlocked.Exchange(ref _owner, null);
                owner?.EndAvailableItemsUpdateDeferral();
            }
        }

        private void UpdateComposeProjects()
        {
            if (!IsDockerRuntime)
            {
                _rawComposeProjects.Clear();
                ComposeProjects.Clear();
                return;
            }

            var expandedProjectKeys = _rawComposeProjects
                .Concat(ComposeProjects)
                .Where(project => project.IsDetailsExpanded)
                .Select(project => project.IdentityKey)
                .ToHashSet(StringComparer.Ordinal);

            var projectGroups = _rawContainers.Cast<DockerResource>()
                .Concat(_rawVolumes)
                .Concat(_rawNetworks)
                .Where(resource => resource.IsComposeManaged)
                .Where(resource => resource is not DockerContainer { IsComposeOneOff: true })
                .GroupBy(
                    resource => $"{NormalizeProjectSource(resource.ProjectSource)}\u001F{resource.ComposeProjectName}",
                    StringComparer.OrdinalIgnoreCase)
                .OrderBy(group => group.First().ComposeProjectName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(group => NormalizeProjectSource(group.First().ProjectSource), StringComparer.OrdinalIgnoreCase)
                .ToList();

            _rawComposeProjects.Clear();
            foreach (var projectGroup in projectGroups)
            {
                var sourceResource = projectGroup.First();
                string projectName = sourceResource.ComposeProjectName;
                string source = NormalizeProjectSource(sourceResource.ProjectSource);

                var containers = projectGroup.OfType<DockerContainer>()
                    .OrderBy(container => container.ComposeServiceName, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(container => container.ComposeContainerNumber)
                    .ToList();
                var volumes = projectGroup.OfType<DockerVolume>()
                    .OrderBy(volume => volume.ComposeResourceName, StringComparer.OrdinalIgnoreCase)
                    .ToList();
                var networks = projectGroup.OfType<DockerNetworkGroup>()
                    .OrderBy(network => network.ComposeResourceName, StringComparer.OrdinalIgnoreCase)
                    .ToList();
                var projectSource = containers.Cast<DockerResource>()
                    .Concat(volumes)
                    .Concat(networks)
                    .FirstOrDefault(resource => !string.IsNullOrWhiteSpace(resource.ComposeWorkingDirectory))
                    ?? containers.Cast<DockerResource>().Concat(volumes).Concat(networks).First();

                var project = new DockerComposeProject
                {
                    Name = projectName,
                    WorkingDirectory = projectSource.ComposeWorkingDirectory,
                    ConfigFiles = projectSource.ComposeConfigFiles,
                    Source = source,
                    Containers = containers,
                    Volumes = volumes,
                    Networks = networks
                };
                project.IsDetailsExpanded = expandedProjectKeys.Contains(project.IdentityKey);
                _rawComposeProjects.Add(project);
            }

        }

        private void UpdateAvailableComposeProjects(HashSet<DockerSheetResourceKey> placed)
        {
            if (!IsDockerRuntime)
            {
                ComposeProjects.Clear();
                return;
            }

            var currentRows = ComposeProjects.ToLookup(project => project.IdentityKey, StringComparer.Ordinal);
            var nextRows = new List<DockerComposeProject>();
            foreach (DockerComposeProject project in _rawComposeProjects)
            {
                DockerComposeProject? current = currentRows[project.IdentityKey].FirstOrDefault();
                if (current != null)
                    project.IsDetailsExpanded = current.IsDetailsExpanded;

                DockerComposeProject available = UnplacedComposeResources(project, placed);
                if (available.ResourceCount == 0)
                    continue;

                if (current != null && current.Name == available.Name && current.Source == available.Source &&
                    current.WorkingDirectory == available.WorkingDirectory && current.ConfigFiles == available.ConfigFiles)
                {
                    current.UpdateResources(
                        UpdateComposeResources(current.Containers, available.Containers),
                        UpdateComposeResources(current.Volumes, available.Volumes),
                        UpdateComposeResources(current.Networks, available.Networks));
                    nextRows.Add(current);
                }
                else
                {
                    available.IsDetailsExpanded = project.IsDetailsExpanded;
                    nextRows.Add(available);
                }
            }

            var retainedRows = nextRows.ToHashSet(ReferenceEqualityComparer.Instance);
            for (int index = ComposeProjects.Count - 1; index >= 0; index--)
            {
                if (!retainedRows.Contains(ComposeProjects[index]))
                    ComposeProjects.RemoveAt(index);
            }

            for (int index = 0; index < nextRows.Count; index++)
            {
                DockerComposeProject row = nextRows[index];
                if (index < ComposeProjects.Count && ReferenceEquals(ComposeProjects[index], row))
                    continue;
                int previousIndex = ComposeProjects.IndexOf(row);
                if (previousIndex >= 0)
                    ComposeProjects.Move(previousIndex, index);
                else
                    ComposeProjects.Insert(index, row);
            }
        }

        private static List<T> UpdateComposeResources<T>(List<T> current, List<T> observed) where T : DockerResource
        {
            if (current.Count != observed.Count)
                return observed;
            for (int index = 0; index < current.Count; index++)
            {
                if (DockerSheetResourceKey.For(current[index]) != DockerSheetResourceKey.For(observed[index]))
                    return observed;
            }
            for (int index = 0; index < current.Count; index++)
                DockerResourceCollectionSynchronizer.ApplySnapshot(current[index], observed[index]);
            return current;
        }

        internal HashSet<DockerSheetResourceKey> GetPlacedDockerResources() =>
            _mainVm.Sheets.SelectMany(sheet => sheet.Nodes.Cast<ConnectableItemViewModel>().Concat(sheet.Groups))
                .Select(DockerSheetResourceKey.For).Where(key => key.IsValid).ToHashSet();

        internal static DockerComposeProject UnplacedComposeResources(
            DockerComposeProject project, HashSet<DockerSheetResourceKey> placed) => new()
        {
            Name = project.Name,
            Source = project.Source,
            WorkingDirectory = project.WorkingDirectory,
            ConfigFiles = project.ConfigFiles,
            Containers = project.Containers.Where(container => !placed.Contains(DockerSheetResourceKey.For(container))).ToList(),
            Volumes = project.Volumes.Where(volume => !placed.Contains(DockerSheetResourceKey.For(volume))).ToList(),
            Networks = project.Networks.Where(network => !placed.Contains(DockerSheetResourceKey.For(network))).ToList()
        };

        private static string NormalizeProjectSource(string source)
        {
            return string.IsNullOrWhiteSpace(source) ? "Compose" : source;
        }


        public void UpdateDiagramConnectionStates() =>
            UpdateDiagramConnectionStates(
                _mainVm.Sheets,
                _rawContainers
                    .Concat(_rawKubernetesDeployments)
                    .Concat(_rawKubernetesReplicaSets)
                    .Concat(_rawKubernetesServices)
                    .Concat(_rawKubernetesConfigMaps)
                    .Concat(_rawKubernetesSecrets)
                    .Concat(_rawKubernetesIngresses)
                    .Concat(_rawKubernetesPersistentVolumeClaims)
                    .ToList(),
                _rawVolumes,
                _rawNetworks,
                _unobservedKubernetesSections);

        private static void UpdateDiagramConnectionStates(
            IEnumerable<SheetViewModel> sheets,
            IReadOnlyList<DockerContainer>? containers,
            IReadOnlyList<DockerVolume>? volumes,
            IReadOnlyList<DockerNetworkGroup>? networks,
            IReadOnlySet<string>? unobservedKubernetesSections = null)
        {
            var containersById = containers?.ToLookup(container => container.Id, StringComparer.OrdinalIgnoreCase);
            var volumesByName = volumes?.ToLookup(volume => volume.Name, StringComparer.Ordinal);
            var networksById = networks?.ToLookup(network => network.Id, StringComparer.OrdinalIgnoreCase);
            DateTime verifiedAtUtc = DateTime.UtcNow;

            foreach (var sheet in sheets)
            {
                if ((sheet.SupportsDockerSynchronization && !sheet.IsSyncEnabled) ||
                    sheet.IsRuntimeMutationInProgress || sheet.SyncCondition == SheetSyncCondition.Applying)
                    continue;

                using IDisposable trackingSuppression = sheet.SuppressSynchronizationTracking();
                var bindingsById = sheet.ResourceBindings.ToLookup(binding => binding.BindingId, StringComparer.Ordinal);
                bool kubernetesRelationshipsChanged = false;
                foreach (var node in sheet.Nodes)
                {
                    if (node.BindingState == RuntimeBindingState.Applying ||
                        (node.Type == NodeType.Container && containers == null) ||
                        (node.Type == NodeType.Volume && volumes == null) ||
                        (sheet.RuntimeKind == RuntimeKind.Kubernetes && node.IsKubernetesResource &&
                         unobservedKubernetesSections?.Contains(KubernetesSection(node)) == true))
                        continue;

                    bool preserveDesiredState = ShouldPreserveDesiredState(node);
                    DockerContainer? runtimeContainerMatch = node.Type == NodeType.Container &&
                        !string.IsNullOrWhiteSpace(node.ContainerId)
                        ? containersById?[node.ContainerId].FirstOrDefault(container => MatchesOwnership(sheet, node, container))
                        : null;
                    DockerVolume? volumeMatch = null;
                    if (node.Type == NodeType.Container &&
                        !node.IsSwarmService &&
                        !node.IsKubernetesResource)
                    {
                        DockerContainer? containerMatch = runtimeContainerMatch;

                        if (containerMatch != null)
                        {
                            node.ImageDigest = containerMatch.ImageDigest;
                            if (!preserveDesiredState)
                            {
                                node.ContainerId = containerMatch.Id;
                                node.ImageName = containerMatch.Image;
                                node.PortInfo = containerMatch.Ports;
                                node.ComposeProjectName = containerMatch.ComposeProjectName;
                                node.ComposeProjectIdentity = containerMatch.IsComposeManaged
                                    ? GetContainerProjectIdentity(containerMatch)
                                    : string.Empty;
                                node.ComposeServiceName = containerMatch.ComposeServiceName;
                                node.ComposeContainerNumber = containerMatch.ComposeContainerNumber;
                            }
                            node.ApplyObservedContainerState(
                                connected: true,
                                dockerState: containerMatch.State);
                        }
                    }

                    if (node.IsKubernetesResource && runtimeContainerMatch is { } resource)
                    {
                        node.ApplyRuntimeState(RuntimeConnectionState.Connected,
                            resource.State is "Running" or "Available" or "Bound"
                                ? RuntimeLifecycleState.Running : RuntimeLifecycleState.Stopped,
                            resource.State);
                        node.StatusColor = resource.StateColor;
                        node.KubernetesDesiredReplicas = resource.KubernetesDesiredReplicas;
                        node.KubernetesReadyReplicas = resource.KubernetesReadyReplicas;
                        if (!preserveDesiredState && !string.IsNullOrWhiteSpace(resource.KubernetesRawJson) &&
                            !string.Equals(node.KubernetesPodJsonText, resource.KubernetesRawJson, StringComparison.Ordinal))
                        {
                            node.KubernetesPodJsonText = resource.KubernetesRawJson;
                            kubernetesRelationshipsChanged = true;
                        }
                    }

                    if (node.Type == NodeType.Volume)
                    {
                        volumeMatch = volumesByName?[node.DockerVolumeIdentity]
                            .FirstOrDefault(volume => MatchesOwnership(sheet, node, volume));
                        if (volumeMatch != null && !string.IsNullOrWhiteSpace(node.VolumeRuntimeVersion) &&
                            !string.Equals(node.VolumeRuntimeVersion, volumeMatch.RuntimeVersion, StringComparison.Ordinal))
                            volumeMatch = null;
                        if (volumeMatch != null && !preserveDesiredState)
                            node.Driver = volumeMatch.Driver;
                    }

                    bool isConnected = node.Type switch
                    {
                        NodeType.Container => runtimeContainerMatch != null,
                        NodeType.Volume => volumeMatch != null,
                        NodeType.Internet => true,
                        NodeType.HostPath => true,
                        _ => false
                    };
                    if (node.BindingState == RuntimeBindingState.Draft ||
                        node.ResourceSyncState == DiagramResourceSyncState.CreatePending)
                    {
                        isConnected = false;
                    }
                    else if (node.ResourceOwnership == DiagramResourceOwnership.Managed)
                    {
                        node.BindingState = isConnected
                            ? RuntimeBindingState.Bound
                            : RuntimeBindingState.Missing;
                    }
                    if (node.Type == NodeType.Container &&
                        !node.IsDraft &&
                        !node.IsCreating &&
                        !isConnected)
                    {
                        node.ApplyObservedContainerState(connected: false, dockerState: null);
                    }
                    else
                    {
                        node.SetDockerConnection(isConnected);
                    }
                    if (isConnected &&
                        node.ResourceOwnership == DiagramResourceOwnership.Managed &&
                        node.BindingState != RuntimeBindingState.Applying)
                    {
                        string runtimeId = node.Type == NodeType.Volume
                            ? node.DockerVolumeIdentity
                            : node.ContainerId;
                        MarkRuntimeObservationSynchronized(node,
                            bindingsById[node.SyncBindingId].FirstOrDefault(), runtimeId, verifiedAtUtc);
                    }
                }

                if (kubernetesRelationshipsChanged)
                    KubernetesRelationshipService.RefreshRelationships(sheet);

                foreach (var group in sheet.Groups)
                {
                    if (group.Type != GroupType.Network)
                    {
                        group.IsDockerConnected = true;
                        continue;
                    }

                    if (networks == null || group.BindingState == RuntimeBindingState.Applying)
                        continue;

                    bool preserveDesiredState = ShouldPreserveDesiredState(group);
                    if (group.BindingState == RuntimeBindingState.Draft ||
                        group.ResourceSyncState == DiagramResourceSyncState.CreatePending)
                    {
                        group.IsDockerConnected = false;
                        continue;
                    }

                    string networkId = group.DockerNetworkId;
                    DockerNetworkGroup? networkMatch = string.IsNullOrWhiteSpace(networkId)
                        ? null
                        : networksById?[networkId].FirstOrDefault(network => MatchesOwnership(sheet, group, network));
                    if (networkMatch == null)
                    {
                        group.IsDockerConnected = false;
                        if (group.ResourceOwnership == DiagramResourceOwnership.Managed)
                            group.BindingState = RuntimeBindingState.Missing;
                        continue;
                    }

                    if (!preserveDesiredState)
                    {
                        group.RuntimeResourceId = networkMatch.Id;
                        if (!string.IsNullOrWhiteSpace(networkMatch.Driver))
                            group.Driver = networkMatch.Driver;
                    }
                    if (group.ResourceOwnership == DiagramResourceOwnership.Managed)
                        group.BindingState = RuntimeBindingState.Bound;
                    group.IsDockerConnected = true;
                    if (group.ResourceOwnership == DiagramResourceOwnership.Managed &&
                        group.BindingState != RuntimeBindingState.Applying)
                    {
                        MarkRuntimeObservationSynchronized(group,
                            bindingsById[group.SyncBindingId].FirstOrDefault(), networkMatch.Id, verifiedAtUtc);
                    }
                }
            }
        }

        private static string KubernetesSection(NodeViewModel node) =>
            node.IsKubernetesPod ? "Pods" : node.KubernetesKind switch
            {
                "Pod" => "Pods",
                "Deployment" => "Deployments",
                "ReplicaSet" => "ReplicaSets",
                "Service" => "Services",
                "ConfigMap" => "ConfigMaps",
                "Secret" => "Secrets",
                "Ingress" => "Ingresses",
                "PersistentVolumeClaim" or "PVC" => "PVCs",
                _ => string.Empty
            };

        private static bool ShouldPreserveDesiredState(ConnectableItemViewModel item) =>
            item.BindingState is RuntimeBindingState.Draft or RuntimeBindingState.Applying ||
            HasUnresolvedSyncState(item.ResourceSyncState);

        private static bool HasUnresolvedSyncState(DiagramResourceSyncState state) =>
            state is DiagramResourceSyncState.CreatePending or
                DiagramResourceSyncState.UpdatePending or
                DiagramResourceSyncState.DeletePending or
                DiagramResourceSyncState.Applying or
                DiagramResourceSyncState.Conflict or
                DiagramResourceSyncState.Failed;

        private static void MarkRuntimeObservationSynchronized(
            ConnectableItemViewModel item,
            DiagramResourceBinding? binding,
            string runtimeResourceId,
            DateTime verifiedAtUtc)
        {
            if (HasUnresolvedSyncState(item.ResourceSyncState) ||
                (binding != null && HasUnresolvedSyncState(binding.SyncState)))
                return;

            item.ResourceSyncState = DiagramResourceSyncState.Synchronized;
            item.RuntimeResourceId = runtimeResourceId ?? string.Empty;
            item.HasEverApplied = true;
            item.LastSyncVerifiedAtUtc = verifiedAtUtc;

            if (binding == null)
                return;

            binding.SyncState = DiagramResourceSyncState.Synchronized;
            binding.RuntimeResourceId = runtimeResourceId ?? string.Empty;
            binding.RuntimeResourceName = item.Name;
            binding.HasEverApplied = true;
            binding.LastVerifiedAtUtc = verifiedAtUtc;
            binding.LastError = string.Empty;
        }

        private static bool MatchesOwnership(SheetViewModel sheet, ConnectableItemViewModel item, DockerResource resource) =>
            item.ResourceOwnership != DiagramResourceOwnership.Managed ||
            DiagramSynchronizationOwnership.HasManagedIdentity(resource.Labels, sheet.SheetId, item.SyncBindingId) ||
            IsExplicitlyClaimed(item, resource.Id, resource.Name);

        private static bool IsExplicitlyClaimed(
            ConnectableItemViewModel item,
            string runtimeId,
            string runtimeName) =>
            DiagramSynchronizationOwnership.IsExplicitlyClaimed(
                item.OwnershipLabel,
                !string.IsNullOrWhiteSpace(runtimeId) ? runtimeId : runtimeName) ||
            DiagramSynchronizationOwnership.IsExplicitlyClaimed(
                item.OwnershipLabel,
                runtimeName);

        private static string GetContainerProjectIdentity(DockerContainer container) =>
            DockerComposeProject.CreateIdentityKey(NormalizeProjectSource(container.ProjectSource),
                container.ComposeProjectName, container.ComposeWorkingDirectory, container.ComposeConfigFiles);

        internal async Task DeleteContainerItemAsync(object? param)
        {
            if (_mainVm.ActiveSheet?.IsRuntimeUnavailable == true)
                return;

            if (param is DockerContainer c)
            {
                if (c.IsSwarmService)
                {
                    if (!_dialogService.ShowConfirm(
                            $"Swarm service '{c.Name}'을 클러스터에서 영구 삭제하시겠습니까?",
                            "Remove Swarm Service"))
                    {
                        return;
                    }

                    if ((_mainVm.ActiveSheet?.DockerService ?? _defaultDockerService) is not ISwarmService swarmService)
                    {
                        _dialogService.ShowError("활성 Swarm Manager 연결이 없습니다.", "Remove Swarm Service");
                        return;
                    }

                    try
                    {
                        await swarmService.RemoveSwarmServiceAsync(c.Id);
                        await _mainVm.RefreshRuntimeResourcesAsync();
                    }
                    catch (Exception ex)
                    {
                        _dialogService.ShowError(
                            $"Swarm service 삭제 실패:\n{ex.GetBaseException().Message}",
                            "Remove Swarm Service");
                    }
                    return;
                }

                if (_dialogService.ShowConfirm($"컨테이너 '{c.Name}'을 영구 삭제하시겠습니까?", "확인"))
                {
                    try
                    {
                        var service = (IContainerService)(_mainVm.ActiveSheet?.DockerService ?? _defaultDockerService);
                        await service.RemoveContainerAsync(c.Id);
                        await _mainVm.RefreshRuntimeResourcesAsync();
                    }
                    catch (Exception ex) { _dialogService.ShowMessage($"삭제 실패: {ex.Message}"); }
                }
            }
        }

        private void RaiseRuntimeLabelsChanged()
        {
            OnPropertyChanged(nameof(IsSwarmRuntime));
            OnPropertyChanged(nameof(IsKubernetesRuntime));
            OnPropertyChanged(nameof(IsDockerRuntime));
            OnPropertyChanged(nameof(ResourceHeader));
            OnPropertyChanged(nameof(PrimaryResourceLabel));
            OnPropertyChanged(nameof(PrimaryResourceSearchPlaceholder));
            OnPropertyChanged(nameof(KubernetesResourceCount));
        }

        private async Task DeleteVolumeItemAsync(object? param)
        {
            if (_mainVm.ActiveSheet?.IsRuntimeUnavailable == true)
                return;

            if (param is DockerVolume v)
            {
                var service = (IVolumeService)(_mainVm.ActiveSheet?.DockerService ?? _defaultDockerService);
                if (_dialogService.ShowConfirm($"볼륨 '{v.Name}'을 영구 삭제하시겠습니까?", "확인"))
                {
                    try
                    {
                        var decision = await _mainVm.ConfirmVolumeDockerDeleteAsync(service, v.Name, allowForceAttempt: true);
                        if (!decision.ShouldDelete) return;

                        await DiagramSynchronizationOwnership.RequireVolumeVersionAsync(service, v.Name, v.RuntimeVersion);
                        await service.RemoveVolumeAsync(v.Name, decision.Force);
                        await _mainVm.RefreshRuntimeResourcesAsync();
                    }
                    catch (Exception ex) { _dialogService.ShowMessage($"볼륨 삭제 실패: {ex.Message}"); }
                }
            }
        }

        internal async Task DeleteNetworkItemAsync(object? param)
        {
            if (_mainVm.ActiveSheet?.IsRuntimeUnavailable == true)
                return;

            if (param is DockerNetworkGroup n)
            {
                if (DockerNetworkSafety.IsProtected(n.Name, n.Ingress))
                {
                    _dialogService.ShowMessage($"'{n.Name}'은(는) Docker가 관리하는 네트워크이므로 삭제할 수 없습니다.");
                    return;
                }

                bool isSwarmOverlay = _mainVm.ActiveSheet?.RuntimeKind == RuntimeKind.DockerSwarm;
                string resourceLabel = isSwarmOverlay ? "Swarm overlay network" : "네트워크";
                if (_dialogService.ShowConfirm($"{resourceLabel} '{n.Name}'을 영구 삭제하시겠습니까?", "확인"))
                {
                    try
                    {
                        var service = (INetworkService)(_mainVm.ActiveSheet?.DockerService ?? _defaultDockerService);
                        await service.RemoveNetworkAsync(n.Id);
                        await _mainVm.RefreshRuntimeResourcesAsync();
                    }
                    catch (Exception ex) { _dialogService.ShowMessage($"네트워크 삭제 실패: {ex.Message}"); }
                }
            }
        }

        internal async Task DeleteSwarmDataResourceItemAsync(object? parameter)
        {
            if (_mainVm.ActiveSheet?.IsRuntimeUnavailable == true)
                return;

            if (parameter is not SwarmDataResourceSnapshot resource) return;
            if (!_dialogService.ShowConfirm(
                    $"Swarm {resource.Kind} '{resource.Name}'을 클러스터에서 영구 삭제하시겠습니까?",
                    $"Remove Swarm {resource.Kind}"))
            {
                return;
            }

            if ((_mainVm.ActiveSheet?.DockerService ?? _defaultDockerService) is not ISwarmDataResourceMutationService mutationService)
            {
                _dialogService.ShowError("활성 Swarm Manager 연결이 없습니다.", $"Remove Swarm {resource.Kind}");
                return;
            }

            try
            {
                await mutationService.RemoveSwarmDataResourceAsync(resource.Kind, resource.Id);
                await _mainVm.RefreshRuntimeResourcesAsync();
            }
            catch (Exception ex)
            {
                _dialogService.ShowError(
                    $"Swarm {resource.Kind} 삭제 실패:\n{ex.GetBaseException().Message}",
                    $"Remove Swarm {resource.Kind}");
            }
        }

        private async Task DeleteImageAsync(object? parameter)
        {
            if (parameter is DockerImage img)
            {
                if (_dialogService.ShowConfirm($"이미지 '{img.Repository}'를 삭제하시겠습니까?", "이미지 삭제"))
                {
                    var service = (IImageService)(_mainVm.ActiveSheet?.DockerService ?? _defaultDockerService);
                    try
                    {
                        await service.DeleteImageAsync(img.Id, force: false);
                        await _mainVm.RefreshRuntimeResourcesAsync();
                    }
                    catch (Exception ex)
                    {
                        if (_dialogService.ShowConfirm($"삭제 실패: 이미지가 사용 중일 수 있습니다.\n강제로 삭제하시겠습니까?\n({ex.Message})", "강제 삭제 확인"))
                        {
                            try
                            {
                                await service.DeleteImageAsync(img.Id, force: true);
                                await _mainVm.RefreshRuntimeResourcesAsync();
                            }
                            catch (Exception forceEx) { _dialogService.ShowMessage($"강제 삭제 실패: {forceEx.Message}"); }
                        }
                    }
                }
            }
        }

        private async Task TagImageAsync(object? parameter)
        {
            if (parameter is not DockerImage img) return;

            string sourceImageId = img.Id;
            if (string.IsNullOrWhiteSpace(sourceImageId)) return;
            var service = (IImageService)(_mainVm.ActiveSheet?.DockerService ?? _defaultDockerService);
            if (!_dialogService.TryShowImageTagDialog(GetImageReference(img), img.Repository, img.Tag, out var repository, out var imageTag, out var force)) return;

            try
            {
                await service.TagImageAsync(
                    sourceImageId,
                    repository,
                    imageTag,
                    force,
                    _mainVm.LifetimeToken);
                await _mainVm.RefreshRuntimeResourcesAsync();
                _dialogService.ShowInfo($"이미지 태그를 추가했습니다.\n{repository}:{imageTag}", "Tag Image");
            }
            catch (Exception ex)
            {
                _dialogService.ShowError($"이미지 태그 실패: {ex.Message}", "Tag Image");
            }
        }

        private async Task PushImageAsync(object? parameter)
        {
            if (parameter is not DockerImage img) return;
            if (img.Repository == "<none>" || img.Tag == "<none>")
            {
                _dialogService.ShowInfo("Push 전에 먼저 이미지에 repository와 tag를 붙여 주세요.", "Push Image");
                return;
            }

            if (!_dialogService.TryShowImagePushDialog(
                    img.Repository,
                    img.Tag,
                    out var repository,
                    out var imageTag,
                    out var username,
                    out var password,
                    out var serverAddress))
            {
                return;
            }

            if (!_dialogService.ShowConfirm($"[{repository}:{imageTag}] 이미지를 push할까요?", "Push Image")) return;

            try
            {
                IsPulling = true;
                PullProgressValue = 0;
                PullProgressMessage = "Push 준비 중...";

                var service = (IImageService)(_mainVm.ActiveSheet?.DockerService ?? _defaultDockerService);
                await service.PushImageAsync(
                    repository,
                    imageTag,
                    username,
                    password,
                    serverAddress,
                    _mainVm.LifetimeToken);

                PullProgressValue = 100;
                PullProgressMessage = "Push 완료";
                _dialogService.ShowInfo("이미지 push가 완료되었습니다.", "Push Image");
            }
            catch (OperationCanceledException) when (_mainVm.LifetimeToken.IsCancellationRequested)
            {
                PullProgressMessage = "Push 취소됨";
                AppLog.Info($"이미지 push가 애플리케이션 종료로 취소되었습니다: {repository}:{imageTag}");
            }
            catch (Exception ex)
            {
                PullProgressMessage = "Push 실패";
                _dialogService.ShowError($"이미지 push 실패: {ex.Message}", "Push Image");
            }
            finally
            {
                IsPulling = false;
            }
        }

        private async Task SaveImageAsync(object? parameter)
        {
            if (parameter is not DockerImage img) return;

            string selectedImageId = img.Id;
            var imageRef = GetImageReference(img);
            var service = (IImageService)(_mainVm.ActiveSheet?.DockerService ?? _defaultDockerService);
            var defaultFileName = FileService.MakeSafeFileName(imageRef.Replace(':', '_'), "image") + ".tar";
            var path = _dialogService.ShowSaveFileDialog(
                "Tar file (*.tar)|*.tar|All files (*.*)|*.*",
                ".tar",
                defaultFileName,
                "Save Docker Image");

            if (string.IsNullOrWhiteSpace(path)) return;

            try
            {
                await service.SaveImageAsync(imageRef, selectedImageId, path, _mainVm.LifetimeToken);
                _dialogService.ShowInfo($"이미지를 저장했습니다.\n{path}", "Save Image");
            }
            catch (OperationCanceledException) when (_mainVm.LifetimeToken.IsCancellationRequested)
            {
                AppLog.Info($"이미지 저장이 애플리케이션 종료로 취소되었습니다: {imageRef}");
            }
            catch (Exception ex)
            {
                _dialogService.ShowError($"이미지 save 실패: {ex.Message}", "Save Image");
            }
        }

        private async Task ExecuteSearchHubAsync(object? parameter)
        {
            if (string.IsNullOrWhiteSpace(HubSearchTerm)) return;
            IsSearchingHub = true;
            HubSearchResults.Clear();
            try
            {
                var service = (IImageService)(_mainVm.ActiveSheet?.DockerService ?? _defaultDockerService);
                var results = await service.SearchImagesAsync(HubSearchTerm);
                foreach (var res in results) HubSearchResults.Add(res);
            }
            catch (Exception ex) { _dialogService.ShowError($"검색 중 오류가 발생했습니다: {ex.Message}", "검색 실패"); }
            finally { IsSearchingHub = false; }
        }

        private async Task ExecutePullImageAsync(object? parameter)
        {
            if (parameter is not ImageSearchResponse selectedImage) return;
            string targetImage = selectedImage.Name;
            string targetTag = "latest";

            if (!_dialogService.ShowConfirm($"[{targetImage}:{targetTag}] 이미지를 다운로드하시겠습니까?", "이미지 Pull")) return;

            IsPulling = true;
            PullProgressValue = 0;
            PullProgressMessage = "다운로드 준비 중...";

            try
            {
                var service = (IImageService)(_mainVm.ActiveSheet?.DockerService ?? _defaultDockerService);
                var progress = new Progress<JSONMessage>(message =>
                {
                    PullProgressMessage = $"{message.Status} {message.ProgressMessage}";
                    if (message.Progress != null && message.Progress.Total > 0)
                        PullProgressValue = ((double)message.Progress.Current / message.Progress.Total) * 100;
                });

                await service.PullImageWithProgressAsync(
                    targetImage,
                    targetTag,
                    progress,
                    cancellationToken: _mainVm.LifetimeToken);

                PullProgressValue = 100;
                PullProgressMessage = "다운로드 완료!";
                _dialogService.ShowInfo($"[{targetImage}] 이미지 다운로드가 완료되었습니다.", "Pull 성공");

                await _mainVm.RefreshRuntimeResourcesAsync();
            }
            catch (OperationCanceledException) when (_mainVm.LifetimeToken.IsCancellationRequested)
            {
                PullProgressMessage = "다운로드 취소됨";
                AppLog.Info($"이미지 다운로드가 애플리케이션 종료로 취소되었습니다: {targetImage}:{targetTag}");
            }
            catch (Exception ex)
            {
                _dialogService.ShowError($"이미지 다운로드 실패: {ex.Message}", "Pull 오류");
                PullProgressMessage = "오류 발생";
            }
            finally { IsPulling = false; }
        }

        public void RegisterTemplateUsage(string imageName)
        {
            if (string.IsNullOrEmpty(imageName)) return;
            if (!_usageStats.ContainsKey(imageName)) _usageStats[imageName] = 0;
            _usageStats[imageName]++;
            RefreshTemplates();
        }

        private static string GetImageReference(DockerImage image)
        {
            if (!string.IsNullOrWhiteSpace(image.Repository) &&
                !string.IsNullOrWhiteSpace(image.Tag) &&
                image.Repository != "<none>" &&
                image.Tag != "<none>")
            {
                return $"{image.Repository}:{image.Tag}";
            }

            return image.Id;
        }

        private void RefreshTemplates()
        {
            Templates.Clear();
            Templates.Add(new TemplateItem { Name = "Nginx Web", Image = "nginx:latest", Type = NodeType.Container, IsDefault = true });
            Templates.Add(new TemplateItem { Name = "Redis DB", Image = "redis:alpine", Type = NodeType.Container, IsDefault = true });
            Templates.Add(new TemplateItem { Name = "Ubuntu OS", Image = "ubuntu:latest", Type = NodeType.Container, IsDefault = true });

            var frequents = _usageStats.OrderByDescending(kv => kv.Value).Take(3);
            foreach (var f in frequents) Templates.Add(new TemplateItem { Name = f.Key, Image = f.Key, Type = NodeType.Container, IsDefault = false });
        }

        // 화면 깜빡임 방지용 스마트 컬렉션 동기화 로직
        private static void SyncCollection<T>(ObservableCollection<T> uiCollection, List<T> newItems, Func<T, string> keySelector)
            where T : notnull =>
            DockerResourceCollectionSynchronizer.Sync(uiCollection, newItems, keySelector);
    }

    internal static class DockerResourceCollectionSynchronizer
    {
        internal static void Sync<T>(
            ObservableCollection<T> uiCollection,
            IReadOnlyList<T> newItems,
            Func<T, string> keySelector)
            where T : notnull
        {
            ArgumentNullException.ThrowIfNull(uiCollection);
            ArgumentNullException.ThrowIfNull(newItems);
            ArgumentNullException.ThrowIfNull(keySelector);

            var latestByKey = new Dictionary<string, T>(StringComparer.Ordinal);
            foreach (T newItem in newItems)
                latestByKey[keySelector(newItem)] = newItem;

            var toRemove = uiCollection
                .Where(item => !latestByKey.ContainsKey(keySelector(item)))
                .ToList();
            foreach (T item in toRemove)
                uiCollection.Remove(item);

            var currentKeys = new HashSet<string>(uiCollection.Select(keySelector), StringComparer.Ordinal);
            foreach (T newItem in newItems)
            {
                if (currentKeys.Add(keySelector(newItem)))
                    uiCollection.Add(newItem);
            }

            foreach (T currentItem in uiCollection)
            {
                if (latestByKey.TryGetValue(keySelector(currentItem), out T? latestItem) && latestItem is not null)
                    ApplySnapshot(currentItem, latestItem);
            }
        }

        internal static void ApplySnapshot(object currentItem, object latestItem)
        {
            if (ReferenceEquals(currentItem, latestItem)) return;

            if (currentItem is DockerResource currentResource && latestItem is DockerResource latestResource)
            {
                currentResource.Id = latestResource.Id;
                currentResource.Name = latestResource.Name;
                currentResource.StateColor = latestResource.StateColor;
                currentResource.ComposeProjectName = latestResource.ComposeProjectName;
                currentResource.ComposeResourceName = latestResource.ComposeResourceName;
                currentResource.ComposeWorkingDirectory = latestResource.ComposeWorkingDirectory;
                currentResource.ComposeConfigFiles = latestResource.ComposeConfigFiles;
                currentResource.ProjectSource = latestResource.ProjectSource;
                if (currentResource.Labels.Count != latestResource.Labels.Count ||
                    latestResource.Labels.Any(label =>
                        !currentResource.Labels.TryGetValue(label.Key, out string? value) || value != label.Value))
                {
                    currentResource.Labels = new Dictionary<string, string>(
                        latestResource.Labels, StringComparer.OrdinalIgnoreCase);
                }
            }

            switch (currentItem, latestItem)
            {
                case (DockerContainer currentContainer, DockerContainer latestContainer):
                    currentContainer.Image = latestContainer.Image;
                    currentContainer.ImageDigest = latestContainer.ImageDigest;
                    currentContainer.ObservedMounts = latestContainer.ObservedMounts;
                    currentContainer.ObservedNetworks = latestContainer.ObservedNetworks;
                    currentContainer.State = latestContainer.State;
                    currentContainer.Ports = latestContainer.Ports;
                    currentContainer.ComposeServiceName = latestContainer.ComposeServiceName;
                    currentContainer.ComposeContainerNumber = latestContainer.ComposeContainerNumber;
                    currentContainer.IsComposeOneOff = latestContainer.IsComposeOneOff;
                    currentContainer.IsSwarmService = latestContainer.IsSwarmService;
                    currentContainer.SwarmMode = latestContainer.SwarmMode;
                    currentContainer.SwarmDesiredReplicas = latestContainer.SwarmDesiredReplicas;
                    currentContainer.SwarmRunningReplicas = latestContainer.SwarmRunningReplicas;
                    currentContainer.IsKubernetesPod = latestContainer.IsKubernetesPod;
                    currentContainer.KubernetesKind = latestContainer.KubernetesKind;
                    currentContainer.KubernetesApiResource = latestContainer.KubernetesApiResource;
                    currentContainer.KubernetesApiVersion = latestContainer.KubernetesApiVersion;
                    currentContainer.KubernetesNamespace = latestContainer.KubernetesNamespace;
                    currentContainer.KubernetesNodeName = latestContainer.KubernetesNodeName;
                    currentContainer.KubernetesReady = latestContainer.KubernetesReady;
                    currentContainer.KubernetesRestarts = latestContainer.KubernetesRestarts;
                    currentContainer.KubernetesDesiredReplicas = latestContainer.KubernetesDesiredReplicas;
                    currentContainer.KubernetesReadyReplicas = latestContainer.KubernetesReadyReplicas;
                    currentContainer.KubernetesPodIp = latestContainer.KubernetesPodIp;
                    currentContainer.KubernetesRawJson = latestContainer.KubernetesRawJson;
                    break;
                case (DockerVolume currentVolume, DockerVolume latestVolume):
                    currentVolume.Driver = latestVolume.Driver;
                    break;
                case (DockerNetworkGroup currentNetwork, DockerNetworkGroup latestNetwork):
                    currentNetwork.Driver = latestNetwork.Driver;
                    currentNetwork.Scope = latestNetwork.Scope;
                    currentNetwork.Ingress = latestNetwork.Ingress;
                    break;
                case (DockerSwarmNode currentSwarmNode, DockerSwarmNode latestSwarmNode):
                    currentSwarmNode.Hostname = latestSwarmNode.Hostname;
                    currentSwarmNode.Role = latestSwarmNode.Role;
                    currentSwarmNode.Availability = latestSwarmNode.Availability;
                    currentSwarmNode.Status = latestSwarmNode.Status;
                    currentSwarmNode.Address = latestSwarmNode.Address;
                    currentSwarmNode.ManagerStatus = latestSwarmNode.ManagerStatus;
                    currentSwarmNode.EngineVersion = latestSwarmNode.EngineVersion;
                    break;
                case (DockerKubernetesNode currentKubernetesNode, DockerKubernetesNode latestKubernetesNode):
                    currentKubernetesNode.Role = latestKubernetesNode.Role;
                    currentKubernetesNode.Status = latestKubernetesNode.Status;
                    currentKubernetesNode.Version = latestKubernetesNode.Version;
                    currentKubernetesNode.InternalIp = latestKubernetesNode.InternalIp;
                    currentKubernetesNode.OsImage = latestKubernetesNode.OsImage;
                    break;
                case (DockerImage currentImage, DockerImage latestImage):
                    currentImage.Id = latestImage.Id;
                    currentImage.Repository = latestImage.Repository;
                    currentImage.Tag = latestImage.Tag;
                    currentImage.Size = latestImage.Size;
                    break;
            }
        }
    }
}
