using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Input;
using DockerDiagram.ApplicationServices;
using DockerDiagram.Common;
using DockerDiagram.Contracts;
using DockerDiagram.Infrastructure;
using DockerDiagram.Models;

namespace DockerDiagram.ViewModels
{
    /// <summary>
    /// 접속 대상(Local/SSH)별 상위 탭과, 각 접속 대상 안의 맵/시트 탭을 함께 관리합니다.
    /// 기존 화면의 ActiveSheet 중심 바인딩은 유지해 캔버스 로직과의 결합을 최소화합니다.
    /// </summary>
    public class SheetManagerViewModel : ViewModelBase, IDisposable
    {
        private readonly MainViewModel _mainVm;
        private readonly IDockerService _defaultDockerService;
        private readonly IDialogService _dialogService;
        private readonly ObservableCollection<SheetViewModel> _emptySheets = [];

        // --- 1. 상태 및 데이터 ---
        public ObservableCollection<ConnectionWorkspaceViewModel> Workspaces { get; } = [];
        internal IDockerService DefaultDockerService => _defaultDockerService;

        private ConnectionWorkspaceViewModel? _activeWorkspace;
        private bool _isWorkspaceLayer = true;
        private SheetViewModel? _sheetPendingDeletion;
        private bool _duplicatingSheet;
        private bool _disposed;
        internal bool IsProjectFileBusy { get; private set; }

        public bool IsWorkspaceLayer
        {
            get => _isWorkspaceLayer;
            set
            {
                if (SetProperty(ref _isWorkspaceLayer, value))
                {
                    OnPropertyChanged(nameof(IsSheetLayer));
                }
            }
        }

        public bool IsSheetLayer => !IsWorkspaceLayer;

        public ConnectionWorkspaceViewModel? ActiveWorkspace
        {
            get => _activeWorkspace;
            set
            {
                if (value != null && !TryActivate(value, GetRememberedSheet(value)))
                    OnPropertyChanged();
            }
        }

        public bool EnterWorkspace(ConnectionWorkspaceViewModel workspace) =>
            TryActivate(workspace, GetRememberedSheet(workspace), showSheetLayer: true);

        public void ShowWorkspaceLayer()
        {
            IsWorkspaceLayer = true;
        }

        public ObservableCollection<SheetViewModel> Sheets => ActiveWorkspace?.Sheets ?? _emptySheets;
        public IEnumerable<SheetViewModel> AllSheets => Workspaces.SelectMany(w => w.Sheets);
        public bool HasActiveCreationTasks => AllSheets.Any(sheet => sheet.Nodes.Any(node => node.IsBusyCreating));
        public int ActiveCreationTaskCount => AllSheets.Sum(sheet => sheet.Nodes.Count(node => node.IsBusyCreating));

        private SheetViewModel? _activeSheet;
        public SheetViewModel? ActiveSheet
        {
            get => _activeSheet;
            set
            {
                if (value != null && !TrySelectSheet(value))
                    OnPropertyChanged();
            }
        }

        internal bool TrySelectSheet(SheetViewModel sheet, bool showSheetLayer = false) =>
            FindWorkspaceContaining(sheet) is { } workspace && TryActivate(workspace, sheet, showSheetLayer);

        private static SheetViewModel? GetRememberedSheet(ConnectionWorkspaceViewModel workspace) =>
            workspace.ActiveSheet is { } sheet && workspace.Sheets.Contains(sheet)
                ? sheet : workspace.Sheets.FirstOrDefault();

        private bool TryActivate(ConnectionWorkspaceViewModel workspace, SheetViewModel? sheet, bool showSheetLayer = false)
        {
            if (!Workspaces.Contains(workspace) || (sheet != null && !workspace.Sheets.Contains(sheet)))
                return false;

            if ((workspace != ActiveWorkspace || sheet != ActiveSheet) && !ConfirmSelectionChange())
                return false;

            ApplySelection(workspace, sheet);
            if (showSheetLayer)
                IsWorkspaceLayer = false;
            return true;
        }

        private bool ConfirmSelectionChange() => !HasActiveCreationTasks ||
            ConfirmLeaveActiveCreationTasks("다른 시트로 이동하시겠습니까?");

        private void ApplySelection(ConnectionWorkspaceViewModel? workspace, SheetViewModel? sheet)
        {
            bool workspaceChanged = workspace != _activeWorkspace;
            bool sheetChanged = sheet != _activeSheet;
            if (!workspaceChanged && !sheetChanged)
                return;

            if (sheetChanged && _activeSheet != null)
                UnsubscribeSheetEvents(_activeSheet);

            _activeWorkspace = workspace;
            _activeSheet = sheet;
            if (workspace != null)
                workspace.ActiveSheet = sheet;

            if (sheetChanged)
            {
                _mainVm.History.SetActiveSheet(sheet);
                _mainVm.Inspector?.ClearSelection();
                AttachSheetEvents();
                sheet?.UpdateGroupLayering();
            }

            if (workspaceChanged)
            {
                OnPropertyChanged(nameof(ActiveWorkspace));
                OnPropertyChanged(nameof(Sheets));
            }

            if (sheetChanged)
            {
                OnPropertyChanged(nameof(ActiveSheet));
                OnPropertyChanged(nameof(MapWidth));
                OnPropertyChanged(nameof(MapHeight));
                _mainVm.RefreshRuntimeUiProfile();
            }

            _mainVm.Explorer?.UpdateAvailableItems();
        }

        private bool _isModified;
        private long _modificationVersion;
        public bool IsModified
        {
            get => _isModified;
            set
            {
                if (value)
                    Interlocked.Increment(ref _modificationVersion);
                SetProperty(ref _isModified, value);
            }
        }

        internal long ModificationVersion => Interlocked.Read(ref _modificationVersion);

        internal Guid EditSessionId { get; private set; } = Guid.NewGuid();
        internal DiagramFileBaseline? FileBaseline { get; set; }
        internal IReadOnlyList<DiagramEditRevision> RecoveredRevisions { get; private set; } = [];

        internal void BeginFileSession(DiagramFileBaseline? baseline,
            IReadOnlyList<DiagramEditRevision>? recoveredRevisions = null)
        {
            EditSessionId = Guid.NewGuid();
            FileBaseline = baseline;
            RecoveredRevisions = recoveredRevisions ?? [];
        }

        internal void MarkSavedIfCurrent(long savedVersion)
        {
            if (Interlocked.Read(ref _modificationVersion) == savedVersion)
                IsModified = false;
        }

        private string? _currentFilePath;
        public string? CurrentFilePath { get => _currentFilePath; set => SetProperty(ref _currentFilePath, value); }

