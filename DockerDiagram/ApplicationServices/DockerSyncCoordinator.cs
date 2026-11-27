using System.Collections.Specialized;
using System.ComponentModel;
using System.IO;
using System.Windows.Threading;
using Docker.DotNet.Models;
using DockerDiagram.Common;
using DockerDiagram.Contracts;
using DockerDiagram.Infrastructure;
using DockerDiagram.Models;
using DockerDiagram.ViewModels;

namespace DockerDiagram.ApplicationServices
{
    /// <summary>
    /// 동기화 시트가 있는 Docker 연결의 읽기 전용 리소스 갱신을 관리합니다.
    /// </summary>
    public sealed class DockerSyncCoordinator : IDisposable
    {
        private readonly ResourceExplorerViewModel _explorer;
        private readonly SheetManagerViewModel _sheetManager;
        private readonly IDialogService _dialogService;
        private readonly DispatcherTimer _autoSyncTimer;
        private readonly Dictionary<ConnectionWorkspaceViewModel, WorkspaceSync> _connections = new();
        private bool _started;
        private bool _disposed;

        public DockerSyncCoordinator(
            ResourceExplorerViewModel explorer,
            SheetManagerViewModel sheetManager,
            IDialogService dialogService,
            bool startImmediately = true)
        {
            _explorer = explorer ?? throw new ArgumentNullException(nameof(explorer));
            _sheetManager = sheetManager ?? throw new ArgumentNullException(nameof(sheetManager));
            _dialogService = dialogService ?? throw new ArgumentNullException(nameof(dialogService));
            _autoSyncTimer = new DispatcherTimer { Interval = RuntimeSyncTiming.FullSyncInterval };
            _autoSyncTimer.Tick += AutoSyncTimer_Tick;
            _sheetManager.PropertyChanged += SheetManager_PropertyChanged;
            _sheetManager.Workspaces.CollectionChanged += Workspaces_CollectionChanged;

            if (startImmediately)
                Start();
        }

        public void Start()
        {
            if (_disposed || _started) return;
            _started = true;
            _autoSyncTimer.Start();
            RefreshForActiveSheet();
        }

        public Task OnDockerStartedAsync() =>
            SetRuntimeAvailabilityAsync(_sheetManager.ActiveSheet, available: true);

        public async Task SetRuntimeAvailabilityAsync(SheetViewModel? sheet, bool available)
        {
            if (_disposed) return;

            ConnectionWorkspaceViewModel? workspace = _sheetManager.Workspaces.FirstOrDefault(
                candidate => sheet != null && candidate.Sheets.Contains(sheet));
            if (workspace == null)
            {
                Start();
                return;
            }

            WorkspaceSync connection = GetOrCreateConnection(workspace);
            connection.IsPaused = !available;
            if (!available)
                MarkUnavailable(connection, "Docker 오프라인 · 마지막 화면 유지");

            Start();
            ReconcileWatchers();
            if (available && CanRefresh(connection))
                await connection.Pump.RequestAsync();
        }

        public Task RequestSyncAsync()
        {
            ReconcileWatchers();
            ConnectionWorkspaceViewModel? workspace = _sheetManager.ActiveWorkspace;
            return workspace != null &&
                   _sheetManager.ActiveSheet?.IsSyncEnabled == true &&
                   _connections.TryGetValue(workspace, out WorkspaceSync? connection) &&
                   CanRefresh(connection)
                ? connection.Pump.RequestAsync()
                : Task.CompletedTask;
        }

        public void RefreshForActiveSheet()
        {
            if (_disposed) return;
            _explorer.ResetRuntimeViewWithoutQuery();
            if (_sheetManager.ActiveSheet?.IsSyncEnabled != true)
            {
                _explorer.LastSyncTime = "비동기화";
                ReconcileWatchers();
                return;
            }

            if (_sheetManager.ActiveWorkspace is { } workspace &&
                _connections.TryGetValue(workspace, out WorkspaceSync? connection) &&
                workspace.RuntimeKind != RuntimeKind.Kubernetes)
            {
                ShowInventoryIfActive(connection);
            }

            _ = RequestSyncAsync();
        }

        private WorkspaceSync GetOrCreateConnection(ConnectionWorkspaceViewModel workspace)
        {
            if (!_connections.TryGetValue(workspace, out WorkspaceSync? connection))
            {
                connection = new WorkspaceSync(this, workspace);
                _connections.Add(workspace, connection);
            }
            return connection;
        }

