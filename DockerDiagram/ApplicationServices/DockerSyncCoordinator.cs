using System.ComponentModel;
using System.IO;
using System.Threading;
using System.Windows.Threading;
using Docker.DotNet.Models;
using DockerDiagram.Common;
using DockerDiagram.Contracts;
using DockerDiagram.ViewModels;

namespace DockerDiagram.ApplicationServices
{
    /// <summary>
    /// Docker 리소스 목록의 읽기 전용 갱신을 직렬화합니다.
    /// 시트 동기화 참여 여부는 Docker 변경 계획에만 적용하며,
    /// 연결된 Docker의 런타임 인벤토리는 이벤트와 보조 주기로 계속 갱신합니다.
    /// </summary>
    public sealed class DockerSyncCoordinator : IDisposable
    {
        private readonly Func<IDockerService> _getActiveService;
        private readonly ResourceExplorerViewModel _explorer;
        private readonly SheetManagerViewModel _sheetManager;
        private readonly IDialogService _dialogService;
        private readonly DispatcherTimer _autoSyncTimer;
        private readonly DispatcherTimer _eventSyncTimer;
        private readonly CoalescingAsyncRequestPump _syncPump;
        private readonly SwarmRuntimeRecoveryService _swarmRecovery;
        private CancellationTokenSource? _eventsCts;
        private IDockerService? _eventsService;
        private Task? _eventsTask;
        private bool _runtimeSyncEnabled;
        private bool _disposed;

        public DockerSyncCoordinator(
            Func<IDockerService> getActiveService,
            ResourceExplorerViewModel explorer,
            SheetManagerViewModel sheetManager,
            IDialogService dialogService,
            bool startImmediately = true)
        {
            _getActiveService = getActiveService ?? throw new ArgumentNullException(nameof(getActiveService));
            _explorer = explorer ?? throw new ArgumentNullException(nameof(explorer));
            _sheetManager = sheetManager ?? throw new ArgumentNullException(nameof(sheetManager));
            _dialogService = dialogService ?? throw new ArgumentNullException(nameof(dialogService));
            _swarmRecovery = new SwarmRuntimeRecoveryService(explorer);
            _syncPump = new CoalescingAsyncRequestPump(SyncOnceAsync);

            _autoSyncTimer = new DispatcherTimer
            {
                Interval = RuntimeSyncTiming.FullSyncInterval
            };
            _autoSyncTimer.Tick += AutoSyncTimer_Tick;

            _eventSyncTimer = new DispatcherTimer
            {
                Interval = RuntimeSyncTiming.EventDebounceInterval
            };
            _eventSyncTimer.Tick += EventSyncTimer_Tick;

            _sheetManager.PropertyChanged += SheetManager_PropertyChanged;
            _runtimeSyncEnabled = startImmediately;
            if (startImmediately)
            {
                _autoSyncTimer.Start();
                _ = _syncPump.RequestAsync();
                RestartEventMonitor();
            }
        }

        public Task OnDockerStartedAsync() =>
            SetRuntimeAvailabilityAsync(available: true, refreshRuntimeResources: true);

        public async Task SetRuntimeAvailabilityAsync(
            bool available,
            bool refreshRuntimeResources = false)
        {
            if (_disposed) return;

            _runtimeSyncEnabled = available;
            if (!available)
            {
                _autoSyncTimer.Stop();
                _eventSyncTimer.Stop();
                StopEventMonitor();
                _explorer.LastSyncTime = "Docker 오프라인 · 마지막 화면 유지";
                return;
            }

            _explorer.LastSyncTime = "Docker 리소스 불러오는 중…";
            _autoSyncTimer.Start();

            // 온라인 전환 시 refreshRuntimeResources 값과 관계없이 최초 인벤토리는 반드시 읽습니다.
            // 이 작업은 Docker를 변경하지 않는 조회이며 시트의 동기화 참여 여부와도 무관합니다.
            await _syncPump.RequestAsync();
            if (_disposed || !_runtimeSyncEnabled) return;
            RestartEventMonitor();
        }

        /// <summary>
        /// 메뉴, 런타임 작업 완료 등 사용자가 촉발한 명시적 목록 갱신입니다.
        /// 목록 조회는 읽기 전용이므로 시트 동기화 참여 여부와 무관합니다.
        /// </summary>
        public Task RequestSyncAsync() =>
            _runtimeSyncEnabled && _sheetManager.ActiveSheet?.IsSyncEnabled == true
                ? _syncPump.RequestAsync()
                : Task.CompletedTask;

        /// <summary>
        /// 시트 전환 시 이전 연결의 목록을 지우고 현재 연결의 목록을 한 번 조회합니다.
        /// </summary>
        public void RefreshForActiveSheet()
        {
            if (_disposed) return;
            _explorer.ResetRuntimeViewWithoutQuery();
            if (!_runtimeSyncEnabled || _sheetManager.ActiveSheet?.IsSyncEnabled != true)
            {
                StopEventMonitor();
                return;
            }

            RestartEventMonitor();
            _ = _syncPump.RequestAsync();
        }

