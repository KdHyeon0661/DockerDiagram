using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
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
    /// Docker 연결 상태와 동기화 시트의 읽기 전용 리소스 갱신을 관리합니다.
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
            _autoSyncTimer = new DispatcherTimer { Interval = RuntimeSyncTiming.RuntimePollInterval };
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
            if (available && CanProbe(connection))
                await connection.RequestAsync(CanRefresh(connection) ? DockerInventorySections.All : DockerInventorySections.None);
        }

        internal async Task<bool> ReconnectAsync(SheetViewModel sheet)
        {
            if (_disposed || !sheet.SupportsDockerSynchronization)
                return false;

            ConnectionWorkspaceViewModel? workspace = _sheetManager.Workspaces
                .FirstOrDefault(candidate => candidate.Sheets.Contains(sheet));
            if (workspace == null || workspace.RequiresSshConnection || workspace.Profile.RequiresRuntimeAttachment)
                return false;

            WorkspaceSync connection = GetOrCreateConnection(workspace);
            connection.IsPaused = false;
            Start();

            bool available;
            if (CanProbe(connection))
            {
                await connection.RequestAsync(
                    CanRefresh(connection) ? DockerInventorySections.All : DockerInventorySections.None,
                    requireImmediateHealthCheck: true);
                available = workspace.ConnectionState == RuntimeConnectionState.Connected;
            }
            else
            {
                // Explicit reconnect also checks a previously excluded sheet without loading its inventory.
                available = await workspace.DockerService.PingAsync(connection.Token);
                if (_disposed || connection.Token.IsCancellationRequested || !workspace.Sheets.Contains(sheet))
                    return false;

                if (available)
                {
                    workspace.ConnectionState = RuntimeConnectionState.Connected;
                    workspace.StatusText = "온라인";
                }
                else
                {
                    MarkUnavailable(connection, "Docker 엔진에 연결할 수 없습니다.");
                }
            }

            if (_disposed || connection.Token.IsCancellationRequested || !workspace.Sheets.Contains(sheet))
                return false;

            if (!sheet.IsSyncEnabled)
            {
                if (available)
                {
                    sheet.IsRuntimeUnavailable = false;
                    sheet.RuntimeStatusMessage = string.Empty;
                }
                else
                {
                    SheetManagerViewModel.MarkSheetRuntimeUnavailable(sheet, connection.Status);
                }
            }

            return available;
        }

        public Task RequestSyncAsync()
        {
            ReconcileWatchers();
            ConnectionWorkspaceViewModel? workspace = _sheetManager.ActiveWorkspace;
            return workspace != null &&
                   _sheetManager.ActiveSheet?.IsSyncEnabled == true &&
                   _connections.TryGetValue(workspace, out WorkspaceSync? connection) &&
                   CanRefresh(connection)
                ? connection.RequestAsync(DockerInventorySections.All)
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
                if (workspace.RequiresSshConnection)
                {
                    WorkspaceSync disconnected = GetOrCreateConnection(workspace);
                    if (disconnected.Status != ConnectionWorkspaceViewModel.SshConnectionRequiredMessage ||
                        workspace.ConnectionState != RuntimeConnectionState.Disconnected)
                    {
                        MarkUnavailable(disconnected, ConnectionWorkspaceViewModel.SshConnectionRequiredMessage);
                        workspace.StatusText = "SSH 연결 필요";
                        workspace.NotifySshConnectionChanged();
                    }
                    disconnected.IsRefreshingInventory = false;
                    continue;
                }

                bool newConnection = !_connections.TryGetValue(workspace, out WorkspaceSync? connection);
                if (connection == null)
                {
                    if (!workspace.IsLocalDocker && !ShouldRefreshInventory(workspace)) continue;
                    connection = GetOrCreateConnection(workspace);
                }

                bool refresh = CanRefresh(connection);
                if (refresh && workspace.RuntimeKind != RuntimeKind.Kubernetes &&
                    workspace.ConnectionState == RuntimeConnectionState.Connected)
                    connection.StartEventMonitor();
                else if (!refresh)
                    connection.StopEventMonitor();

                if (refresh && !connection.IsRefreshingInventory)
                    _ = connection.RequestAsync(DockerInventorySections.All);
                else if (newConnection && CanProbe(connection))
                    _ = connection.RequestAsync(DockerInventorySections.None);
                connection.IsRefreshingInventory = refresh;
            }
        }

        private bool ShouldRefreshInventory(ConnectionWorkspaceViewModel workspace) =>
            workspace.RuntimeKind == RuntimeKind.Kubernetes
                ? ReferenceEquals(_sheetManager.ActiveWorkspace, workspace) &&
                  _sheetManager.ActiveSheet?.IsSyncEnabled == true
                : workspace.Sheets.Any(sheet => sheet.IsSyncEnabled);

        private bool CanUseConnection(WorkspaceSync connection) =>
            !_disposed && _started && !connection.IsPaused && !connection.Token.IsCancellationRequested &&
            !connection.Workspace.RequiresSshConnection && !connection.Workspace.Profile.RequiresRuntimeAttachment &&
            _sheetManager.Workspaces.Contains(connection.Workspace);

        private bool CanProbe(WorkspaceSync connection) => CanUseConnection(connection) &&
            (connection.Workspace.IsLocalDocker || ShouldRefreshInventory(connection.Workspace));

        private bool CanRefresh(WorkspaceSync connection) =>
            CanUseConnection(connection) && ShouldRefreshInventory(connection.Workspace);

        private bool IsVisible(WorkspaceSync connection) =>
            ReferenceEquals(_sheetManager.ActiveWorkspace, connection.Workspace) &&
            _sheetManager.ActiveSheet is { IsSyncEnabled: true } sheet &&
            connection.Workspace.Sheets.Contains(sheet);

        private async Task RefreshConnectionAsync(WorkspaceSync connection)
        {
            if (!CanProbe(connection)) return;

            ConnectionWorkspaceViewModel workspace = connection.Workspace;
            CancellationToken cancellationToken = connection.Token;
            DockerInventorySections requested = connection.TakeRequestedSections();
            bool immediateHealthCheck = connection.TakeImmediateHealthCheck();
            bool checkingHealth = false;

            try
            {
                if (workspace.RuntimeKind == RuntimeKind.Kubernetes)
                {
                    if (requested == DockerInventorySections.None &&
                        workspace.ConnectionState == RuntimeConnectionState.Connected &&
                        !connection.IsKubernetesRefreshDue)
                        return;

                    if (_sheetManager.ActiveSheet is { } activeSheet)
                    {
                        await _explorer.RefreshActiveKubernetesAsync(activeSheet, cancellationToken);
                        connection.RecordKubernetesRefresh();
                    }
                    return;
                }

                checkingHealth = true;
                bool available = await workspace.DockerService.PingAsync(cancellationToken);
                checkingHealth = false;
                if (!CanProbe(connection)) return;
                if (!available)
                {
                    ReportHealthFailure(connection, immediateHealthCheck, requested);
                    return;
                }
                connection.ConsecutiveHealthFailures = 0;

                if (!CanRefresh(connection))
                {
                    MarkConnected(workspace, string.Empty);
                    return;
                }

                bool isSwarm = workspace.RuntimeKind == RuntimeKind.DockerSwarm;
                DockerInventorySections all = isSwarm ? DockerInventorySections.Swarm : DockerInventorySections.Engine;
                if (workspace.ConnectionState != RuntimeConnectionState.Connected || connection.IsFullRefreshDue)
                    requested = all;
                else if (requested == DockerInventorySections.None)
                {
                    requested = connection.FailedSections;
                    // Worker의 task 전환은 Manager의 이벤트 스트림만으로 모두 관찰할 수 없습니다.
                    if (isSwarm)
                        requested |= DockerInventorySections.Containers;
                }

                requested &= all;
                if (requested == DockerInventorySections.None)
                    return;

                const DockerInventorySections topology = DockerInventorySections.EngineTopology;
                // 다른 리소스와의 연결을 재배치할 때만 컨테이너, 볼륨, 네트워크를 함께 관찰합니다.
                if (!isSwarm && (requested & (DockerInventorySections.Volumes | DockerInventorySections.Networks)) != 0)
                    requested |= topology;
                bool reconcileTopology = !isSwarm && (requested & topology) == topology;
                var before = !isSwarm && (requested & topology) != 0
                    ? DockerSheetTopologyService.Capture(workspace.Sheets)
                    : null;
                DockerRuntimeInventory observed = await DockerRuntimeInventory.ReadAsync(
                    workspace.DockerService, isSwarm, requested, cancellationToken);
                if (!CanRefresh(connection)) return;
                if (reconcileTopology && before!.Values.Any(snapshot => snapshot.Items.Values.Any(key => key.IsValid)))
                {
                    string? selectedContainerId = IsVisible(connection)
                        ? _explorer.GetSelectedContainerId(_sheetManager.ActiveSheet)
                        : null;
                    await observed.CompleteContainerAttachmentsAsync(
                        workspace.DockerService, selectedContainerId, cancellationToken);
                    if (!CanRefresh(connection)) return;
                }

                if (requested == all)
                    connection.RecordFullRefresh();

                DockerInventorySections failed = observed.GetFailedSections(requested);
                connection.FailedSections = (connection.FailedSections & ~requested) | failed;
                connection.Inventory = observed.RetainFailedSections(connection.Inventory);
                const DockerInventorySections manager = DockerInventorySections.Containers | DockerInventorySections.Nodes;
                if (isSwarm && (failed & manager) == manager)
                {
                    MarkUnavailable(connection, "Swarm Manager API에 연결할 수 없습니다.");
                    return;
                }

                List<string> failures = DockerRuntimeInventory.GetFailedSectionNames(connection.FailedSections, isSwarm);
                connection.Status = failures.Count == 0
                    ? $"Last updated: {DateTime.Now:HH:mm:ss}"
                    : $"Partial sync: {string.Join(", ", failures)}";
                MarkConnected(workspace, failures.Count == 0 ? string.Empty : connection.Status);
                connection.StartEventMonitor();

                using (_explorer.DeferAvailableItemsUpdates())
                {
                    if ((requested & topology) != 0)
                        _explorer.UpdateDockerDiagramStates(workspace, observed);
                    if (isSwarm)
                    {
                        foreach (SheetViewModel sheet in workspace.Sheets.Where(sheet => sheet.IsSyncEnabled))
                            SwarmRuntimeRecoveryService.Reconcile(sheet, observed);
                    }
                    else if (reconcileTopology)
                    {
                        connection.Topology.Reconcile(workspace.Sheets, before!, observed, connection.Inventory);
                        if (IsVisible(connection) && _sheetManager.ActiveSheet is { } activeSheet)
                            _explorer.RemoveDetachedInspectorSelection(activeSheet);
                    }
                    ShowInventoryIfActive(connection);
                }

                if (IsVisible(connection) && (requested & topology) != 0)
                {
                    try
                    {
                        SheetViewModel? detailSheet = _sheetManager.ActiveSheet;
                        bool readStillCurrent = before == null ||
                            (detailSheet != null && before.TryGetValue(detailSheet, out var start) &&
                             start.Revision == detailSheet.RuntimeMutationRevision);
                        await _explorer.RefreshSelectedInspectorDetailsAsync(detailSheet, observed, readStillCurrent);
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
                if (checkingHealth)
                {
                    if (!CanProbe(connection)) return;
                    ReportHealthFailure(connection, immediateHealthCheck, requested);
                }
                else if (CanRefresh(connection))
                {
                    MarkUnavailable(connection, "Docker 연결 확인 실패 · 마지막 화면 유지");
                }
                AppLog.WarningThrottled("docker-sync-refresh", "Docker 리소스 목록 갱신 실패", ex);
            }
        }

        private void ReportHealthFailure(WorkspaceSync connection, bool immediate, DockerInventorySections requested)
        {
            if (immediate || !connection.Workspace.IsOnline ||
                ++connection.ConsecutiveHealthFailures >= DockerConnectionTiming.HealthFailureThreshold)
                MarkUnavailable(connection, "Docker 엔진에 연결할 수 없습니다.");
            else
                connection.QueueSections(requested);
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
            connection.ConsecutiveHealthFailures = 0;
            connection.StopEventMonitor();
            connection.Status = message;
            ConnectionWorkspaceViewModel workspace = connection.Workspace;
            foreach (SheetViewModel sheet in workspace.Sheets)
            {
                if (sheet.IsSyncEnabled)
                    SheetManagerViewModel.MarkSheetRuntimeUnavailable(sheet, message);
                else if (workspace.IsLocalDocker)
                {
                    sheet.RuntimeStatusMessage = message;
                    sheet.IsRuntimeUnavailable = true;
                }
            }
            workspace.StatusText = "오프라인";
            workspace.ConnectionState = RuntimeConnectionState.Disconnected;
            ShowInventoryIfActive(connection);
        }

        private static void MarkConnected(ConnectionWorkspaceViewModel workspace, string inventoryStatus)
        {
            foreach (SheetViewModel sheet in workspace.Sheets)
            {
                if (!sheet.IsSyncEnabled && !workspace.IsLocalDocker) continue;
                sheet.RuntimeStatusMessage = sheet.IsSyncEnabled ? inventoryStatus : string.Empty;
                sheet.IsRuntimeUnavailable = false;
            }
            workspace.StatusText = "온라인";
            workspace.ConnectionState = RuntimeConnectionState.Connected;
        }

        private async void AutoSyncTimer_Tick(object? sender, EventArgs e)
        {
            if (_disposed || !_started) return;
            ReconcileWatchers();
            await Task.WhenAll(_connections.Values.Where(CanProbe)
                .Select(connection => connection.RequestAsync(DockerInventorySections.None)).ToArray());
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
            bool reconcileAfterReconnect = false;
            bool recoveryRequested = false;
            while (!cancellationToken.IsCancellationRequested)
            {
                long subscriptionStart = Stopwatch.GetTimestamp();
                TimeSpan delay = RuntimeSyncTiming.InitialRetryDelay;
                try
                {
                    Task monitor = connection.Workspace.DockerService.MonitorDockerEventsAsync(progress, cancellationToken);
                    if (reconcileAfterReconnect)
                    {
                        connection.QueueSections(DockerInventorySections.All);
                        reconcileAfterReconnect = false;
                        recoveryRequested = true;
                    }
                    await monitor;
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

                // 빠르게 실패하는 이벤트 스트림은 재시도마다 전체 조회를 반복하지 않습니다.
                if (!recoveryRequested || Stopwatch.GetElapsedTime(subscriptionStart) >= RuntimeSyncTiming.RuntimePollInterval)
                    reconcileAfterReconnect = true;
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
            DockerInventorySections sections = SectionsForEvent(
                message, connection.Workspace.RuntimeKind == RuntimeKind.DockerSwarm);
            if (sections == DockerInventorySections.None) return;
            _dialogService.BeginInvokeOnUiThread(() =>
            {
                if (cancellationToken.IsCancellationRequested || !CanRefresh(connection)) return;
                connection.ScheduleEventRefresh(sections);
            });
        }

        internal static DockerInventorySections SectionsForEvent(Message message, bool isSwarm)
        {
            string type = (message.Type ?? string.Empty).ToLowerInvariant();
            if (isSwarm)
            {
                return type switch
                {
                    "container" or "service" or "task" => DockerInventorySections.Containers,
                    "node" => DockerInventorySections.Nodes | DockerInventorySections.Containers,
                    "network" => DockerInventorySections.Networks,
                    "volume" => DockerInventorySections.Volumes,
                    "secret" => DockerInventorySections.Secrets,
                    "config" => DockerInventorySections.Configs,
                    "swarm" => DockerInventorySections.Swarm,
                    _ => DockerInventorySections.None
                };
            }

            string action = (message.Action ?? string.Empty).ToLowerInvariant();
            return type switch
            {
                "container" when action is "start" or "stop" or "die" or "kill" or "restart" or "pause" or "unpause" or "oom" ||
                                 action.StartsWith("health_status", StringComparison.Ordinal)
                    => DockerInventorySections.Containers,
                "container" or "network" or "volume" => DockerInventorySections.EngineTopology,
                "image" => DockerInventorySections.Images,
                _ => DockerInventorySections.None
            };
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
            private int _requestedSections;
            private int _immediateHealthCheck;
            private DockerInventorySections _eventSections;
            private long? _lastFullRefresh;
            private long? _lastKubernetesRefresh;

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
            private CoalescingAsyncRequestPump Pump { get; }
            public DockerInventorySections FailedSections { get; set; }
            public int ConsecutiveHealthFailures { get; set; }
            public bool IsFullRefreshDue => _lastFullRefresh is not { } last ||
                Stopwatch.GetElapsedTime(last) >= RuntimeSyncTiming.DockerFullReconciliationInterval;
            public bool IsKubernetesRefreshDue => _lastKubernetesRefresh is not { } last ||
                Stopwatch.GetElapsedTime(last) >= RuntimeSyncTiming.KubernetesInventoryInterval;

            public DockerRuntimeInventory Inventory { get; set; } = new();
            public DockerSheetTopologyService Topology { get; } = new();
            public string Status { get; set; } = "Docker 리소스 불러오는 중…";
            public bool IsPaused { get; set; }
            public bool IsRefreshingInventory { get; set; }

            public void StartEventMonitor()
            {
                if (_eventTask is { IsCompleted: false }) return;
                StopEventMonitor();
                _events = new CancellationTokenSource();
                CancellationToken token = _events.Token;
                _eventTask = Task.Run(() => _owner.MonitorEventsLoopAsync(this, token), token);
            }

            public void RecordFullRefresh() => _lastFullRefresh = Stopwatch.GetTimestamp();
            public void RecordKubernetesRefresh() => _lastKubernetesRefresh = Stopwatch.GetTimestamp();

            public Task RequestAsync(DockerInventorySections sections, bool requireImmediateHealthCheck = false)
            {
                QueueSections(sections);
                if (requireImmediateHealthCheck)
                    Interlocked.Exchange(ref _immediateHealthCheck, 1);
                return Pump.RequestAsync();
            }

            public void QueueSections(DockerInventorySections sections) =>
                Interlocked.Or(ref _requestedSections, (int)sections);

            public DockerInventorySections TakeRequestedSections() =>
                (DockerInventorySections)Interlocked.Exchange(ref _requestedSections, 0);

            public bool TakeImmediateHealthCheck() => Interlocked.Exchange(ref _immediateHealthCheck, 0) != 0;

            public void ScheduleEventRefresh(DockerInventorySections sections)
            {
                _eventSections |= sections;
                if (!_eventTimer.IsEnabled) _eventTimer.Start();
            }

            private async void EventTimer_Tick(object? sender, EventArgs e)
            {
                _eventTimer.Stop();
                DockerInventorySections sections = _eventSections;
                _eventSections = DockerInventorySections.None;
                await RequestAsync(sections);
            }

            public void StopEventMonitor()
            {
                _eventTimer.Stop();
                _eventSections = DockerInventorySections.None;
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