        private void ReconcileWatchers()
        {
            if (!_started || _disposed) return;

            foreach (ConnectionWorkspaceViewModel removed in _connections.Keys
                         .Where(workspace => !_sheetManager.Workspaces.Contains(workspace)).ToArray())
            {
                _connections[removed].Dispose();
                _connections.Remove(removed);
            }

            foreach (ConnectionWorkspaceViewModel workspace in _sheetManager.Workspaces)
            {
                if (!_connections.TryGetValue(workspace, out WorkspaceSync? connection))
                {
                    if (!ShouldObserve(workspace)) continue;
                    connection = GetOrCreateConnection(workspace);
                }

                bool refresh = CanRefresh(connection);
                if (refresh && workspace.RuntimeKind != RuntimeKind.Kubernetes &&
                    workspace.ConnectionState == RuntimeConnectionState.Connected)
                    connection.StartEventMonitor();
                else if (!refresh)
                    connection.StopEventMonitor();

                if (refresh && !connection.IsObserving)
                    _ = connection.Pump.RequestAsync();
                connection.IsObserving = refresh;
            }
        }

        private bool ShouldObserve(ConnectionWorkspaceViewModel workspace) =>
            workspace.RuntimeKind == RuntimeKind.Kubernetes
                ? ReferenceEquals(_sheetManager.ActiveWorkspace, workspace) &&
                  _sheetManager.ActiveSheet?.IsSyncEnabled == true
                : workspace.Sheets.Any(sheet => sheet.IsSyncEnabled);

        private bool CanRefresh(WorkspaceSync connection) =>
            !_disposed && _started && !connection.IsPaused && !connection.Token.IsCancellationRequested &&
            _sheetManager.Workspaces.Contains(connection.Workspace) &&
            ShouldObserve(connection.Workspace);

        private bool IsVisible(WorkspaceSync connection) =>
            ReferenceEquals(_sheetManager.ActiveWorkspace, connection.Workspace) &&
            _sheetManager.ActiveSheet is { IsSyncEnabled: true } sheet &&
            connection.Workspace.Sheets.Contains(sheet);