        public double MapWidth
        {
            get => ActiveSheet?.MapWidth ?? 2000;
            set { if (ActiveSheet != null) { ActiveSheet.MapWidth = value; OnPropertyChanged(); } }
        }

        public double MapHeight
        {
            get => ActiveSheet?.MapHeight ?? 2000;
            set { if (ActiveSheet != null) { ActiveSheet.MapHeight = value; OnPropertyChanged(); } }
        }

        // --- 2. 커맨드 (Commands) ---
        public ICommand AddSheetCommand { get; }
        public ICommand PrevSheetCommand { get; }
        public ICommand NextSheetCommand { get; }
        public ICommand ResetProjectCommand { get; }
        public ICommand SaveCommand { get; }
        public ICommand SaveAsCommand { get; }
        public ICommand LoadCommand { get; }

        public SheetManagerViewModel(MainViewModel mainVm, IDockerService defaultDockerService, IDialogService dialogService)
        {
            _mainVm = mainVm;
            _defaultDockerService = defaultDockerService;
            _dialogService = dialogService;

            AddSheetCommand = new RelayCommand(_ => AddSheet());
            PrevSheetCommand = new RelayCommand(_ => NavigateSheet(-1));
            NextSheetCommand = new RelayCommand(_ => NavigateSheet(1));
            ResetProjectCommand = CreateProjectFileCommand(ExecuteResetProjectAsync);
            SaveCommand = CreateProjectFileCommand(() => SaveProjectAsync(showQuickSaveSuccess: true));
            SaveAsCommand = CreateProjectFileCommand(() => SaveProjectAsync(saveAs: true));
            LoadCommand = CreateProjectFileCommand(LoadActionAsync);
        }

        // --- 3. 파일 입출력 로직 ---
        private AsyncRelayCommand CreateProjectFileCommand(Func<Task> operation)
            => new(() => RunProjectFileOperationAsync(operation), () => !IsProjectFileBusy);

        private async Task RunProjectFileOperationAsync(Func<Task> operation)
        {
            if (IsProjectFileBusy)
                return;

            IsProjectFileBusy = true;
            try
            {
                RaiseProjectFileCanExecuteChanged();
                await operation();
            }
            finally
            {
                IsProjectFileBusy = false;
                RaiseProjectFileCanExecuteChanged();
            }
        }

        private void RaiseProjectFileCanExecuteChanged()
        {
            ((AsyncRelayCommand)SaveCommand).RaiseCanExecuteChanged();
            ((AsyncRelayCommand)SaveAsCommand).RaiseCanExecuteChanged();
            ((AsyncRelayCommand)LoadCommand).RaiseCanExecuteChanged();
            ((AsyncRelayCommand)ResetProjectCommand).RaiseCanExecuteChanged();
        }

        internal async Task<bool> SaveProjectForClosingAsync()
        {
            bool saved = false;
            await RunProjectFileOperationAsync(async () => { saved = await SaveProjectAsync(); });
            return saved;
        }

        private async Task<bool> SaveProjectAsync(bool showQuickSaveSuccess = false, bool saveAs = false)
        {
            if (!saveAs && CurrentFilePath is { Length: > 0 } path)
            {
                DiagramSaveResult result = await FileService.QuickSaveWithResultAsync(_mainVm, path);
                if (result.HasConflict)
                {
                    if (!_dialogService.ShowConfirm(
                            $"파일이 다른 곳에서 변경되었거나 삭제되었습니다.\n{path}\n\n현재 작업을 다른 이름으로 저장하시겠습니까?",
                            "저장 충돌"))
                        return false;

                    return await SaveProjectAsync(saveAs: true);
                }
                if (!result.Success)
                {
                    _dialogService.ShowError(result.GetUserMessage(path), "저장 실패");
                    return false;
                }

                if (showQuickSaveSuccess)
                    _dialogService.ShowMessage("저장되었습니다.");
                return true;
            }

            string? savedPath = await FileService.SaveDiagramAsAsync(_mainVm, _dialogService);
            if (string.IsNullOrEmpty(savedPath))
                return false;

            CurrentFilePath = savedPath;
            return true;
        }

        internal Task ExportPortableProjectAsync(Func<string?> requestPassword) => RunProjectFileOperationAsync(async () =>
        {
            string defaultName = string.IsNullOrEmpty(CurrentFilePath)
                ? "프로젝트.vdm.json"
                : System.IO.Path.GetFileNameWithoutExtension(CurrentFilePath) + ".vdm.json";
            string? path = _dialogService.ShowSaveFileDialog(
                PortableProjectEncryption.FileFilter, ".vdm.json", defaultName, "암호화 프로젝트 내보내기");
            if (string.IsNullOrEmpty(path)) return;

            string? password = requestPassword();
            if (password == null) return;

            DiagramSaveResult result = await FileService.ExportPortableProjectAsync(_mainVm, path, password);
            if (result.Success)
                _dialogService.ShowInfo("암호화 프로젝트를 내보냈습니다.", "프로젝트 내보내기");
            else
                _dialogService.ShowError(result.GetUserMessage(path), "프로젝트 내보내기 실패");
        });

        internal Task ImportPortableProjectAsync(Func<string?> requestPassword) => RunProjectFileOperationAsync(async () =>
        {
            long approvedVersion = ModificationVersion;
            if (IsModified && !_dialogService.ShowConfirm(
                    "현재 프로젝트에 저장되지 않은 변경 사항이 있습니다. 가져오기를 계속하시겠습니까?", "프로젝트 가져오기"))
                return;

            string? path = _dialogService.ShowOpenFileDialog(
                PortableProjectEncryption.FileFilter, "암호화 프로젝트 가져오기");
            if (string.IsNullOrEmpty(path)) return;

            string? password = requestPassword();
            if (password == null) return;

            if (await FileService.ImportPortableProjectAsync(_mainVm, path, password, _dialogService, approvedVersion))
            {
                IsModified = false;
                CurrentFilePath = null;
                IsModified = true;
            }
        });

        private async Task LoadActionAsync()
        {
            long approvedModificationVersion = ModificationVersion;
            if (IsModified && !_dialogService.ShowConfirm("변경 사항이 저장되지 않았습니다. 계속하시겠습니까?", "확인"))
                return;

            var activeService = ActiveSheet?.DockerService ?? _defaultDockerService;
            string? loadedPath = await FileService.LoadDiagramWithDialogAsync(
                _mainVm, (IContainerService)activeService, (IVolumeService)activeService, (INetworkService)activeService,
                _dialogService, approvedModificationVersion);

            if (!string.IsNullOrEmpty(loadedPath))
            {
                CurrentFilePath = loadedPath;
                IsModified = false;
                await RestoreLiveStateAsync();
            }
        }