        private async Task SyncOnceAsync()
        {
            if (_disposed || !_runtimeSyncEnabled) return;

            SheetViewModel? sheet = _sheetManager.ActiveSheet;
            if (sheet?.IsSyncEnabled != true)
                return;

            IDockerService service = _getActiveService();
            SwarmRuntimeRecoveryService.SwarmSyncCheckpoint? checkpoint = _swarmRecovery.Capture(sheet);

            try
            {
                await _explorer.SyncCoreWithDockerEngineAsync(sheet, service);
                if (_disposed || !_runtimeSyncEnabled) return;
                if (checkpoint != null)
                {
                    await _swarmRecovery.ReconcileAsync(
                        checkpoint,
                        _sheetManager.ActiveSheet);
                }
            }
            catch (Exception ex)
            {
                AppLog.WarningThrottled(
                    "docker-sync-refresh",
                    "Docker 리소스 목록 갱신 실패",
                    ex.GetBaseException());
                if (ReferenceEquals(sheet, _sheetManager.ActiveSheet))
                    _explorer.LastSyncTime = "갱신 실패 · 자동 재시도 예정";
            }
        }

        private async void AutoSyncTimer_Tick(object? sender, EventArgs e)
        {
            if (_disposed || !_runtimeSyncEnabled) return;
            await _syncPump.RequestAsync();
            RestartEventMonitor();
        }

        private async void EventSyncTimer_Tick(object? sender, EventArgs e)
        {
            _eventSyncTimer.Stop();
            if (_disposed || !_runtimeSyncEnabled) return;
            await _syncPump.RequestAsync();
        }

        private void SheetManager_PropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName != nameof(SheetManagerViewModel.ActiveSheet)) return;
            RefreshForActiveSheet();
        }

        private void RestartEventMonitor()
        {
            if (_disposed || !_runtimeSyncEnabled || _sheetManager.ActiveSheet?.IsSyncEnabled != true) return;

            IDockerService service = _getActiveService();
            if (ReferenceEquals(service, _eventsService) &&
                _eventsCts is { IsCancellationRequested: false } &&
                _eventsTask is { IsCompleted: false })
            {
                return;
            }

            StopEventMonitor();

            _eventsService = service;
            _eventsCts = new CancellationTokenSource();
            CancellationToken token = _eventsCts.Token;
            _eventsTask = Task.Run(() => MonitorEventsLoopAsync(service, token), token);
        }

        private async Task MonitorEventsLoopAsync(IDockerService service, CancellationToken cancellationToken)
        {
            var progress = new Progress<Message>(message => OnDockerEventReceived(message, cancellationToken));

            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    await service.MonitorDockerEventsAsync(progress, cancellationToken);
                    if (!cancellationToken.IsCancellationRequested)
                        await Task.Delay(RuntimeSyncTiming.InitialRetryDelay, cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex) when (
                    cancellationToken.IsCancellationRequested &&
                    IsExpectedStreamShutdownException(ex))
                {
                    break;
                }
                catch (Exception ex)
                {
                    AppLog.WarningThrottled(
                        "docker-event-stream",
                        "Docker 이벤트 스트림 연결 끊김; 재연결을 시도합니다.",
                        ex);
                    try
                    {
                        await _dialogService.InvokeOnUiThreadAsync(() =>
                        {
                            if (!_disposed && _runtimeSyncEnabled)
                                _explorer.LastSyncTime = "Docker 이벤트 재연결 중 · 목록 유지";
                        });
                    }
                    catch (Exception) when (cancellationToken.IsCancellationRequested)
                    {
                        break;
                    }

                    try
                    {
                        await Task.Delay(RuntimeSyncTiming.FailureRetryDelay, cancellationToken);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                }
            }
        }

        private static bool IsExpectedStreamShutdownException(Exception exception) =>
            exception is OperationCanceledException or IOException or ObjectDisposedException;

        private void OnDockerEventReceived(Message message, CancellationToken cancellationToken)
        {
            if (cancellationToken.IsCancellationRequested || _disposed || !_runtimeSyncEnabled) return;
            if (!IsDiagramRelevantDockerEvent(message)) return;

            _dialogService.BeginInvokeOnUiThread(() =>
            {
                if (_disposed || !_runtimeSyncEnabled || cancellationToken.IsCancellationRequested) return;

                string action = string.IsNullOrWhiteSpace(message.Action) ? "changed" : message.Action;
                string type = string.IsNullOrWhiteSpace(message.Type) ? "docker" : message.Type;
                _explorer.LastSyncTime = $"Docker 변경 감지: {type}/{action}";

                // 마지막 관련 이벤트 이후 짧은 지연을 두고 한 번만 목록을 다시 읽습니다.
                _eventSyncTimer.Stop();
                _eventSyncTimer.Start();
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

        private void StopEventMonitor()
        {
            _eventSyncTimer.Stop();

            CancellationTokenSource? eventsCts = _eventsCts;
            Task? eventsTask = _eventsTask;
            _eventsCts = null;
            _eventsTask = null;
            _eventsService = null;

            if (eventsCts == null) return;

            eventsCts.Cancel();
            if (eventsTask == null)
            {
                eventsCts.Dispose();
                return;
            }

            _ = eventsTask.ContinueWith(
                completedTask =>
                {
                    if (completedTask.IsFaulted)
                    {
                        AppLog.Warning(
                            "Docker 이벤트 감시 종료 중 오류",
                            completedTask.Exception?.GetBaseException());
                    }

                    eventsCts.Dispose();
                },
                default,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _runtimeSyncEnabled = false;

            _sheetManager.PropertyChanged -= SheetManager_PropertyChanged;
            _autoSyncTimer.Stop();
            _autoSyncTimer.Tick -= AutoSyncTimer_Tick;
            _eventSyncTimer.Stop();
            _eventSyncTimer.Tick -= EventSyncTimer_Tick;
            _syncPump.Dispose();
            StopEventMonitor();
        }
    }
}