        private async Task RefreshConnectionAsync(WorkspaceSync connection)
        {
            if (!CanRefresh(connection)) return;

            ConnectionWorkspaceViewModel workspace = connection.Workspace;
            CancellationToken cancellationToken = connection.Token;

            try
            {
                if (workspace.RuntimeKind == RuntimeKind.Kubernetes)
                {
                    if (_sheetManager.ActiveSheet is { } activeSheet)
                        await _explorer.RefreshActiveKubernetesAsync(activeSheet);
                    return;
                }

                if (workspace.Profile.Type == EndpointType.Local &&
                    OperatingSystem.IsWindows() && !DockerServiceHelper.IsDockerRunning())
                {
                    MarkUnavailable(connection, "Docker stopped");
                    return;
                }

                bool available = await workspace.DockerService.PingAsync(cancellationToken);
                if (!CanRefresh(connection)) return;
                if (!available)
                {
                    MarkUnavailable(connection, "Docker 엔진에 연결할 수 없습니다.");
                    return;
                }

                bool isSwarm = workspace.RuntimeKind == RuntimeKind.DockerSwarm;
                var before = isSwarm ? null : DockerSheetTopologyService.Capture(workspace.Sheets);
                DockerRuntimeInventory observed = await DockerRuntimeInventory.ReadAsync(
                    workspace.DockerService, isSwarm, cancellationToken);
                if (!CanRefresh(connection)) return;
                if (before?.Values.Any(snapshot => snapshot.Items.Values.Any(key => key.IsValid)) == true)
                {
                    await observed.CompleteContainerAttachmentsAsync(workspace.DockerService, cancellationToken);
                    if (!CanRefresh(connection)) return;
                }

                connection.Inventory = observed.RetainFailedSections(connection.Inventory);
                if (isSwarm && observed.Containers == null && observed.SwarmNodes == null)
                {
                    MarkUnavailable(connection, "Swarm Manager API에 연결할 수 없습니다.");
                    return;
                }

                List<string> failures = observed.GetFailedSections(isSwarm);
                connection.Status = failures.Count == 0
                    ? $"Last updated: {DateTime.Now:HH:mm:ss}"
                    : $"Partial sync: {string.Join(", ", failures)}";
                workspace.ConnectionState = RuntimeConnectionState.Connected;
                workspace.StatusText = "온라인";
                connection.StartEventMonitor();

                foreach (SheetViewModel sheet in workspace.Sheets.Where(sheet => sheet.IsSyncEnabled))
                {
                    sheet.IsRuntimeUnavailable = false;
                    sheet.RuntimeStatusMessage = failures.Count == 0 ? string.Empty : connection.Status;
                }

                using (_explorer.DeferAvailableItemsUpdates())
                {
                    _explorer.UpdateDockerDiagramStates(workspace, observed);
                    if (isSwarm)
                    {
                        foreach (SheetViewModel sheet in workspace.Sheets.Where(sheet => sheet.IsSyncEnabled))
                            SwarmRuntimeRecoveryService.Reconcile(sheet, observed);
                    }
                    else
                    {
                        connection.Topology.Reconcile(workspace.Sheets, before!, observed, connection.Inventory);
                        if (IsVisible(connection) && _sheetManager.ActiveSheet is { } activeSheet)
                            _explorer.RemoveDetachedInspectorSelection(activeSheet);
                    }
                    ShowInventoryIfActive(connection);
                }

                if (IsVisible(connection))
                {
                    try
                    {
                        await _explorer.RefreshSelectedInspectorDetailsAsync(_sheetManager.ActiveSheet, observed);
                    }
                    catch (Exception ex)
                    {
                        AppLog.WarningThrottled("docker-sync-details", "선택한 Docker 리소스 상세 갱신 실패", ex);
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // 워크스페이스 제거 또는 애플리케이션 종료
            }
            catch (Exception ex)
            {
                if (!CanRefresh(connection)) return;
                MarkUnavailable(connection, "Docker 연결 확인 실패 · 마지막 화면 유지");
                AppLog.WarningThrottled("docker-sync-refresh", "Docker 리소스 목록 갱신 실패", ex);
            }
        }

        private void ShowInventoryIfActive(WorkspaceSync connection)
        {
            if (IsVisible(connection))
                _explorer.ShowDockerInventory(
                    connection.Workspace.RuntimeKind == RuntimeKind.DockerEngine
                        ? connection.Topology.VisibleInventory(connection.Inventory)
                        : connection.Inventory,
                    connection.Status);
        }

        private void MarkUnavailable(WorkspaceSync connection, string message)
        {
            connection.StopEventMonitor();
            connection.Workspace.ConnectionState = RuntimeConnectionState.Disconnected;
            connection.Workspace.StatusText = "오프라인";
            connection.Status = message;
            foreach (SheetViewModel sheet in connection.Workspace.Sheets.Where(sheet => sheet.IsSyncEnabled))
                SheetManagerViewModel.MarkSheetRuntimeUnavailable(sheet, message);
            ShowInventoryIfActive(connection);
        }

        private async void AutoSyncTimer_Tick(object? sender, EventArgs e)
        {
            if (_disposed || !_started) return;
            ReconcileWatchers();
            await Task.WhenAll(_connections.Values.Where(CanRefresh)
                .Select(connection => connection.Pump.RequestAsync()).ToArray());
        }

        private void SheetManager_PropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(SheetManagerViewModel.ActiveSheet))
                RefreshForActiveSheet();
            else if (e.PropertyName == nameof(SheetManagerViewModel.Sheets))
                ReconcileWatchers();
        }

        private void Workspaces_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) =>
            ReconcileWatchers();