        public async Task LoadLastFileIfExistsAsync()
        {
            try
            {
                string lastPath = Properties.Settings.Default.LastFilePath;
                if (!string.IsNullOrEmpty(lastPath) && System.IO.File.Exists(lastPath))
                {
                    var activeService = ActiveSheet?.DockerService ?? _defaultDockerService;
                    bool success = await FileService.LoadDiagramFromPathAsync(
                        _mainVm, lastPath, (IContainerService)activeService, (IVolumeService)activeService, (INetworkService)activeService, _dialogService);

                    if (success)
                    {
                        CurrentFilePath = lastPath;
                        IsModified = false;
                    }
                }
            }
            catch (Exception ex) { AppLog.Warning("최근 다이어그램 자동 복원 실패", ex); }
        }

        public async Task RestoreLiveStateAsync(IDockerService? knownUnavailableService = null)
        {
            var serviceAvailability = new Dictionary<IDockerService, bool>(
                ReferenceEqualityComparer.Instance);
            if (knownUnavailableService != null)
            {
                serviceAvailability[knownUnavailableService] = false;
                SetRuntimeConnectionState(
                    knownUnavailableService,
                    RuntimeConnectionState.Disconnected,
                    "Docker 연결이 끊겼습니다. 다시 연결하거나 비동기화 모드로 전환하세요.",
                    RuntimeKind.DockerEngine);
            }

            foreach (var sheet in AllSheets)
            {
                foreach (var group in sheet.Groups)
                    group.ParentSheet = sheet;

                foreach (var node in sheet.Nodes)
                    node.ParentSheet = sheet;

                // 비동기화 시트는 파일을 열었다는 이유만으로 Docker에 접근하지 않습니다.
                // 사용자가 동기화 대상으로 전환하고 비교를 요청할 때만 런타임을 조회합니다.
                if (!sheet.IsSyncEnabled || sheet.Profile.RequiresRuntimeAttachment ||
                    sheet.SupportsDockerSynchronization &&
                    sheet.Profile.Type == EndpointType.SshRemote && !sheet.Profile.HasLiveSshTunnel)
                    continue;

                // Kubernetes 저장 노드는 런타임 조회 없이 저장된 스냅샷 상태를 복원합니다.
                // Docker/Swarm 워크스페이스는 노드마다 실패를 반복하지 않도록 연결당 한 번만 확인합니다.
                if (sheet.RuntimeKind != RuntimeKind.Kubernetes)
                {
                    if (!serviceAvailability.TryGetValue(sheet.DockerService, out bool available))
                    {
                        try
                        {
                            available = await sheet.DockerService.PingAsync();
                        }
                        catch (Exception ex)
                        {
                            available = false;
                            AppLog.WarningThrottled(
                                $"restore-runtime-{sheet.Profile.ProfileId}",
                                $"'{sheet.Title}' 런타임 연결 확인 실패",
                                ex);
                        }

                        serviceAvailability[sheet.DockerService] = available;
                        SetRuntimeConnectionState(
                            sheet.DockerService,
                            available ? RuntimeConnectionState.Connected : RuntimeConnectionState.Disconnected,
                            available
                                ? string.Empty
                                : "Docker 연결이 끊겼습니다. 다시 연결하거나 비동기화 모드로 전환하세요.",
                            sheet.RuntimeKind);
                    }

                    if (!available)
                    {
                        continue;
                    }
                }

                foreach (NodeViewModel node in sheet.Nodes.Where(node =>
                             !node.IsDraft &&
                             !string.IsNullOrWhiteSpace(node.ContainerId)))
                {
                    await node.RefreshDetailsAsync();
                }

                foreach (GroupViewModel group in sheet.Groups.Where(group =>
                             group.Type == GroupType.Network &&
                             !group.IsDraft &&
                             !string.IsNullOrWhiteSpace(group.DockerNetworkId)))
                {
                    await group.RefreshNetworkDetailsAsync();
                }
            }
        }

        public void SetRuntimeConnectionState(
            IDockerService dockerService,
            RuntimeConnectionState state,
            string? statusMessage = null,
            RuntimeKind? runtimeKind = null)
        {
            string workspaceStatus = state switch
            {
                RuntimeConnectionState.Connected =>
                    string.IsNullOrWhiteSpace(statusMessage) ? "온라인" : statusMessage,
                RuntimeConnectionState.Disconnected => "오프라인",
                _ => "확인 중"
            };

            foreach (ConnectionWorkspaceViewModel workspace in Workspaces.Where(workspace =>
                         ReferenceEquals(workspace.DockerService, dockerService) &&
                         (!runtimeKind.HasValue || workspace.RuntimeKind == runtimeKind.Value)))
            {
                workspace.ConnectionState = state;
                workspace.StatusText = workspaceStatus;

                foreach (SheetViewModel sheet in workspace.Sheets)
                {
                    if (state == RuntimeConnectionState.Disconnected)
                    {
                        MarkSheetRuntimeUnavailable(
                            sheet,
                            string.IsNullOrWhiteSpace(statusMessage)
                                ? "Docker 연결이 끊겼습니다. 다시 연결하거나 비동기화 모드로 전환하세요."
                                : statusMessage);
                    }
                    else if (state == RuntimeConnectionState.Connected)
                    {
                        sheet.IsRuntimeUnavailable = false;
                        sheet.RuntimeStatusMessage = statusMessage ?? string.Empty;
                    }
                }
            }
        }

        internal static void MarkSheetRuntimeUnavailable(
            SheetViewModel sheet,
            string? statusMessage = null)
        {
            RuntimeAvailabilityMarker.MarkUnavailable(
                sheet,
                string.IsNullOrWhiteSpace(statusMessage)
                    ? "Docker 연결이 끊겼습니다. 다시 연결하거나 비동기화 모드로 전환하세요."
                    : statusMessage);

            foreach (NodeViewModel node in sheet.Nodes.Where(node =>
                         !node.IsDraft && node.Type is NodeType.Container or NodeType.Volume))
            {
                node.SetDockerConnection(false);
            }

            foreach (NodeViewModel localReference in sheet.Nodes.Where(node =>
                         node.Type is NodeType.Internet or NodeType.HostPath))
            {
                localReference.SetDockerConnection(true);
            }

            foreach (GroupViewModel group in sheet.Groups.Where(group =>
                         !group.IsDraft && group.Type == GroupType.Network))
            {
                group.IsDockerConnected = false;
            }
        }

