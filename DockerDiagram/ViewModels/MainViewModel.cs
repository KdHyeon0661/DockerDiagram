using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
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
    /// 애플리케이션의 하위 ViewModel을 조정하고 Docker 리소스와 다이어그램 사이의 작업을 처리합니다.
    /// </summary>
    public partial class MainViewModel : ViewModelBase, IDisposable
    {
        private readonly IDockerService _defaultDockerService;
        private readonly IDialogService _dialogService;
        internal IDockerServiceFactory DockerServiceFactory { get; }
        private DockerSyncCoordinator? _dockerSync;
        private readonly DiagramHistoryService _diagramHistory;
        private readonly ResourceCreationNameService _resourceNames;
        internal DiagramSynchronizationPlanner SynchronizationPlanner { get; } = new();
        internal DiagramSynchronizationExecutor SynchronizationExecutor { get; }
        private readonly Dictionary<IResidualCleanupSource, Action<ResidualCleanupOperation>> _residualCleanupSources =
            new(ReferenceEqualityComparer.Instance);

        // =========================================================
        // 하위 ViewModel
        // =========================================================
        public SheetManagerViewModel SheetManager { get; }
        public ToolboxViewModel Toolbox { get; }
        public ResourceExplorerViewModel Explorer { get; }
        public InspectorViewModel Inspector { get; }
        public UndoRedoManagerViewModel History { get; }
        public IResidualResourceCleanupService ResidualCleanup { get; }
        public int PendingResidualCleanupCount => ResidualCleanup
            .GetOperations()
            .Sum(operation => operation.UnresolvedCount);
        public bool HasPendingResidualCleanup => PendingResidualCleanupCount > 0;

        private RuntimeUiProfile _activeRuntimeUi = RuntimeUiProfiles.For(RuntimeKind.DockerEngine);
        public RuntimeUiProfile ActiveRuntimeUi
        {
            get => _activeRuntimeUi;
            private set => SetProperty(ref _activeRuntimeUi, value);
        }

        // =========================================================
        // 기존 UI 바인딩을 위한 위임 속성
        // =========================================================
        public ObservableCollection<ConnectionWorkspaceViewModel> Workspaces => SheetManager.Workspaces;
        public ObservableCollection<SheetViewModel> Sheets => SheetManager.Sheets;
        public IEnumerable<SheetViewModel> AllSheets => SheetManager.AllSheets;
        public SheetViewModel? ActiveSheet
        {
            get => SheetManager.ActiveSheet;
            set => SheetManager.ActiveSheet = value;
        }
        public bool IsModified
        {
            get => SheetManager.IsModified;
            set => SheetManager.IsModified = value;
        }
        public string? CurrentFilePath
        {
            get => SheetManager.CurrentFilePath;
            set => SheetManager.CurrentFilePath = value;
        }

        internal void RefreshRuntimeUiProfile()
        {
            if (ActiveSheet != null)
                AttachResidualCleanupSheet(ActiveSheet);
            RuntimeKind runtimeKind = ActiveSheet?.RuntimeKind
                                      ?? SheetManager.ActiveWorkspace?.RuntimeKind
                                      ?? RuntimeKind.DockerEngine;
            ActiveRuntimeUi = RuntimeUiProfiles.For(runtimeKind);
        }

        // =========================================================
        // 🐳 도커 서비스 동적 할당 프로퍼티 (현재 시트에 맞춰 통신)
        // =========================================================
        private IContainerService _containerService => ActiveSheet?.DockerService ?? _defaultDockerService;
        private IVolumeService _volumeService => ActiveSheet?.DockerService ?? _defaultDockerService;
        private INetworkService _networkService => ActiveSheet?.DockerService ?? _defaultDockerService;
        private IImageService _imageService => ActiveSheet?.DockerService ?? _defaultDockerService;

        private static bool ShouldDeferDiagramResourceMutation(SheetViewModel sheet) =>
            sheet.IsRuntimeUnavailable || !sheet.IsSyncEnabled;

        internal async Task ReviewLegacyNetworkBaselinesAsync(SheetViewModel sheet)
        {
            const string title = "네트워크 기준 검토";
            try
            {
                DiagramSyncPlan plan = await SynchronizationPlanner.BuildPlanAsync(sheet, LifetimeToken);
                if (!plan.IsConnectionAvailable || plan.IsStale)
                {
                    _dialogService.ShowError(plan.ConnectionMessage, title);
                    return;
                }

                var candidates = plan.Items.Where(item => item.LegacyNetworkBaselineDetails != null).ToArray();
                if (candidates.Length == 0)
                {
                    _dialogService.ShowInfo("검토할 구버전 네트워크 기준이 없습니다.", title);
                    return;
                }

                var approved = new HashSet<string>(StringComparer.Ordinal);
                foreach (DiagramSyncPlanItem item in candidates)
                {
                    if (_dialogService.ShowConfirm($"{item.ResourceName}의 현재 Docker 네트워크 설정입니다.\n\n" +
                            $"{item.LegacyNetworkBaselineDetails}\n\n" +
                            "구버전 파일에는 비교할 이전 설정이 없습니다. 현재 설정을 확인했다면 다음 비교의 기준으로 기록할까요? Docker에는 변경을 적용하지 않습니다.", title))
                        approved.Add(item.BindingId);
                }

                if (approved.Count == 0) return;
                if (await SynchronizationPlanner.RecordReviewedLegacyNetworkBaselinesAsync(sheet, plan, approved, LifetimeToken))
                {
                    IsModified = true;
                    _dialogService.ShowInfo($"네트워크 기준 {approved.Count}개를 기록했습니다. 필요한 Docker 작업은 다시 비교한 뒤 진행할 수 있습니다.", title);
                }
                else
                    _dialogService.ShowError("검토 중 시트 또는 Docker 설정이 바뀌었습니다. 현재 설정을 다시 확인해 주세요.", title);
            }
            catch (OperationCanceledException) when (LifetimeToken.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                _dialogService.ShowError(ex.GetBaseException().Message, title);
            }
        }

        private readonly HashSet<SheetViewModel> _synchronizationReviews = [];

        internal Task<bool> ReconnectDockerAsync(SheetViewModel sheet) =>
            _dockerSync?.ReconnectAsync(sheet) ?? Task.FromResult(false);

        internal Task<bool> EnableSheetSynchronizationAsync(SheetViewModel sheet) =>
            ReviewAndApplyDockerSynchronizationAsync(sheet, enableSynchronization: true);

        internal async Task<bool> ReviewAndApplyDockerSynchronizationAsync(
            SheetViewModel sheet, bool enableSynchronization = false)
        {
            const string title = "Docker 변경 비교";
            if (!sheet.SupportsDockerSynchronization ||
                (enableSynchronization ? sheet.IsSyncEnabled : !sheet.CanReviewDockerSynchronization) ||
                sheet.IsRuntimeMutationInProgress || sheet.Nodes.Any(node => node.IsBusyCreating) ||
                !SheetManager.AllSheets.Contains(sheet) || !_synchronizationReviews.Add(sheet))
                return false;

            bool participationChanged = false;
            bool applied = false;
            try
            {
                DiagramSyncPlan plan;
                DiagramSyncExecutionResult result;
                using (sheet.BeginRuntimeMutation())
                {
                    long projectVersion = SheetManager.ModificationVersion;
                    var preparation = enableSynchronization ? sheet.BuildSynchronizationPreparation() : null;
                    plan = await SynchronizationPlanner.BuildPlanAsync(sheet, preparation, LifetimeToken);
                    if (!SheetManager.AllSheets.Contains(sheet) || LifetimeToken.IsCancellationRequested)
                        return false;
                    if (preparation != null && !plan.IsConnectionAvailable)
                    {
                        _dialogService.ShowError(plan.ConnectionMessage, title);
                        return false;
                    }

                    if (!_dialogService.ReviewDockerSynchronizationPlan(plan) || !plan.CanApply ||
                        !SheetManager.AllSheets.Contains(sheet))
                        return false;

                    if (preparation != null)
                    {
                        if (!await ReconnectDockerAsync(sheet))
                        {
                            _dialogService.ShowError("Docker 엔진에 연결할 수 없습니다. 연결 상태를 확인한 뒤 다시 시도해 주세요.", title);
                            return false;
                        }
                        if (LifetimeToken.IsCancellationRequested || !SheetManager.AllSheets.Contains(sheet))
                            return false;
                        if (projectVersion != SheetManager.ModificationVersion || sheet.IsSyncEnabled ||
                            plan.DesiredRevision != sheet.NextDesiredRevision ||
                            plan.AppliedRevision != sheet.AppliedRevision)
                        {
                            _dialogService.ShowInfo("비교 중 시트가 변경되었습니다. 다시 비교하세요.", title);
                            return false;
                        }

                        sheet.SyncParticipation = SheetSyncParticipation.Included;
                        participationChanged = true;
                        sheet.ApplySynchronizationPreparation(preparation);
                    }
                    if (sheet.IsRuntimeUnavailable)
                        return false;

                    result = await SynchronizationExecutor.ApplyAsync(sheet, plan, cancellationToken: LifetimeToken);
                }

                if (!result.IsSuccessful)
                {
                    _dialogService.ShowError(result.SummaryMessage, title);
                    return false;
                }

                applied = true;
                IsModified = true;
                if (participationChanged)
                    RefreshRuntimeSynchronizationForActiveSheet();
                await sheet.NotifyRuntimeResourcesChangedAsync();
                if (plan.HasChanges)
                    _dialogService.ShowInfo(result.SummaryMessage, title);
                return true;
            }
            catch (OperationCanceledException) when (LifetimeToken.IsCancellationRequested)
            {
                return false;
            }
            catch (Exception ex)
            {
                _dialogService.ShowError(ex.GetBaseException().Message, title);
                return false;
            }
            finally
            {
                if (participationChanged && !applied && SheetManager.AllSheets.Contains(sheet))
                    sheet.SyncParticipation = SheetSyncParticipation.Excluded;
                _synchronizationReviews.Remove(sheet);
            }
        }

        internal async Task ClearSheetContentsWithSynchronizationAsync(SheetViewModel sheet)
        {
            if (sheet.IsDiagramInteractionLocked)
                return;

            DiagramResourceBinding[] managedBindings = sheet.ResourceBindings
                .Where(binding => binding.Ownership == DiagramResourceOwnership.Managed &&
                                  (binding.HasEverApplied || !string.IsNullOrWhiteSpace(binding.RuntimeResourceId)))
                .ToArray();
            if (managedBindings.Length == 0)
            {
                SheetManager.ClearSheetContents(sheet);
                return;
            }

            if (!_dialogService.ShowConfirm(
                    $"'{sheet.Title}' 시트의 Docker 리소스와 다이어그램 항목을 모두 삭제하시겠습니까?",
                    "시트 비우기"))
            {
                return;
            }

            using (sheet.SuppressSynchronizationTracking())
            {
                var managedIds = managedBindings
                    .Select(binding => binding.BindingId)
                    .ToHashSet(StringComparer.Ordinal);
                foreach (DiagramResourceBinding binding in managedBindings)
                    binding.SyncState = DiagramResourceSyncState.DeletePending;
                foreach (ConnectableItemViewModel item in sheet.Nodes.Cast<ConnectableItemViewModel>().Concat(sheet.Groups))
                {
                    if (managedIds.Contains(item.SyncBindingId))
                        item.ResourceSyncState = DiagramResourceSyncState.DeletePending;
                }
            }
            sheet.MarkSynchronizationDirty();

            try
            {
                DiagramSyncPlan plan = await SynchronizationPlanner.BuildPlanAsync(sheet, LifetimeToken);
                if (!plan.CanApply)
                {
                    _dialogService.ShowError("Docker 리소스 상태를 확인할 수 없어 시트를 비우지 않았습니다.", "시트 비우기");
                    return;
                }

                DiagramSyncExecutionResult result = await SynchronizationExecutor.ApplyAsync(
                    sheet,
                    plan,
                    cancellationToken: LifetimeToken);
                if (!result.IsSuccessful)
                {
                    _dialogService.ShowError(result.SummaryMessage, "시트 비우기");
                    return;
                }

                using (sheet.SuppressSynchronizationTracking())
                    sheet.ClearContents();
                Inspector.ClearSelection();
                IsModified = true;
                await RefreshRuntimeResourcesAsync();
            }
            catch (Exception ex)
            {
                _dialogService.ShowError(
                    $"시트를 비우지 못했습니다.\n{ex.GetBaseException().Message}",
                    "시트 비우기");
            }
        }

        private bool EnsureStandaloneDockerDesignSheet(SheetViewModel sheet, string action)
        {
            if (sheet.RuntimeKind == RuntimeKind.DockerEngine)
                return true;

            _dialogService.ShowInfo(
                $"{action}은(는) Standalone Docker 시트에서만 사용할 수 있습니다.",
                "런타임 확인");
            return false;
        }

        private bool _disposed;
        private readonly ApplicationLifetimeCoordinator _lifetime = new();
        internal CancellationToken LifetimeToken => _lifetime.Token;
        private readonly object _initializationSync = new();
        private Task? _initializationTask;

        // =========================================================
        // 🚀 생성자 (앱 시작 시 초기화)
        // =========================================================
        public MainViewModel(IDockerService dockerService, IDialogService dialogService, IDockerServiceFactory dockerServiceFactory)
            : this(dockerService, dialogService, dockerServiceFactory, startRuntimeSync: false)
        {
        }

        internal MainViewModel(
            IDockerService dockerService,
            IDialogService dialogService,
            IDockerServiceFactory dockerServiceFactory,
            bool startRuntimeSync)
        {
            _defaultDockerService = dockerService ?? throw new ArgumentNullException(nameof(dockerService));
            _dialogService = dialogService ?? throw new ArgumentNullException(nameof(dialogService));
            DockerServiceFactory = dockerServiceFactory ?? throw new ArgumentNullException(nameof(dockerServiceFactory));
            _resourceNames = new ResourceCreationNameService(_dialogService);
            SynchronizationExecutor = new DiagramSynchronizationExecutor(SynchronizationPlanner, _dialogService);
            ResidualCleanup = new ResidualResourceCleanupService(new JsonResidualResourceCleanupStore());
            ResidualCleanup.Changed += ResidualCleanup_Changed;
            History = new UndoRedoManagerViewModel(_dialogService);

            // 하위 ViewModel 구성
            SheetManager = new SheetManagerViewModel(this, _defaultDockerService, _dialogService);
            Toolbox = new ToolboxViewModel(this, _defaultDockerService, _dialogService, new DockerComposeCliService());
            Explorer = new ResourceExplorerViewModel(this, _defaultDockerService, _dialogService);
            Inspector = new InspectorViewModel(this, _dialogService);
            _diagramHistory = new DiagramHistoryService(
                () => ActiveSheet,
                () => RefreshRuntimeResourcesAsync(),
                () => IsModified = true,
                History,
                _dialogService);

            // 2. 초기 탭 생성. 마지막 파일 복원은 MainWindow가 로드된 뒤 명시적으로 기다립니다.
            SheetManager.AddSheet(markModified: false);

            _dockerSync = new DockerSyncCoordinator(
                Explorer,
                SheetManager,
                _dialogService,
                startRuntimeSync);
            AttachResidualCleanupSource(_defaultDockerService);
            _lifetime.Register(SheetManager);
            _lifetime.Register(_dockerSync);
        }

        /// <summary>
        /// 시작 시 복원을 한 번만 수행합니다. 생성자에서 fire-and-forget으로 실행하지 않아
        /// 사용자가 편집을 시작한 뒤 늦게 끝난 복원이 현재 작업을 덮어쓰는 일을 방지합니다.
        /// </summary>
        public Task InitializeAsync()
        {
            lock (_initializationSync)
            {
                return _initializationTask ??= SheetManager.LoadLastFileIfExistsAsync();
            }
        }

        public Task OnDockerStartedAsync() =>
            _dockerSync?.OnDockerStartedAsync() ?? Task.CompletedTask;

        public Task SetDockerRuntimeAvailabilityAsync(
            bool available,
            bool refreshRuntimeResources = false,
            SheetViewModel? sheet = null) =>
            _dockerSync?.SetRuntimeAvailabilityAsync(sheet ?? ActiveSheet, available)
            ?? Task.CompletedTask;

        internal void StartRuntimeSynchronization() => _dockerSync?.Start();

        internal Task RefreshRuntimeResourcesAsync() =>
            _dockerSync?.RequestSyncAsync() ?? Task.CompletedTask;

        internal void RefreshRuntimeSynchronizationForActiveSheet() =>
            _dockerSync?.RefreshForActiveSheet();

        public async Task PlaceComposeProjectAsync(
            DockerComposeProject project,
            double x,
            double y,
            bool centerOnPoint = false)
        {
            if (ActiveSheet == null) return;
            if (ActiveSheet.IsDiagramInteractionLocked) return;
            if (project.ResourceCount == 0)
            {
                _dialogService.ShowInfo("배치할 수 있는 Compose 리소스가 없습니다.", "Compose 프로젝트 배치");
                return;
            }

            SheetViewModel sheet = ActiveSheet;
            var unplacedProject = ResourceExplorerViewModel.UnplacedComposeResources(project, Explorer.GetPlacedDockerResources());
            if (unplacedProject.ResourceCount == 0)
            {
                string projectIdentity = project.IdentityKey;
                NodeViewModel? existingProjectNode = sheet.Nodes.FirstOrDefault(node =>
                    string.Equals(node.ComposeProjectIdentity, projectIdentity, StringComparison.Ordinal));
                GroupViewModel? existingProjectGroup = sheet.Groups.FirstOrDefault(group =>
                    string.Equals(group.ComposeProjectIdentity, projectIdentity, StringComparison.Ordinal));
                string matchedIdentity = projectIdentity;
                string legacyIdentity = project.LegacyIdentityKey;
                if (existingProjectNode == null && existingProjectGroup == null && legacyIdentity != projectIdentity)
                {
                    var runtimeKeys = project.Containers.Cast<DockerResource>()
                        .Concat(project.Volumes).Concat(project.Networks)
                        .Select(DockerSheetResourceKey.For).Where(key => key.IsValid).ToHashSet();
                    existingProjectNode = sheet.Nodes.FirstOrDefault(node =>
                        node.ComposeProjectIdentity == legacyIdentity && runtimeKeys.Contains(DockerSheetResourceKey.For(node)));
                    existingProjectGroup = sheet.Groups.FirstOrDefault(group =>
                        group.ComposeProjectIdentity == legacyIdentity && runtimeKeys.Contains(DockerSheetResourceKey.For(group)));
                    matchedIdentity = legacyIdentity;
                    if (existingProjectNode == null && existingProjectGroup == null)
                    {
                        string previousOrderedIdentity = project.PreviousOrderedIdentityKey;
                        if (previousOrderedIdentity != legacyIdentity)
                        {
                            matchedIdentity = previousOrderedIdentity;
                            existingProjectNode = sheet.Nodes.FirstOrDefault(node =>
                                node.ComposeProjectIdentity == matchedIdentity && runtimeKeys.Contains(DockerSheetResourceKey.For(node)));
                            existingProjectGroup = sheet.Groups.FirstOrDefault(group =>
                                group.ComposeProjectIdentity == matchedIdentity && runtimeKeys.Contains(DockerSheetResourceKey.For(group)));
                        }
                    }
                }
                if (centerOnPoint && (existingProjectNode != null || existingProjectGroup != null))
                {
                    string layoutInstanceId =
                        existingProjectNode?.ComposeLayoutInstanceId ??
                        existingProjectGroup?.ComposeLayoutInstanceId ??
                        string.Empty;
                    IReadOnlyCollection<NodeViewModel> existingNodes = !string.IsNullOrWhiteSpace(layoutInstanceId)
                        ? sheet.Nodes.Where(node => string.Equals(
                            node.ComposeLayoutInstanceId,
                            layoutInstanceId,
                            StringComparison.Ordinal)).ToList()
                        : sheet.Nodes.Where(node =>
                            string.Equals(node.ComposeProjectIdentity, matchedIdentity, StringComparison.Ordinal) &&
                            (matchedIdentity == projectIdentity || ReferenceEquals(node, existingProjectNode))).ToList();
                    IReadOnlyCollection<GroupViewModel> existingGroups = !string.IsNullOrWhiteSpace(layoutInstanceId)
                        ? sheet.Groups.Where(group => string.Equals(
                            group.ComposeLayoutInstanceId,
                            layoutInstanceId,
                            StringComparison.Ordinal)).ToList()
                        : sheet.Groups.Where(group =>
                            string.Equals(group.ComposeProjectIdentity, matchedIdentity, StringComparison.Ordinal) &&
                            (matchedIdentity == projectIdentity || ReferenceEquals(group, existingProjectGroup))).ToList();

                    ComposeDiagramLayoutService.CenterOn(
                        sheet,
                        existingNodes,
                        existingGroups,
                        x,
                        y);
                    IsModified = true;
                }

                if (existingProjectNode != null || existingProjectGroup != null)
                    Inspector.SelectedElement = (object?)existingProjectNode ?? existingProjectGroup;
                return;
            }

            var historyBefore = CaptureDiagramState(sheet);

            try
            {
                _dialogService.SetBusyCursor(true);
                var placementService = new ComposeProjectPlacementService(sheet.DockerService, _dialogService);
                ComposeProjectPlacementResult result = await placementService.PlaceAsync(sheet, unplacedProject, x, y);
                if (centerOnPoint)
                {
                    ComposeDiagramLayoutService.CenterOn(
                        sheet,
                        result.Nodes,
                        result.Groups,
                        x,
                        y);
                }

                IsModified = true;
                RecordAdditionsFromSnapshot(
                    sheet,
                    historyBefore,
                    $"Place Compose project {project.Name}",
                    affectsDocker: false);
                Explorer.UpdateAvailableItems();

                if (result.Warnings.Count > 0)
                {
                    string details = string.Join("\n", result.Warnings.Take(5));
                    if (result.Warnings.Count > 5) details += $"\n... 외 {result.Warnings.Count - 5}개";
                    _dialogService.ShowInfo(
                        $"프로젝트 배치는 완료했지만 일부 컨테이너의 상세 정보를 읽지 못했습니다.\n\n{details}",
                        "Compose 프로젝트 배치");
                }
            }
            catch (Exception ex)
            {
                foreach (ConnectorViewModel connector in sheet.Connectors.Where(connector => !historyBefore.Connectors.Contains(connector)).ToList())
                    sheet.Connectors.Remove(connector);
                foreach (GroupViewModel group in sheet.Groups.Where(group => !historyBefore.Groups.Contains(group)).ToList())
                    sheet.Groups.Remove(group);
                foreach (NodeViewModel node in sheet.Nodes.Where(node => !historyBefore.Nodes.Contains(node)).ToList())
                {
                    if (sheet.Nodes.Remove(node))
                        node.Dispose();
                }

                _dialogService.ShowError($"Compose 프로젝트를 배치하지 못했습니다:\n{ex.Message}", "Compose 프로젝트 배치");
            }
            finally
            {
                _dialogService.SetBusyCursor(false);
            }
        }

        internal bool TryGetSelectedComposeLayoutId(out string layoutInstanceId)
        {
            layoutInstanceId = string.Empty;
            if (ActiveSheet is not { } sheet) return false;

            string[] selectedLayouts = Inspector.SelectedCanvasItems
                .Where(item => item switch
                {
                    NodeViewModel node => sheet.Nodes.Contains(node),
                    GroupViewModel group => sheet.Groups.Contains(group),
                    _ => false
                })
                .Select(item => item.ComposeLayoutInstanceId)
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Distinct(StringComparer.Ordinal)
                .Take(2)
                .ToArray();
            if (selectedLayouts.Length == 1)
            {
                layoutInstanceId = selectedLayouts[0];
                return true;
            }

            _dialogService.ShowInfo(selectedLayouts.Length == 0
                ? "Compose로 배치된 노드나 네트워크를 먼저 선택해 주세요."
                : "한 Compose 묶음에 속한 항목만 선택해 주세요.", "Compose 재정렬");
            return false;
        }

        public Task RearrangeSelectedComposeAsync(ComposeLayoutOptions options)
        {
            if (ActiveSheet is not { } sheet || !TryGetSelectedComposeLayoutId(out string layoutInstanceId))
                return Task.CompletedTask;

            var nodes = sheet.Nodes
                .Where(node => string.Equals(node.ComposeLayoutInstanceId, layoutInstanceId, StringComparison.Ordinal))
                .ToList();
            var groups = sheet.Groups
                .Where(group => string.Equals(group.ComposeLayoutInstanceId, layoutInstanceId, StringComparison.Ordinal))
                .ToList();
            if (nodes.Count == 0) return Task.CompletedTask;

            var serviceNodes = nodes
                .Where(node => node.Type == NodeType.Container)
                .ToDictionary(node => node.Id, node => node, StringComparer.Ordinal);
            var dependencyMap = serviceNodes.Keys.ToDictionary(
                key => key,
                _ => new List<string>(),
                StringComparer.Ordinal);
            var serviceNodeSet = new HashSet<NodeViewModel>(serviceNodes.Values, ReferenceEqualityComparer.Instance);

            foreach (NodeViewModel source in serviceNodeSet)
            {
                foreach (NodeViewModel target in DockerGroupConnections.DependencyTargets(sheet, source))
                    if (serviceNodeSet.Contains(target))
                        dependencyMap[source.Id].Add(target.Id);
            }

            static Dictionary<T, Rect> CaptureRects<T>(IEnumerable<T> items)
                where T : ConnectableItemViewModel
            {
                var result = new Dictionary<T, Rect>(ReferenceEqualityComparer.Instance);
                foreach (T item in items)
                    result[item] = new Rect(item.X, item.Y, item.Width, item.Height);
                return result;
            }

            var beforeNodes = CaptureRects(nodes);
            var beforeGroups = CaptureRects(groups);
            double originX = nodes.Min(node => node.X);
            double originY = nodes.Min(node => node.Y);

            ComposeDiagramLayoutService.Arrange(
                sheet,
                serviceNodes,
                dependencyMap,
                originX,
                originY,
                nodes.Where(node => node.Type is NodeType.Volume or NodeType.HostPath).ToList(),
                groups,
                options);

            var afterNodes = CaptureRects(nodes);
            var afterGroups = CaptureRects(groups);

            RecordComposeLayoutChange(
                sheet,
                beforeNodes,
                afterNodes,
                beforeGroups,
                afterGroups,
                "Rearrange Compose project");
            IsModified = true;
            return Task.CompletedTask;
        }

        public async Task ApplyStackTemplateAsync(
            StackTemplateDefinition template,
            StackTemplateDeploymentOptions options,
            double x,
            double y)
        {
            if (ActiveSheet == null) return;

            var sheet = ActiveSheet;
            if (sheet.IsDiagramInteractionLocked)
                return;
            if (!EnsureStandaloneDockerDesignSheet(sheet, "Stack 템플릿"))
                return;
            if (sheet.IsRuntimeUnavailable)
            {
                _dialogService.ShowError(
                    "Docker에 연결되지 않아 Stack 템플릿을 생성할 수 없습니다.",
                    "Stack 템플릿");
                return;
            }

            var deploymentService = new StackTemplateDeploymentService(sheet.DockerService, _dialogService);

            Task<StackTemplateApplication> DeployAsync(Action onCanceled) =>
                _dialogService.RunStackTemplateDeploymentAsync(
                    template.Name,
                    options.ProjectName,
                    (cancellationToken, progress, log, cleanupProgress) =>
                        deploymentService.ApplyAsync(
                            template,
                            options,
                            sheet,
                            x,
                            y,
                            progress,
                            log,
                            cleanupProgress,
                            cancellationToken),
                    onCanceled,
                    LifetimeToken);

            bool canceledByUser = false;
            try
            {
                _dialogService.SetBusyCursor(false);
                StackTemplateApplication historyApplication = await DeployAsync(() => canceledByUser = true);
                IsModified = true;

                History.RecordExecuted(new DelegateHistoryCommand(
                    $"Create stack template: {template.Name}",
                    affectsDocker: options.DeployToDocker,
                    undo: async () =>
                    {
                        ResidualCleanupOperation? cleanupOperation = await deploymentService.RemoveAsync(
                            historyApplication,
                            sheet,
                            options.DeployToDocker);
                        IsModified = true;
                        if (cleanupOperation != null)
                        {
                            RegisterAndShowResidualCleanup(cleanupOperation, sheet);
                            if (ReferenceEquals(ActiveSheet, sheet))
                                await RefreshRuntimeResourcesAsync();
                            if (!cleanupOperation.IsResolved)
                            {
                                var cleanupException = new ResidualCleanupRequiredException(
                                    $"실행 취소 후 {cleanupOperation.UnresolvedCount}개 Docker 작업이 남았습니다.",
                                    cleanupOperation)
                                {
                                    UserNotified = true
                                };
                                throw cleanupException;
                            }
                        }
                        else if (ReferenceEquals(ActiveSheet, sheet))
                            await RefreshRuntimeResourcesAsync();
                    },
                    redo: async () =>
                    {
                        bool redoCanceledByUser = false;
                        try
                        {
                            historyApplication = await DeployAsync(() => redoCanceledByUser = true);
                        }
                        catch (ResidualCleanupRequiredException cleanupException)
                            when (cleanupException.InnerException is OperationCanceledException &&
                                  LifetimeToken.IsCancellationRequested)
                        {
                            ResidualCleanup.Register(cleanupException.CleanupOperation);
                            cleanupException.UserNotified = true;
                            throw;
                        }
                        catch (ResidualCleanupRequiredException cleanupException)
                        {
                            RegisterAndShowResidualCleanup(cleanupException.CleanupOperation, sheet);
                            cleanupException.UserNotified = true;
                            throw;
                        }
                        catch (OperationCanceledException) when (redoCanceledByUser)
                        {
                            AppLog.Info($"Stack template 다시 실행이 사용자에 의해 취소되었습니다: {template.Name}");
                            throw;
                        }
                        IsModified = true;
                        if (ReferenceEquals(ActiveSheet, sheet))
                            await RefreshRuntimeResourcesAsync();
                    }), sheet);

                await RefreshRuntimeResourcesAsync();
            }
            catch (ResidualCleanupRequiredException ex)
                when (ex.InnerException is OperationCanceledException && LifetimeToken.IsCancellationRequested)
            {
                ResidualCleanup.Register(ex.CleanupOperation);
                AppLog.Warning(
                    $"Stack template 적용 취소 후 {ex.CleanupOperation.UnresolvedCount}개 리소스가 남았습니다.",
                    ex);
            }
            catch (ResidualCleanupRequiredException ex)
                when (ex.InnerException is OperationCanceledException && canceledByUser)
            {
                RegisterAndShowResidualCleanup(ex.CleanupOperation, sheet);
                ex.UserNotified = true;
                AppLog.Warning(
                    $"Stack template 사용자 취소 후 {ex.CleanupOperation.UnresolvedCount}개 리소스가 남았습니다.",
                    ex);
            }
            catch (ResidualCleanupRequiredException ex)
            {
                RegisterAndShowResidualCleanup(ex.CleanupOperation, sheet);
                ex.UserNotified = true;
            }
            catch (OperationCanceledException) when (LifetimeToken.IsCancellationRequested)
            {
                AppLog.Info($"Stack template 적용이 애플리케이션 종료로 취소되었습니다: {template.Name}");
            }
            catch (OperationCanceledException) when (canceledByUser)
            {
                AppLog.Info($"Stack template 적용이 사용자에 의해 취소되었습니다: {template.Name}");
            }
            catch (Exception ex)
            {
                _dialogService.ShowError(
                    $"'{template.Name}' 템플릿 적용에 실패했습니다.\n\n{ex.Message}",
                    "Stack Template");
            }
            finally
            {
                _dialogService.SetBusyCursor(false);
            }
        }

        internal void RegisterAndShowResidualCleanup(
            ResidualCleanupOperation cleanupOperation,
            SheetViewModel sheet)
        {
            ResidualCleanupOperation registered = ResidualCleanup.Register(cleanupOperation);
            _dialogService.SetBusyCursor(false);
            _dialogService.ShowResidualCleanupDialog(
                registered,
                sheet.Profile,
                sheet.DockerService,
                ResidualCleanup);
        }

        private void AttachResidualCleanupSheet(SheetViewModel sheet)
        {
            sheet.ResidualCleanupRequested = operation =>
                RegisterAndShowResidualCleanup(operation, sheet);
            AttachResidualCleanupSource(sheet.DockerService);
        }

        private void AttachResidualCleanupSource(IDockerService dockerService)
        {
            if (dockerService is not IResidualCleanupSource source ||
                _residualCleanupSources.ContainsKey(source))
            {
                return;
            }

            Action<ResidualCleanupOperation> handler = operation =>
                ResidualCleanupSource_Reported(dockerService, operation);
            _residualCleanupSources.Add(source, handler);
            source.ResidualCleanupReported += handler;
        }

        private void ResidualCleanupSource_Reported(
            IDockerService sourceService,
            ResidualCleanupOperation operation)
        {
            SheetViewModel? sourceSheet = AllSheets.FirstOrDefault(candidate =>
                ReferenceEquals(candidate.DockerService, sourceService) &&
                candidate.RuntimeKind == operation.RuntimeKind)
                ?? AllSheets.FirstOrDefault(candidate =>
                    ReferenceEquals(candidate.DockerService, sourceService));
            if (sourceSheet != null)
            {
                operation.ConnectionProfileId = sourceSheet.Profile.ProfileId;
                operation.ConnectionIdentity = ResidualCleanupConnectionIdentity.Create(sourceSheet.Profile);
                operation.ConnectionName = sourceSheet.Profile.Name;
                operation.ConnectionType = sourceSheet.Profile.Type;
                operation.RuntimeKind = sourceSheet.RuntimeKind;
                operation.SheetTitle = sourceSheet.Title;
            }

            ResidualCleanupOperation registered = ResidualCleanup.Register(operation);
            if (LifetimeToken.IsCancellationRequested) return;

            _dialogService.BeginInvokeOnUiThread(() =>
            {
                SheetViewModel? sheet = AllSheets.FirstOrDefault(candidate =>
                    candidate.RuntimeKind == registered.RuntimeKind &&
                    ResidualCleanupConnectionIdentity.Matches(registered, candidate.Profile))
                    ?? AllSheets.FirstOrDefault(candidate =>
                        ResidualCleanupConnectionIdentity.Matches(registered, candidate.Profile));
                if (sheet != null)
                {
                    _dialogService.ShowResidualCleanupDialog(
                        registered,
                        sheet.Profile,
                        sheet.DockerService,
                        ResidualCleanup);
                }
            });
        }

        private void ResidualCleanup_Changed(object? sender, EventArgs e)
        {
            _dialogService.BeginInvokeOnUiThread(() =>
            {
                OnPropertyChanged(nameof(PendingResidualCleanupCount));
                OnPropertyChanged(nameof(HasPendingResidualCleanup));
            });
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            ResidualCleanup.Changed -= ResidualCleanup_Changed;
            foreach (KeyValuePair<IResidualCleanupSource, Action<ResidualCleanupOperation>> pair in
                     _residualCleanupSources)
            {
                pair.Key.ResidualCleanupReported -= pair.Value;
            }
            _residualCleanupSources.Clear();
            ResidualCleanup.Dispose();
            _lifetime.Dispose();
            GC.SuppressFinalize(this);
        }

        // =========================================================
        // 🎨 연결선(Connector) 긋기 로직

        // =========================================================
        // ↩️ Undo / Redo 히스토리 헬퍼
        // =========================================================
        private static DiagramHistoryService.DiagramState CaptureDiagramState(SheetViewModel sheet) =>
            DiagramHistoryService.CaptureState(sheet);

        private void RecordAdditionsFromSnapshot(
            SheetViewModel sheet,
            DiagramHistoryService.DiagramState before,
            string description,
            bool affectsDocker) =>
            _diagramHistory.RecordAdditions(sheet, before, description, affectsDocker);

        private void RecordConnectorAdd(SheetViewModel sheet, ConnectorViewModel connector) =>
            _diagramHistory.RecordConnectorAdd(sheet, connector);

        internal Task CompleteNodeRectChangeAsync(NodeViewModel node, Rect before, Rect after, string description) =>
            _diagramHistory.CompleteNodeRectChangeAsync(node, before, after, description);

        internal Task CompleteGroupRectChangeAsync(GroupViewModel group, Rect before,
            IReadOnlyDictionary<NodeViewModel, Rect>? movedNodes, string description) =>
            _diagramHistory.CompleteGroupRectChangeAsync(group, before, movedNodes, description);

        public void RecordComposeLayoutChange(
            SheetViewModel sheet,
            IReadOnlyDictionary<NodeViewModel, Rect> beforeNodes,
            IReadOnlyDictionary<NodeViewModel, Rect> afterNodes,
            IReadOnlyDictionary<GroupViewModel, Rect> beforeGroups,
            IReadOnlyDictionary<GroupViewModel, Rect> afterGroups,
            string description) =>
            _diagramHistory.RecordLayoutChange(sheet, beforeNodes, afterNodes, beforeGroups, afterGroups, description);

        internal Task CompleteSelectionMoveAsync(
            SheetViewModel sheet,
            IReadOnlyDictionary<NodeViewModel, Rect> beforeNodes,
            IReadOnlyDictionary<NodeViewModel, Rect> afterNodes,
            IReadOnlyDictionary<GroupViewModel, Rect> beforeGroups,
            IReadOnlyDictionary<GroupViewModel, Rect> afterGroups,
            IReadOnlySet<NodeViewModel> membershipNodes,
            string description) =>
            _diagramHistory.CompletePlacementChangeAsync(
                sheet,
                beforeNodes,
                afterNodes,
                beforeGroups,
                afterGroups,
                membershipNodes,
                description);

        public IHistoryCommand CreateConnectorDeleteCommand(SheetViewModel sheet, ConnectorViewModel connector) =>
            _diagramHistory.CreateConnectorDeleteCommand(sheet, connector);

        public IHistoryCommand CreateNodeDeleteCommand(
            SheetViewModel sheet,
            NodeViewModel node,
            bool deleteDocker,
            bool forceVolumeDelete = false,
            bool deleteExternalVolume = false) =>
            _diagramHistory.CreateNodeDeleteCommand(
                sheet,
                node,
                deleteDocker,
                forceVolumeDelete,
                deleteExternalVolume);

        public IHistoryCommand CreateGroupDeleteCommand(
            SheetViewModel sheet,
            GroupViewModel group,
            bool deleteDocker) =>
            _diagramHistory.CreateGroupDeleteCommand(sheet, group, deleteDocker);

        public Task<(bool ShouldDelete, bool Force)> ConfirmVolumeDockerDeleteAsync(
            IVolumeService volumeService,
            string volumeName,
            bool allowForceAttempt) =>
            _diagramHistory.ConfirmVolumeDockerDeleteAsync(volumeService, volumeName, allowForceAttempt);
    }
}