        private async Task MonitorEventsLoopAsync(WorkspaceSync connection, CancellationToken cancellationToken)
        {
            var progress = new Progress<Message>(message => OnDockerEventReceived(connection, message, cancellationToken));
            while (!cancellationToken.IsCancellationRequested)
            {
                TimeSpan delay = RuntimeSyncTiming.InitialRetryDelay;
                try
                {
                    await connection.Workspace.DockerService.MonitorDockerEventsAsync(progress, cancellationToken);
                }
                catch (Exception ex) when (cancellationToken.IsCancellationRequested &&
                    ex is OperationCanceledException or IOException or ObjectDisposedException)
                {
                    return;
                }
                catch (Exception ex)
                {
                    AppLog.WarningThrottled("docker-event-stream", "Docker 이벤트 스트림 연결 끊김; 재연결을 시도합니다.", ex);
                    delay = RuntimeSyncTiming.FailureRetryDelay;
                }

                try
                {
                    await Task.Delay(delay, cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return;
                }
            }
        }

        private void OnDockerEventReceived(
            WorkspaceSync connection,
            Message message,
            CancellationToken cancellationToken)
        {
            if (cancellationToken.IsCancellationRequested || !IsDiagramRelevantDockerEvent(message)) return;
            _dialogService.BeginInvokeOnUiThread(() =>
            {
                if (cancellationToken.IsCancellationRequested || !CanRefresh(connection)) return;
                connection.ScheduleEventRefresh();
            });
        }

        public static bool IsDiagramRelevantDockerEvent(Message message)
        {
            string type = message.Type ?? string.Empty;
            string action = message.Action ?? string.Empty;
            if (action.StartsWith("exec_", StringComparison.OrdinalIgnoreCase))
                return false;

            return type.Equals("container", StringComparison.OrdinalIgnoreCase) ||
                   type.Equals("volume", StringComparison.OrdinalIgnoreCase) ||
                   type.Equals("network", StringComparison.OrdinalIgnoreCase) ||
                   type.Equals("image", StringComparison.OrdinalIgnoreCase) ||
                   type.Equals("service", StringComparison.OrdinalIgnoreCase) ||
                   type.Equals("task", StringComparison.OrdinalIgnoreCase) ||
                   type.Equals("node", StringComparison.OrdinalIgnoreCase) ||
                   type.Equals("secret", StringComparison.OrdinalIgnoreCase) ||
                   type.Equals("config", StringComparison.OrdinalIgnoreCase) ||
                   type.Equals("swarm", StringComparison.OrdinalIgnoreCase);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _sheetManager.PropertyChanged -= SheetManager_PropertyChanged;
            _sheetManager.Workspaces.CollectionChanged -= Workspaces_CollectionChanged;
            _autoSyncTimer.Stop();
            _autoSyncTimer.Tick -= AutoSyncTimer_Tick;
            foreach (WorkspaceSync connection in _connections.Values)
                connection.Dispose();
            _connections.Clear();
        }

        private sealed class WorkspaceSync : IDisposable
        {
            private readonly DockerSyncCoordinator _owner;
            private readonly CancellationTokenSource _lifetime = new();
            private readonly DispatcherTimer _eventTimer;
            private CancellationTokenSource? _events;
            private Task? _eventTask;

            public WorkspaceSync(DockerSyncCoordinator owner, ConnectionWorkspaceViewModel workspace)
            {
                _owner = owner;
                Workspace = workspace;
                Token = _lifetime.Token;
                Pump = new CoalescingAsyncRequestPump(() => owner.RefreshConnectionAsync(this));
                _eventTimer = new DispatcherTimer { Interval = RuntimeSyncTiming.EventDebounceInterval };
                _eventTimer.Tick += EventTimer_Tick;
            }

            public ConnectionWorkspaceViewModel Workspace { get; }
            public CancellationToken Token { get; }
            public CoalescingAsyncRequestPump Pump { get; }
            public DockerRuntimeInventory Inventory { get; set; } = new();
            public DockerSheetTopologyService Topology { get; } = new();
            public string Status { get; set; } = "Docker 리소스 불러오는 중…";
            public bool IsPaused { get; set; }
            public bool IsObserving { get; set; }

            public void StartEventMonitor()
            {
                if (_eventTask is { IsCompleted: false }) return;
                StopEventMonitor();
                _events = new CancellationTokenSource();
                CancellationToken token = _events.Token;
                _eventTask = Task.Run(() => _owner.MonitorEventsLoopAsync(this, token), token);
            }

            public void ScheduleEventRefresh()
            {
                _eventTimer.Stop();
                _eventTimer.Start();
            }

            private async void EventTimer_Tick(object? sender, EventArgs e)
            {
                _eventTimer.Stop();
                await Pump.RequestAsync();
            }

            public void StopEventMonitor()
            {
                _eventTimer.Stop();
                if (_events is not { } events) return;

                Task? task = _eventTask;
                _events = null;
                _eventTask = null;
                events.Cancel();
                _ = ReleaseEventMonitorAsync(task, events);
            }

            private static async Task ReleaseEventMonitorAsync(Task? task, CancellationTokenSource events)
            {
                using (events)
                {
                    try
                    {
                        if (task != null)
                            await task.ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (events.IsCancellationRequested)
                    {
                    }
                    catch (Exception ex)
                    {
                        AppLog.Warning("Docker 이벤트 감시 종료 중 오류", ex);
                    }
                }
            }

            public void Dispose()
            {
                _eventTimer.Tick -= EventTimer_Tick;
                StopEventMonitor();
                _lifetime.Cancel();
                _lifetime.Dispose();
                Pump.Dispose();
            }
        }
    }
}