        // --- 4. 탭(Sheet) 관리 로직 ---
        public void AddSheet(bool markModified = true)
        {
            var workspace = ActiveWorkspace ?? EnsureLocalWorkspace();
            if (workspace.RuntimeKind == RuntimeKind.DockerSwarm)
            {
                AddSwarmStackSheet(markModified);
                return;
            }

            AddSheetToWorkspace(workspace, GetNextNumberedTitle(workspace, "Sheet"), activate: true);
            if (markModified)
                MarkAsModified();
        }

        public void AddSwarmStackSheet(bool markModified = true) =>
            AddSwarmStackSheet(ActiveWorkspace, markModified);

        internal SheetViewModel? AddSwarmStackSheet(ConnectionWorkspaceViewModel? workspace, bool markModified = true)
        {
            if (workspace?.RuntimeKind != RuntimeKind.DockerSwarm || !Workspaces.Contains(workspace))
                return null;

            SheetViewModel sheet = AddSheetToWorkspace(workspace, GetNextNumberedTitle(workspace, "Stack"), activate: true);
            if (markModified)
                MarkAsModified();
            return sheet;
        }

        private static string GetNextNumberedTitle(ConnectionWorkspaceViewModel workspace, string prefix)
        {
            var titles = workspace.Sheets.Select(sheet => sheet.Title).ToHashSet(StringComparer.OrdinalIgnoreCase);
            int number = workspace.Sheets.Count + 1;
            while (titles.Contains($"{prefix} {number}"))
                number++;
            return $"{prefix} {number}";
        }

        internal async Task<bool> DuplicateSheetAsync(SheetViewModel source)
        {
            if (_duplicatingSheet || _sheetPendingDeletion == source || IsSheetInUse(source) ||
                FindWorkspaceContaining(source) is not { } workspace || !ConfirmSelectionChange())
                return false;

            _duplicatingSheet = true;
            SheetViewModel? previousSelection = ActiveSheet;
            try
            {
                SheetViewModel duplicate = await SheetDuplicationService.CreateDraftAsync(source, workspace, _dialogService);
                int sourceIndex = workspace.Sheets.IndexOf(source);
                if (sourceIndex < 0 || !Workspaces.Contains(workspace))
                {
                    duplicate.Dispose();
                    return false;
                }

                ConfigureRuntimeRefresh(duplicate);
                RestorePendingConnectionStatus(workspace, duplicate);
                workspace.Sheets.Insert(sourceIndex + 1, duplicate);
                if (ActiveSheet == previousSelection)
                {
                    ApplySelection(workspace, duplicate);
                    IsWorkspaceLayer = false;
                }
                MarkAsModified();
                return true;
            }
            finally
            {
                _duplicatingSheet = false;
            }
        }

        internal sealed record SheetSearchResult(SheetViewModel Sheet, string WorkspaceName);

        internal IEnumerable<SheetSearchResult> SearchSheets(string query)
        {
            string[] terms = query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            return Workspaces.OrderByDescending(workspace => workspace == ActiveWorkspace)
                .SelectMany(workspace => workspace.Sheets.Select(sheet => new SheetSearchResult(sheet, workspace.DisplayName)))
                .Where(result => terms.All(term => result.Sheet.Title.Contains(term, StringComparison.CurrentCultureIgnoreCase) ||
                    result.WorkspaceName.Contains(term, StringComparison.CurrentCultureIgnoreCase)));
        }

        public ConnectionWorkspaceViewModel AddWorkspace(
            ConnectionProfile profile,
            IDockerService dockerService,
            bool activate = true,
            bool createInitialSheet = true,
            bool markModified = true)
        {
            var existing = FindWorkspaceByProfile(profile);
            if (existing != null)
            {
                if (existing.RequiresSshConnection && profile.HasLiveSshTunnel &&
                    dockerService is DockerApiService verified)
                {
                    BindRestoredSshConnection(existing, verified);
                    if (!_mainVm.DockerServiceFactory.Release(verified))
                        verified.Dispose();
                }
                else if (dockerService != existing.DockerService &&
                    dockerService != _defaultDockerService &&
                    !IsServiceUsedByAnyWorkspace(dockerService))
                {
                    DisposeUnownedConnection(profile, dockerService);
                }

                if (activate)
                    TryActivate(existing, GetRememberedSheet(existing));
                return existing;
            }

            var workspace = new ConnectionWorkspaceViewModel(profile, dockerService);
            Workspaces.Add(workspace);
            _mainVm.DockerServiceFactory.Register(dockerService);

            if (createInitialSheet)
            {
                AddSheetToWorkspace(workspace, "Sheet 1", activate: false);
            }

            if (activate)
            {
                TryActivate(workspace, GetRememberedSheet(workspace));
            }

            if (markModified)
                MarkAsModified();

            return workspace;
        }

        public ConnectionWorkspaceViewModel CreateRuntimeWorkspace(
            ConnectionWorkspaceViewModel sourceWorkspace,
            RuntimeKind runtimeKind,
            bool activate = true)
        {
            if (sourceWorkspace.RuntimeKind == runtimeKind)
            {
                if (activate)
                    TryActivate(sourceWorkspace, GetRememberedSheet(sourceWorkspace));
                return sourceWorkspace;
            }

            ConnectionProfile profile = sourceWorkspace.Profile.CopyForRuntime(
                Guid.NewGuid().ToString(), runtimeKind);

            IDockerService service = runtimeKind == RuntimeKind.Kubernetes && sourceWorkspace.DockerService is DockerApiService
                ? new DockerApiService(profile)
                : sourceWorkspace.DockerService;
            var workspace = AddWorkspace(
                profile,
                service,
                activate: false,
                createInitialSheet: false,
                markModified: false);

            if (workspace.Sheets.Count == 0)
            {
                string initialTitle = runtimeKind == RuntimeKind.DockerSwarm
                    ? "Stack 1"
                    : $"{GetRuntimeLabel(runtimeKind)} Sheet 1";
                AddSheetToWorkspace(workspace, initialTitle, activate: false);
            }

            if (activate)
                EnterWorkspace(workspace);

            MarkAsModified();
            return workspace;
        }

        public void AddExistingSheet(SheetViewModel sheet, bool activate = true, bool preserveWorkspaceId = false)
        {
            ConfigureRuntimeRefresh(sheet);
            sheet.Profile.RuntimeKind = sheet.RuntimeKind;
            var workspace = preserveWorkspaceId
                ? Workspaces.FirstOrDefault(item => string.Equals(item.Profile.ProfileId, sheet.Profile.ProfileId, StringComparison.Ordinal))
                : FindWorkspaceByProfile(sheet.Profile);
            if (workspace == null)
            {
                workspace = new ConnectionWorkspaceViewModel(sheet.Profile, sheet.DockerService);
                Workspaces.Add(workspace);
                _mainVm.DockerServiceFactory.Register(sheet.DockerService);
            }
            else if (!ReferenceEquals(workspace.DockerService, sheet.DockerService))
            {
                throw new InvalidOperationException("같은 워크스페이스의 시트는 하나의 Docker 연결 서비스를 공유해야 합니다.");
            }

            workspace.Sheets.Add(sheet);
            workspace.ActiveSheet ??= sheet;
            RestorePendingConnectionStatus(workspace, sheet);

            if (activate)
                TryActivate(workspace, sheet);

            OnPropertyChanged(nameof(Sheets));
        }

        private SheetViewModel AddSheetToWorkspace(ConnectionWorkspaceViewModel workspace, string title, bool activate)
        {
            var newSheet = new SheetViewModel(title, workspace.Profile, workspace.DockerService, _dialogService, workspace.RuntimeKind);
            ConfigureRuntimeRefresh(newSheet);
            workspace.Sheets.Add(newSheet);
            workspace.ActiveSheet ??= newSheet;
            RestorePendingConnectionStatus(workspace, newSheet);

            if (activate)
                TryActivate(workspace, newSheet);

            OnPropertyChanged(nameof(Sheets));
            return newSheet;
        }

        private static void RestorePendingConnectionStatus(ConnectionWorkspaceViewModel workspace, SheetViewModel sheet)
        {
            if (!workspace.RequiresSshConnection && !workspace.Profile.RequiresRuntimeAttachment) return;
            workspace.StatusText = workspace.RequiresSshConnection ? "SSH 연결 필요" : "연결 필요";
            workspace.ConnectionState = RuntimeConnectionState.Disconnected;
            string message = workspace.RequiresSshConnection
                ? ConnectionWorkspaceViewModel.SshConnectionRequiredMessage
                : workspace.Profile.RuntimeAttachmentError ??
                  (workspace.RuntimeKind == RuntimeKind.Kubernetes
                    ? "Kubernetes 배포 설계에서 이 프로젝트의 컨텍스트를 연결해 주세요."
                    : "연결 관리에서 이 프로젝트의 Docker 대상을 연결해 주세요.");
            MarkSheetRuntimeUnavailable(sheet, message);
        }

        internal void BindRestoredSshConnection(ConnectionWorkspaceViewModel workspace, DockerApiService verified)
        {
            if (!Workspaces.Contains(workspace) || !workspace.RequiresSshConnection ||
                workspace.DockerService is not DockerApiService deferred)
                throw new InvalidOperationException("다시 연결할 저장된 SSH 워크스페이스를 찾을 수 없습니다.");

            ConnectionProfile verifiedProfile = verified.CurrentProfile;
            bool attachmentChanged = workspace.Profile.RequiresRuntimeAttachment ||
                !ConnectionProfile.IsSameSshConnection(workspace.Profile, verifiedProfile);
            deferred.AdoptVerifiedSshConnection(verified);
            foreach (ConnectionWorkspaceViewModel connection in Workspaces.Where(item => ReferenceEquals(item.DockerService, deferred)))
            {
                foreach (ConnectionProfile profile in connection.Sheets.Select(sheet => sheet.Profile).Prepend(connection.Profile))
                {
                    profile.ApplySshAttachment(deferred.CurrentProfile);
                }
                connection.NotifySshConnectionChanged();
            }

            SetRuntimeConnectionState(deferred, RuntimeConnectionState.Connected, runtimeKind: workspace.RuntimeKind);
            if (attachmentChanged) MarkAsModified();
        }

        internal void BindRestoredDockerConnection(ConnectionWorkspaceViewModel workspace, DockerApiService verified)
        {
            if (!Workspaces.Contains(workspace) || workspace.DockerService is not DockerApiService deferred)
                throw new InvalidOperationException("다시 연결할 워크스페이스를 찾을 수 없습니다.");

            deferred.AdoptVerifiedDockerConnection(verified);
            foreach (SheetViewModel sheet in workspace.Sheets)
                sheet.Profile.ApplyDockerAttachment(verified.CurrentProfile);
            workspace.Profile.ApplyDockerAttachment(verified.CurrentProfile);
            workspace.NotifySshConnectionChanged();
            SetRuntimeConnectionState(deferred, RuntimeConnectionState.Connected, runtimeKind: workspace.RuntimeKind);
            MarkAsModified();
        }

        private void ConfigureRuntimeRefresh(SheetViewModel sheet)
        {
            _mainVm.History.RegisterSheet(sheet);
            sheet.SynchronizationModified -= Sheet_SynchronizationModified;
            sheet.SynchronizationModified += Sheet_SynchronizationModified;
            sheet.StartSynchronizationTracking();
            sheet.RuntimeResourcesChangedAsync = async () =>
            {
                if (ReferenceEquals(ActiveSheet, sheet) && _mainVm.Explorer != null)
                    await _mainVm.RefreshRuntimeResourcesAsync();
            };
        }

        internal bool CanDeleteSheet(SheetViewModel sheet) =>
            FindWorkspaceContaining(sheet) is { Sheets.Count: > 1 };

        internal bool IsSheetInUse(SheetViewModel sheet) =>
            sheet.IsRuntimeMutationInProgress || sheet.SyncCondition == SheetSyncCondition.Applying ||
            sheet.Nodes.Any(node => node.IsBusyCreating) || _mainVm.History.IsSheetBusy(sheet);

        public bool DeleteSheet(SheetViewModel sheet)
        {
            if (!CanStartSheetDeletion(sheet))
                return false;
            return DeleteSheetCore(sheet);
        }

        private bool CanStartSheetDeletion(SheetViewModel sheet) =>
            _sheetPendingDeletion == null && CanDeleteSheet(sheet) && !IsSheetInUse(sheet) &&
            (sheet != ActiveSheet || ConfirmSelectionChange());

        internal async Task<bool> DeleteSheetWithCleanupAsync(
            SheetViewModel sheet,
            Func<Task<bool>> cleanupAsync)
        {
            if (!CanStartSheetDeletion(sheet))
                return false;

            _sheetPendingDeletion = sheet;
            try
            {
                if (!await cleanupAsync())
                    return false;

                return DeleteSheetCore(sheet);
            }
            finally
            {
                _sheetPendingDeletion = null;
            }
        }

        private bool DeleteSheetCore(SheetViewModel sheet)
        {
            var workspace = FindWorkspaceContaining(sheet);
            if (workspace == null || workspace.Sheets.Count <= 1) return false;

            if (ActiveSheet == sheet || workspace.ActiveSheet == sheet)
            {
                int index = workspace.Sheets.IndexOf(sheet);
                int nextIndex = index > 0 ? index - 1 : index + 1;
                SheetViewModel nextSheet = workspace.Sheets[nextIndex];
                if (ActiveSheet == sheet)
                    ApplySelection(workspace, nextSheet);
                else
                    workspace.ActiveSheet = nextSheet;
            }

            DetachSheet(sheet);
            workspace.Sheets.Remove(sheet);
            OnPropertyChanged(nameof(Sheets));
            MarkAsModified();
            return true;
        }

        public async Task ToggleSheetSynchronizationAsync(SheetViewModel sheet)
        {
            if (!AllSheets.Contains(sheet))
                return;

            if (sheet.IsSyncEnabled)
            {
                if (sheet.HasDockerResources)
                {
                    _dialogService.ShowInfo(
                        "Docker 관련 리소스가 남아 있는 시트는 비동기화로 전환할 수 없습니다.",
                        "비동기화 전환");
                    return;
                }

                sheet.SyncParticipation = SheetSyncParticipation.Excluded;
                _mainVm.Inspector?.ClearSelection();
                _mainVm.RefreshRuntimeSynchronizationForActiveSheet();
                MarkAsModified();
                return;
            }

            if (await _mainVm.EnableSheetSynchronizationAsync(sheet))
                MarkAsModified();
        }

        public void EnterUnsynchronizedModeForUnavailableRuntime(SheetViewModel sheet)
        {
            if (!AllSheets.Contains(sheet) || !sheet.SupportsDockerSynchronization)
                return;

            sheet.SyncParticipation = SheetSyncParticipation.Excluded;
            _mainVm.Inspector?.ClearSelection();
            _mainVm.RefreshRuntimeSynchronizationForActiveSheet();
            MarkAsModified();
        }

        private void NavigateSheet(int direction)
        {
            if (ActiveSheet == null || Sheets.Count <= 1) return;
            int currentIndex = Sheets.IndexOf(ActiveSheet);
            if (currentIndex < 0) return;
            int newIndex = (currentIndex + direction + Sheets.Count) % Sheets.Count;
            TrySelectSheet(Sheets[newIndex], showSheetLayer: true);
        }

        private async Task ExecuteResetProjectAsync()
        {
            if (WarnIfDockerResourcesRemain())
                return;

            int activeCreationTaskCount = ActiveCreationTaskCount;
            if (activeCreationTaskCount > 0)
            {
                bool continueReset = _dialogService.ShowConfirm(
                    $"현재 생성 작업이 진행 중입니다. ({activeCreationTaskCount}개)\n" +
                    "모든 시트를 비우면 Docker 리소스가 일부 생성된 상태로 남을 수 있습니다. 계속하시겠습니까?",
                    "작업 진행 중");
                if (!continueReset)
                    return;
            }

            if (IsModified)
            {
                DialogChoice choice = _dialogService.ShowYesNoCancel(
                    "현재 프로젝트에 저장되지 않은 변경 사항이 있습니다.\n\n" +
                    "예: 저장한 뒤 모든 시트를 비웁니다.\n" +
                    "아니오: 저장하지 않고 모든 시트를 비웁니다.\n" +
                    "취소: 현재 프로젝트로 돌아갑니다.\n\n" +
                    "실제 Docker 및 Kubernetes 리소스는 삭제되지 않습니다.",
                    "모든 시트 비우기");
                if (choice == DialogChoice.Cancel)
                    return;

                if (choice == DialogChoice.Yes)
                {
                    if (!await SaveProjectAsync())
                        return;

                    if (IsModified || ActiveCreationTaskCount > activeCreationTaskCount)
                    {
                        _dialogService.ShowInfo(
                            "저장 중 프로젝트 상태가 변경되어 시트를 비우지 않았습니다.",
                            "모든 시트 비우기");
                        return;
                    }

                    if (WarnIfDockerResourcesRemain())
                        return;
                }
            }
            else if (!_dialogService.ShowConfirm(
                         "모든 Docker Engine, Swarm, Kubernetes 시트와 워크스페이스를 비우고 " +
                         "Local PC의 빈 Sheet 1만 남기시겠습니까?\n\n실제 Docker 및 Kubernetes 리소스는 삭제되지 않습니다.",
                         "모든 시트 비우기"))
            {
                return;
            }

            ClearAllWorkspaces();
            AddSheet(markModified: false);
            IsWorkspaceLayer = true;
            BeginFileSession(baseline: null);
            CurrentFilePath = null;
            FileService.ClearLastFilePath();
            IsModified = false;
        }

        public bool ClearSheetContents(SheetViewModel? targetSheet)
        {
            if (targetSheet == null || !AllSheets.Contains(targetSheet))
                return false;

            int activeCreationCount = targetSheet.Nodes.Count(node => node.IsBusyCreating);
            string creationWarning = activeCreationCount > 0
                ? $"\n\n이 시트에서 생성 작업 {activeCreationCount}개가 진행 중입니다. " +
                  "화면을 비워도 이미 시작된 런타임 작업은 계속될 수 있습니다."
                : string.Empty;
            bool confirmed = _dialogService.ShowConfirm(
                $"'{targetSheet.Title}' 시트에 표시된 노드, 연결선, 그룹을 모두 지우시겠습니까?" +
                creationWarning +
                "\n\n실제 Docker 및 Kubernetes 리소스는 삭제되지 않습니다.",
                "현재 시트 비우기");
            if (!confirmed)
                return false;

            if (ReferenceEquals(ActiveSheet, targetSheet))
                _mainVm.Inspector?.ClearSelection();

            targetSheet.ClearContents();
            MarkAsModified();
            return true;
        }

        private bool WarnIfDockerResourcesRemain()
        {
            if (!AllSheets.Any(sheet => sheet.SupportsDockerSynchronization && sheet.HasDockerResources))
                return false;

            _dialogService.ShowInfo(
                "Docker 리소스가 남아 있는 시트는 먼저 '현재 시트 비우기'로 Docker와 함께 정리해 주세요.",
                "모든 시트 비우기");
            return true;
        }

        // --- 5. 이벤트 감시 (Dirty Tracking) ---
        public void MarkAsModified() => IsModified = true;

        private void AttachSheetEvents()
        {
            if (ActiveSheet == null) return;
            ActiveSheet.Nodes.CollectionChanged += Nodes_CollectionChanged;
            ActiveSheet.Groups.CollectionChanged += Groups_CollectionChanged;
            ActiveSheet.Connectors.CollectionChanged += Connectors_CollectionChanged;

            foreach (var node in ActiveSheet.Nodes)
            {
                node.OnModified += Node_OnModified;
                node.OnPositionChanged += Connectable_OnPositionChanged;
            }
            foreach (var group in ActiveSheet.Groups)
            {
                group.OnModified += Node_OnModified;
                group.OnPositionChanged += Connectable_OnPositionChanged;
            }
            foreach (var conn in ActiveSheet.Connectors) conn.OnModified += Connector_OnModified;
        }

        public void UnsubscribeSheetEvents(SheetViewModel sheet)
        {
            if (sheet == null) return;
            sheet.Nodes.CollectionChanged -= Nodes_CollectionChanged;
            sheet.Groups.CollectionChanged -= Groups_CollectionChanged;
            sheet.Connectors.CollectionChanged -= Connectors_CollectionChanged;

            foreach (var node in sheet.Nodes)
            {
                node.OnModified -= Node_OnModified;
                node.OnPositionChanged -= Connectable_OnPositionChanged;
            }
            foreach (var group in sheet.Groups)
            {
                group.OnModified -= Node_OnModified;
                group.OnPositionChanged -= Connectable_OnPositionChanged;
            }
            foreach (var conn in sheet.Connectors) conn.OnModified -= Connector_OnModified;
        }

        private void Nodes_CollectionChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
        {
            var ownerSheet = AllSheets.FirstOrDefault(sheet => ReferenceEquals(sheet.Nodes, sender));
            if (e.NewItems != null)
            {
                foreach (NodeViewModel node in e.NewItems)
                {
                    node.OnModified += Node_OnModified;
                    node.OnPositionChanged += Connectable_OnPositionChanged;
                    if (ownerSheet != null)
                        node.ParentSheet = ownerSheet;
                }
            }

            if (e.OldItems != null)
            {
                foreach (NodeViewModel node in e.OldItems)
                {
                    node.OnModified -= Node_OnModified;
                    node.OnPositionChanged -= Connectable_OnPositionChanged;
                    if (ownerSheet != null && ReferenceEquals(node.ParentSheet, ownerSheet))
                        node.ParentSheet = null;
                    node.Dispose();
                }
            }
            ownerSheet?.NotifyDockerResourcePresenceChanged();
            _mainVm.Explorer?.UpdateAvailableItems();
            MarkAsModified();
        }

        private bool ConfirmLeaveActiveCreationTasks(string action)
        {
            int count = ActiveCreationTaskCount;
            return _dialogService.ShowConfirm(
                $"현재 생성 작업이 진행 중입니다. ({count}개)\n{action}\n\n작업 중에 화면을 벗어나면 Docker 리소스가 일부 생성된 상태로 남을 수 있습니다.",
                "작업 진행 중");
        }

        private void Groups_CollectionChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
        {
            var ownerSheet = AllSheets.FirstOrDefault(sheet => ReferenceEquals(sheet.Groups, sender));
            if (e.NewItems != null)
            {
                foreach (GroupViewModel group in e.NewItems)
                {
                    group.OnModified += Node_OnModified;
                    group.OnPositionChanged += Connectable_OnPositionChanged;
                }
            }
            if (e.OldItems != null)
            {
                foreach (GroupViewModel group in e.OldItems)
                {
                    group.OnModified -= Node_OnModified;
                    group.OnPositionChanged -= Connectable_OnPositionChanged;
                }
            }
            ownerSheet?.NotifyDockerResourcePresenceChanged();
            _mainVm.Explorer?.UpdateAvailableItems();
            MarkAsModified();
        }

        private void Connectors_CollectionChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
        {
            if (e.NewItems != null)
            {
                foreach (ConnectorViewModel conn in e.NewItems)
                {
                    conn.OnModified += Connector_OnModified;
                    MarkSwarmTopologyDirty(conn);
                }
            }
            if (e.OldItems != null)
            {
                foreach (ConnectorViewModel conn in e.OldItems)
                {
                    conn.OnModified -= Connector_OnModified;
                    MarkSwarmTopologyDirty(conn);
                }
            }
            MarkAsModified();
        }

        public void MoveSheet(int oldIndex, int newIndex)
        {
            if (oldIndex < 0 || oldIndex >= Sheets.Count || newIndex < 0 || newIndex >= Sheets.Count || oldIndex == newIndex) return;
            Sheets.Move(oldIndex, newIndex);
            MarkAsModified();
        }

        public void RenameSheet(SheetViewModel sheet, string newName)
        {
            if (sheet == null || string.IsNullOrWhiteSpace(newName)) return;

            sheet.Title = newName.Trim();
            MarkAsModified();
        }

        public void RenameWorkspace(ConnectionWorkspaceViewModel workspace, string newName)
        {
            if (workspace == null || string.IsNullOrWhiteSpace(newName)) return;

            string trimmed = newName.Trim();
            workspace.DisplayName = trimmed;
            workspace.Profile.Name = trimmed;
            foreach (var sheet in workspace.Sheets)
            {
                sheet.Profile.Name = trimmed;
            }
            MarkAsModified();
        }

        public bool RemoveWorkspace(ConnectionWorkspaceViewModel workspace)
        {
            int workspaceIndex = Workspaces.IndexOf(workspace);
            if (workspaceIndex < 0 || Workspaces.Count <= 1)
                return false;

            if (_sheetPendingDeletion != null && workspace.Sheets.Contains(_sheetPendingDeletion))
                return false;

            if (workspace.Profile.Type == EndpointType.Local &&
                workspace.RuntimeKind == RuntimeKind.DockerEngine)
                return false;

            if (workspace.Sheets.Any(IsSheetInUse))
                return false;

            if (ActiveWorkspace == workspace)
            {
                ConnectionWorkspaceViewModel nextWorkspace = Workspaces[workspaceIndex > 0 ? workspaceIndex - 1 : workspaceIndex + 1];
                if (!TryActivate(nextWorkspace, GetRememberedSheet(nextWorkspace)))
                    return false;
            }

            Workspaces.Remove(workspace);
            MarkAsModified();
            foreach (SheetViewModel sheet in workspace.Sheets.ToList())
                DetachSheet(sheet);

            if (!IsServiceUsedByAnyWorkspace(workspace.DockerService))
                ReleaseWorkspaceConnection(workspace);
            return true;
        }

        public void ClearAllWorkspaces()
        {
            ApplySelection(null, null);

            var workspaces = Workspaces.ToList();
            var ownedConnections = workspaces
                .Where(workspace => workspace.DockerService != _defaultDockerService)
                .GroupBy(workspace => workspace.DockerService, ReferenceEqualityComparer.Instance)
                .Select(group => group.First())
                .ToList();

            foreach (var sheet in workspaces.SelectMany(workspace => workspace.Sheets).ToList())
            {
                DetachSheet(sheet);
            }

            Workspaces.Clear();

            foreach (var workspace in ownedConnections)
                ReleaseWorkspaceConnection(workspace);
        }

        private void ReleaseWorkspaceConnection(ConnectionWorkspaceViewModel workspace)
        {
            try
            {
                ReleaseTunnel(workspace.Profile);
            }
            catch (Exception ex)
            {
                AppLog.Warning("워크스페이스의 SSH 터널을 정리하지 못했습니다.", ex);
            }

            if (workspace.DockerService == _defaultDockerService)
                return;

            try
            {
                _mainVm.DockerServiceFactory.Release(workspace.DockerService);
            }
            catch (Exception ex)
            {
                AppLog.Warning("워크스페이스의 런타임 연결을 정리하지 못했습니다.", ex);
            }
        }

        private void DetachSheet(SheetViewModel sheet)
        {
            _mainVm.History.RemoveSheet(sheet);
            UnsubscribeSheetEvents(sheet);
            sheet.SynchronizationModified -= Sheet_SynchronizationModified;
            sheet.RuntimeResourcesChangedAsync = null;

            foreach (NodeViewModel node in sheet.Nodes.ToList())
            {
                if (ReferenceEquals(node.ParentSheet, sheet))
                    node.ParentSheet = null;
            }

            foreach (GroupViewModel group in sheet.Groups.ToList())
            {
                if (ReferenceEquals(group.ParentSheet, sheet))
                    group.ParentSheet = null;
            }

            sheet.Dispose();
        }

        public IDockerService? FindDockerServiceForConnection(ConnectionProfile profile)
        {
            return Workspaces
                .FirstOrDefault(workspace => ConnectionProfile.IsSameConnection(workspace.Profile, profile))
                ?.DockerService;
        }

        private ConnectionWorkspaceViewModel EnsureLocalWorkspace()
        {
            var localProfile = new ConnectionProfile { Name = "Local PC", Type = EndpointType.Local };
            return AddWorkspace(
                localProfile,
                _defaultDockerService,
                activate: true,
                createInitialSheet: false,
                markModified: false);
        }

        private ConnectionWorkspaceViewModel? FindWorkspaceContaining(SheetViewModel sheet)
        {
            return Workspaces.FirstOrDefault(w => w.Sheets.Contains(sheet));
        }

        private ConnectionWorkspaceViewModel? FindWorkspaceByProfile(ConnectionProfile profile)
        {
            return Workspaces.FirstOrDefault(w => IsSameProfile(w.Profile, profile));
        }

        internal static bool IsSameProfile(ConnectionProfile left, ConnectionProfile right)
        {
            if (left.RuntimeKind != right.RuntimeKind) return false;
            if (left.RuntimeKind == RuntimeKind.Kubernetes)
                return left.IsSameKubernetesTarget(right);
            if (left.Type != right.Type) return false;
            if (left.Type == EndpointType.Local) return true;
            if (left.Type == EndpointType.DockerContext)
            {
                return string.Equals(left.Name, right.Name, StringComparison.OrdinalIgnoreCase)
                    && ConnectionProfile.IsSameDockerContextConnection(left, right);
            }

            return string.Equals(left.Name, right.Name, StringComparison.OrdinalIgnoreCase)
                && ConnectionProfile.IsSameSshConnection(left, right);
        }

        private bool IsServiceUsedByAnyWorkspace(IDockerService dockerService)
        {
            return Workspaces.Any(workspace => ReferenceEquals(workspace.DockerService, dockerService));
        }

        private static void DisposeUnownedConnection(ConnectionProfile profile, IDockerService dockerService)
        {
            ReleaseTunnel(profile);
            dockerService.Dispose();
        }

        private static void ReleaseTunnel(ConnectionProfile profile) => profile.SshTunnel?.Dispose();

        private static string GetRuntimeLabel(RuntimeKind runtimeKind) => runtimeKind switch
        {
            RuntimeKind.DockerEngine => "Docker",
            RuntimeKind.DockerSwarm => "Swarm",
            RuntimeKind.Kubernetes => "Kubernetes",
            _ => runtimeKind.ToString()
        };

        private void Node_OnModified(object? sender, EventArgs e)
        {
            MarkAsModified();
        }

        private void Sheet_SynchronizationModified(object? sender, EventArgs e)
        {
            MarkAsModified();
        }

        private void Connectable_OnPositionChanged(object? sender, EventArgs e)
        {
            if (sender is NodeViewModel { ResourceKind: RuntimeResourceKind.SwarmService } service)
            {
                bool touchesOverlay = service.ParentSheet?.Groups.Any(group =>
                    group.ResourceKind == RuntimeResourceKind.SwarmOverlayNetwork &&
                    (group.ContainedNodes.Contains(service) ||
                     (service.CenterX >= group.X && service.CenterX <= group.X + group.Width &&
                      service.CenterY >= group.Y && service.CenterY <= group.Y + group.Height))) == true;
                if (touchesOverlay)
                    service.IsSwarmDiagramDirty = true;
            }
            else if (sender is GroupViewModel { ResourceKind: RuntimeResourceKind.SwarmOverlayNetwork } group)
            {
                foreach (NodeViewModel containedService in group.ContainedNodes.Where(node =>
                             node.ResourceKind == RuntimeResourceKind.SwarmService))
                {
                    containedService.IsSwarmDiagramDirty = true;
                }
            }
        }

        private void Connector_OnModified(object? sender, EventArgs e)
        {
            if (sender is ConnectorViewModel connector)
                MarkSwarmTopologyDirty(connector);
            MarkAsModified();
        }

        private static void MarkSwarmTopologyDirty(ConnectorViewModel connector)
        {
            if (connector.RelationType is not (RelationType.VolumeMount or
                RelationType.SwarmPublishedPort or
                RelationType.SwarmSecretReference or
                RelationType.SwarmConfigReference))
            {
                return;
            }

            foreach (NodeViewModel service in new[] { connector.Source, connector.Target }
                         .OfType<NodeViewModel>()
                         .Where(node => node.ResourceKind == RuntimeResourceKind.SwarmService))
            {
                service.IsSwarmDiagramDirty = true;
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            ClearAllWorkspaces();
            GC.SuppressFinalize(this);
        }
    }
}
