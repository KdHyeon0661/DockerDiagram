using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Threading;
using DockerDiagram.ApplicationServices;
using DockerDiagram.Models;

namespace DockerDiagram.Views
{
    public partial class StackTemplateDeploymentProgressWindow : Window, IDisposable
    {
        private static readonly StackTemplateDeploymentStage[] WorkflowStages =
        [
            StackTemplateDeploymentStage.Preparing,
            StackTemplateDeploymentStage.Validating,
            StackTemplateDeploymentStage.CreatingNetworks,
            StackTemplateDeploymentStage.CreatingVolumes,
            StackTemplateDeploymentStage.CreatingDiagram,
            StackTemplateDeploymentStage.PullingImages,
            StackTemplateDeploymentStage.CreatingContainers,
            StackTemplateDeploymentStage.ConnectingNetworks,
            StackTemplateDeploymentStage.Synchronizing
        ];

        private readonly StackTemplateDeploymentCancellation _cancellation;
        private readonly Dictionary<StackTemplateDeploymentStage, DeploymentStageRow> _stageRowsByStage;
        private readonly Dictionary<string, StackTemplateCleanupItemResult> _cleanupItems =
            new(StringComparer.Ordinal);
        private readonly HashSet<StackTemplateDeploymentStage> _reportedStages = [];
        private readonly Queue<string> _logLines = new();
        private bool _operationRunning;
        private bool _canClose;
        private bool _runStarted;
        private bool _rollbackStarted;
        private bool _terminalReported;
        private bool _disposed;
        private bool _allowPermanentClose;
        private double _highestOverallPercent;
        private DateTimeOffset? _cleanupStartedAtUtc;
        private DateTimeOffset? _cleanupCompletedAtUtc;
        private string _cleanupTriggerMessage = string.Empty;

        public StackTemplateDeploymentProgressWindow(
            string templateName,
            string projectName,
            CancellationToken lifetimeToken = default)
        {
            _cancellation = new StackTemplateDeploymentCancellation(lifetimeToken);
            StageRows = new ObservableCollection<DeploymentStageRow>(CreateStageRows());
            _stageRowsByStage = StageRows.ToDictionary(row => row.Stage);
            InitializeComponent();
            DataContext = this;
            TitleText.Text = string.IsNullOrWhiteSpace(templateName)
                ? "스택 템플릿 로그"
                : templateName;
            ProjectText.Text = string.IsNullOrWhiteSpace(projectName)
                ? "Docker 리소스와 다이어그램을 순서대로 생성합니다."
                : $"기본 프로젝트 이름: {projectName}";
            Closing += Window_Closing;
            Closed += Window_Closed;
        }

        public ObservableCollection<DeploymentStageRow> StageRows { get; }

        public ObservableCollection<CleanupResultRow> CleanupRows { get; } = [];

        public bool WasCanceledByUser => _cancellation.WasCanceledByUser;
        public bool IsOperationRunning => _operationRunning;

        internal void ShowResolvedProjectName(string projectName) =>
            ProjectText.Text = $"프로젝트: {projectName}";

        /// <summary>
        /// 메인 캔버스를 막지 않는 로그 창에서 작업을 실행합니다. 작업이 끝나도 로그 창은
        /// 사용자가 직접 닫을 때까지 남아 있어 결과를 다시 확인할 수 있습니다.
        /// </summary>
        public async Task<T> RunAsync<T>(
            Func<
                CancellationToken,
                IProgress<StackTemplateDeploymentProgress>,
                IProgress<StackTemplateDeploymentLogEntry>,
                IProgress<StackTemplateCleanupItemResult>,
                Task<T>> operation)
        {
            ArgumentNullException.ThrowIfNull(operation);
            if (_runStarted)
                throw new InvalidOperationException("이 배포 진행 창에서는 작업을 한 번만 실행할 수 있습니다.");

            _runStarted = true;
            _operationRunning = true;
            Exception? operationError = null;
            try
            {
                return await operation(
                    _cancellation.Token,
                    new DispatcherProgress<StackTemplateDeploymentProgress>(Dispatcher, ReportProgress),
                    new DispatcherProgress<StackTemplateDeploymentLogEntry>(Dispatcher, ReportLog),
                    new DispatcherProgress<StackTemplateCleanupItemResult>(Dispatcher, ReportCleanupItem));
            }
            catch (Exception ex)
            {
                operationError = ex;
                throw;
            }
            finally
            {
                if (!_disposed)
                    FinishOperation(operationError);
            }
        }

        public StackTemplateCleanupReport CreateCleanupReportSnapshot()
        {
            return new StackTemplateCleanupReport
            {
                StartedAtUtc = _cleanupStartedAtUtc ?? DateTimeOffset.UtcNow,
                CompletedAtUtc = _cleanupCompletedAtUtc,
                TriggerMessage = _cleanupTriggerMessage,
                Items = _cleanupItems.Values
                    .OrderBy(item => item.CleanupOrder)
                    .Select(CloneCleanupItem)
                    .ToList()
            };
        }

        private void ReportProgress(StackTemplateDeploymentProgress progress)
        {
            if (_disposed) return;

            StatusText.Text = progress.Message;
            DetailText.Text = progress.Detail;
            ResourceText.Text = CreateResourceText(progress);
            UpdateProgressBar(progress);
            UpdateStages(progress);

            if (progress.IsCancellationRequested)
            {
                CancelButton.IsEnabled = false;
                CancelStatusText.Text = "취소 요청을 처리하고 있습니다. 롤백이 끝날 때까지 기다려 주세요.";
            }

            switch (progress.Stage)
            {
                case StackTemplateDeploymentStage.RollingBack:
                    _rollbackStarted = true;
                    _cleanupStartedAtUtc ??= progress.OccurredAtUtc;
                    _cleanupTriggerMessage = progress.Detail;
                    OverallStateText.Text = "롤백 중";
                    DetailTabs.SelectedItem = RollbackTab;
                    break;
                case StackTemplateDeploymentStage.Completed:
                    _terminalReported = true;
                    OverallStateText.Text = "완료";
                    break;
                case StackTemplateDeploymentStage.Canceled:
                    _terminalReported = true;
                    _cleanupCompletedAtUtc = _rollbackStarted ? progress.OccurredAtUtc : null;
                    OverallStateText.Text = "취소됨";
                    break;
                case StackTemplateDeploymentStage.Failed:
                    _terminalReported = true;
                    _cleanupCompletedAtUtc = _rollbackStarted ? progress.OccurredAtUtc : null;
                    OverallStateText.Text = "실패";
                    break;
                default:
                    OverallStateText.Text = "진행 중";
                    break;
            }
        }

        private void ReportLog(StackTemplateDeploymentLogEntry entry)
        {
            if (_disposed) return;

            string level = entry.Level switch
            {
                StackTemplateDeploymentLogLevel.Trace => "TRACE",
                StackTemplateDeploymentLogLevel.Warning => "WARN ",
                StackTemplateDeploymentLogLevel.Error => "ERROR",
                _ => "INFO "
            };
            var line = new StringBuilder()
                .Append('[').Append(entry.TimestampUtc.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture)).Append("] ")
                .Append('[').Append(level).Append("] ")
                .Append('[').Append(GetStageTitle(entry.Stage)).Append("] ")
                .Append(entry.Message);
            if (!string.IsNullOrWhiteSpace(entry.ResourceName))
                line.Append(" · ").Append(entry.ResourceName);
            if (!string.IsNullOrWhiteSpace(entry.Detail))
                line.AppendLine().Append("    ").Append(entry.Detail.Replace(Environment.NewLine, Environment.NewLine + "    "));

            AppendLogLine(line.ToString());
        }

        private void ReportCleanupItem(StackTemplateCleanupItemResult item)
        {
            if (_disposed) return;

            _cleanupStartedAtUtc ??= DateTimeOffset.UtcNow;
            bool existed = _cleanupItems.TryGetValue(
                item.ItemId,
                out StackTemplateCleanupItemResult? previous);
            bool wasFinal = existed && previous!.Outcome != StackTemplateCleanupOutcome.Pending;
            StackTemplateCleanupItemResult snapshot = CloneCleanupItem(item);
            _cleanupItems[item.ItemId] = snapshot;

            var row = new CleanupResultRow(snapshot);
            int existingIndex = CleanupRows
                .Select((candidate, index) => (candidate, index))
                .FirstOrDefault(pair => pair.candidate.ItemId == item.ItemId)
                .index;
            if (CleanupRows.Count > 0 && existingIndex >= 0 && CleanupRows[existingIndex].ItemId == item.ItemId)
                CleanupRows[existingIndex] = row;
            else
                CleanupRows.Add(row);

            SortCleanupRows();
            UpdateCleanupSummary();

            if (!existed && item.RequiresOwnershipVerification)
            {
                AppendLogLine(
                    $"[{DateTimeOffset.Now:HH:mm:ss}] [ROLLBACK] " +
                    $"[소유권 확인 필요] {row.ResourceKindText} {row.Identifier} · {row.Message}");
            }
            else if (!wasFinal && item.Outcome != StackTemplateCleanupOutcome.Pending)
            {
                AppendLogLine(
                    $"[{item.AttemptedAtUtc.ToLocalTime():HH:mm:ss}] [ROLLBACK] " +
                    $"[{row.OutcomeText}] {row.ResourceKindText} {row.Identifier} · {row.Message}");
            }
        }

        private void UpdateProgressBar(StackTemplateDeploymentProgress progress)
        {
            double? overallPercent = progress.OverallPercent;
            if (!overallPercent.HasValue)
            {
                DeploymentProgressBar.IsIndeterminate = true;
                PercentText.Text = "계산 중";
                return;
            }

            DeploymentProgressBar.IsIndeterminate = false;
            if (progress.Stage is not StackTemplateDeploymentStage.RollingBack and
                not StackTemplateDeploymentStage.Canceled and
                not StackTemplateDeploymentStage.Failed)
            {
                _highestOverallPercent = Math.Max(_highestOverallPercent, overallPercent.Value);
            }

            DeploymentProgressBar.Value = _highestOverallPercent;
            PercentText.Text = $"{_highestOverallPercent:0}%";
        }

        private void UpdateStages(StackTemplateDeploymentProgress progress)
        {
            int workflowIndex = Array.IndexOf(WorkflowStages, progress.Stage);
            if (workflowIndex >= 0)
            {
                _reportedStages.Add(progress.Stage);
                for (int index = 0; index < workflowIndex; index++)
                {
                    DeploymentStageRow prior = _stageRowsByStage[WorkflowStages[index]];
                    if (prior.State is StackTemplateDeploymentItemState.Pending or StackTemplateDeploymentItemState.Running)
                    {
                        prior.State = _reportedStages.Contains(prior.Stage)
                            ? StackTemplateDeploymentItemState.Succeeded
                            : StackTemplateDeploymentItemState.Skipped;
                    }
                }

                DeploymentStageRow current = _stageRowsByStage[progress.Stage];
                current.State = StackTemplateDeploymentItemState.Running;
                current.LastMessage = progress.Message;
                return;
            }

            if (progress.Stage == StackTemplateDeploymentStage.RollingBack)
            {
                foreach (DeploymentStageRow row in StageRows.Where(row => row.State == StackTemplateDeploymentItemState.Running))
                {
                    row.State = progress.IsCancellationRequested
                        ? StackTemplateDeploymentItemState.Canceled
                        : StackTemplateDeploymentItemState.Failed;
                }

                DeploymentStageRow rollback = _stageRowsByStage[StackTemplateDeploymentStage.RollingBack];
                rollback.State = StackTemplateDeploymentItemState.Running;
                rollback.LastMessage = progress.Message;
                return;
            }

            if (progress.Stage == StackTemplateDeploymentStage.Completed)
            {
                CompleteWorkflowRows();
                DeploymentStageRow rollback = _stageRowsByStage[StackTemplateDeploymentStage.RollingBack];
                if (rollback.State == StackTemplateDeploymentItemState.Pending)
                    rollback.State = StackTemplateDeploymentItemState.Skipped;
                return;
            }

            if (progress.Stage is StackTemplateDeploymentStage.Canceled or StackTemplateDeploymentStage.Failed)
            {
                StackTemplateDeploymentItemState terminalState = progress.Stage == StackTemplateDeploymentStage.Canceled
                    ? StackTemplateDeploymentItemState.Canceled
                    : StackTemplateDeploymentItemState.Failed;
                foreach (DeploymentStageRow row in StageRows.Where(row => row.State == StackTemplateDeploymentItemState.Running))
                    row.State = terminalState;
                foreach (DeploymentStageRow row in WorkflowStages
                             .Select(stage => _stageRowsByStage[stage])
                             .Where(row => row.State == StackTemplateDeploymentItemState.Pending))
                {
                    row.State = StackTemplateDeploymentItemState.Skipped;
                }

                DeploymentStageRow rollback = _stageRowsByStage[StackTemplateDeploymentStage.RollingBack];
                if (_rollbackStarted)
                {
                    rollback.State = _cleanupItems.Values.Any(item => item.RequiresUserAction)
                        ? StackTemplateDeploymentItemState.Failed
                        : StackTemplateDeploymentItemState.Succeeded;
                    rollback.LastMessage = progress.Detail;
                }
                else if (rollback.State == StackTemplateDeploymentItemState.Pending)
                {
                    rollback.State = StackTemplateDeploymentItemState.Skipped;
                }
            }
        }

        private void CompleteWorkflowRows()
        {
            foreach (StackTemplateDeploymentStage stage in WorkflowStages)
            {
                DeploymentStageRow row = _stageRowsByStage[stage];
                row.State = _reportedStages.Contains(stage)
                    ? StackTemplateDeploymentItemState.Succeeded
                    : StackTemplateDeploymentItemState.Skipped;
            }
        }

        private void UpdateCleanupSummary()
        {
            int total = _cleanupItems.Count;
            int verificationRequired = _cleanupItems.Values.Count(item => item.RequiresOwnershipVerification);
            int pending = _cleanupItems.Values.Count(item =>
                item.Outcome == StackTemplateCleanupOutcome.Pending &&
                !item.RequiresOwnershipVerification);
            int removed = _cleanupItems.Values.Count(item => item.Outcome == StackTemplateCleanupOutcome.Removed);
            int absent = _cleanupItems.Values.Count(item => item.Outcome == StackTemplateCleanupOutcome.AlreadyAbsent);
            int blocked = _cleanupItems.Values.Count(item => item.Outcome == StackTemplateCleanupOutcome.Blocked);
            int failed = _cleanupItems.Values.Count(item => item.Outcome == StackTemplateCleanupOutcome.Failed);
            CleanupSummaryText.Text = total == 0
                ? "정리할 Docker 리소스가 없습니다."
                : $"전체 {total}개 · 삭제 {removed}개 · 이미 없음 {absent}개 · " +
                  $"차단 {blocked}개 · 실패 {failed}개 · 확인 필요 {verificationRequired}개 · " +
                  $"정리 대기 {pending}개";
        }

        private void SortCleanupRows()
        {
            CleanupResultRow[] sorted = CleanupRows.OrderBy(row => row.CleanupOrder).ToArray();
            for (int targetIndex = 0; targetIndex < sorted.Length; targetIndex++)
            {
                int currentIndex = CleanupRows.IndexOf(sorted[targetIndex]);
                if (currentIndex != targetIndex)
                    CleanupRows.Move(currentIndex, targetIndex);
            }
        }

        private void AppendLogLine(string line)
        {
            _logLines.Enqueue(line);
            bool trimmed = false;
            while (_logLines.Count > StackTemplateDeploymentLogPolicy.DefaultMaxEntries)
            {
                _logLines.Dequeue();
                trimmed = true;
            }

            if (trimmed)
                DeploymentLogBox.Text = string.Join(Environment.NewLine, _logLines) + Environment.NewLine;
            else
                DeploymentLogBox.AppendText(line + Environment.NewLine);
            DeploymentLogBox.ScrollToEnd();
        }

        private void FinishOperation(Exception? error)
        {
            if (!_terminalReported)
            {
                if (error is OperationCanceledException)
                {
                    OverallStateText.Text = "취소됨";
                    StatusText.Text = "배포가 취소되었습니다.";
                }
                else if (error != null)
                {
                    OverallStateText.Text = "실패";
                    StatusText.Text = "배포에 실패했습니다.";
                    DetailText.Text = error.GetBaseException().Message;
                }
                else
                {
                    OverallStateText.Text = "완료";
                    StatusText.Text = "배포가 완료되었습니다.";
                }
            }

            _operationRunning = false;
            _canClose = true;
            CancelButton.Visibility = Visibility.Collapsed;
            CloseButton.Visibility = Visibility.Visible;
            CloseButton.IsEnabled = true;
            CancelStatusText.Text = error == null
                ? "작업이 끝났습니다. 결과를 확인한 뒤 닫을 수 있습니다."
                : "작업이 끝났습니다. 상세 로그와 롤백 결과를 확인하세요.";
        }

        private void CancelButton_Click(object sender, RoutedEventArgs e) => RequestCancellation();

        private void CloseButton_Click(object sender, RoutedEventArgs e) => Hide();

        private void CopyLogButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                Clipboard.SetText(string.Join(Environment.NewLine, _logLines));
                CancelStatusText.Text = "상세 로그를 클립보드에 복사했습니다.";
            }
            catch (Exception ex)
            {
                CancelStatusText.Text = $"로그를 복사하지 못했습니다: {ex.GetBaseException().Message}";
            }
        }

        private void Window_Closing(object? sender, CancelEventArgs e)
        {
            if (_allowPermanentClose) return;

            if (_canClose || !_operationRunning)
            {
                e.Cancel = true;
                Hide();
                return;
            }

            e.Cancel = true;
            RequestCancellation();
        }

        public void ClosePermanently()
        {
            if (_disposed) return;
            _allowPermanentClose = true;
            Close();
        }

        private void RequestCancellation()
        {
            if (!_cancellation.RequestCancellation()) return;

            CancelButton.IsEnabled = false;
            CancelStatusText.Text = "취소 요청을 전송했습니다. 생성된 리소스를 정리한 뒤 종료합니다.";
            OverallStateText.Text = "취소 중";
        }

        private void Window_Closed(object? sender, EventArgs e) => Dispose();

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            Closing -= Window_Closing;
            Closed -= Window_Closed;
            _cancellation.Dispose();
            GC.SuppressFinalize(this);
        }

        private static IEnumerable<DeploymentStageRow> CreateStageRows()
        {
            foreach (StackTemplateDeploymentStage stage in WorkflowStages)
                yield return new DeploymentStageRow(stage, GetStageTitle(stage));
            yield return new DeploymentStageRow(StackTemplateDeploymentStage.RollingBack, "안전한 롤백");
        }

        private static string CreateResourceText(StackTemplateDeploymentProgress progress)
        {
            string resource = string.IsNullOrWhiteSpace(progress.ResourceName)
                ? string.Empty
                : $"현재 리소스: {progress.ResourceName}";
            string units = progress.TotalUnits > 0
                ? $"완료 {progress.NormalizedCompletedUnits}/{progress.TotalUnits}"
                : string.Empty;
            return string.Join(" · ", new[] { resource, units }.Where(value => !string.IsNullOrWhiteSpace(value)));
        }

        private static string GetStageTitle(StackTemplateDeploymentStage stage) =>
            stage switch
            {
                StackTemplateDeploymentStage.Preparing => "배포 준비",
                StackTemplateDeploymentStage.Validating => "설정 검증",
                StackTemplateDeploymentStage.CreatingNetworks => "네트워크 생성",
                StackTemplateDeploymentStage.CreatingVolumes => "볼륨 생성",
                StackTemplateDeploymentStage.CreatingDiagram => "다이어그램 구성",
                StackTemplateDeploymentStage.PullingImages => "이미지 다운로드",
                StackTemplateDeploymentStage.CreatingContainers => "컨테이너 실행",
                StackTemplateDeploymentStage.ConnectingNetworks => "네트워크 연결",
                StackTemplateDeploymentStage.Synchronizing => "상태 동기화",
                StackTemplateDeploymentStage.RollingBack => "안전한 롤백",
                StackTemplateDeploymentStage.Completed => "완료",
                StackTemplateDeploymentStage.Canceled => "취소",
                StackTemplateDeploymentStage.Failed => "실패",
                _ => stage.ToString()
            };

        private static StackTemplateCleanupItemResult CloneCleanupItem(StackTemplateCleanupItemResult item) =>
            new()
            {
                ItemId = item.ItemId,
                ResourceKind = item.ResourceKind,
                ResourceId = item.ResourceId,
                ResourceName = item.ResourceName,
                OwnershipResourceKey = item.OwnershipResourceKey,
                CleanupOrder = item.CleanupOrder,
                Outcome = item.Outcome,
                Message = item.Message,
                AttemptedAtUtc = item.AttemptedAtUtc,
                AttemptAutomatically = item.AttemptAutomatically
            };

        public sealed class DeploymentStageRow : INotifyPropertyChanged
        {
            private StackTemplateDeploymentItemState _state;
            private string _lastMessage = string.Empty;

            internal DeploymentStageRow(StackTemplateDeploymentStage stage, string title)
            {
                Stage = stage;
                Title = title;
            }

            public StackTemplateDeploymentStage Stage { get; }
            public string Title { get; }

            public StackTemplateDeploymentItemState State
            {
                get => _state;
                set
                {
                    if (_state == value) return;
                    _state = value;
                    OnPropertyChanged(nameof(State));
                    OnPropertyChanged(nameof(StateGlyph));
                    OnPropertyChanged(nameof(StateText));
                }
            }

            public string LastMessage
            {
                get => _lastMessage;
                set
                {
                    if (_lastMessage == value) return;
                    _lastMessage = value;
                    OnPropertyChanged(nameof(LastMessage));
                }
            }

            public string StateGlyph => State switch
            {
                StackTemplateDeploymentItemState.Running => "●",
                StackTemplateDeploymentItemState.Succeeded => "✓",
                StackTemplateDeploymentItemState.Skipped => "–",
                StackTemplateDeploymentItemState.Failed => "!",
                StackTemplateDeploymentItemState.Canceled => "■",
                _ => "○"
            };

            public string StateText => State switch
            {
                StackTemplateDeploymentItemState.Running => "진행 중",
                StackTemplateDeploymentItemState.Succeeded => "완료",
                StackTemplateDeploymentItemState.Skipped => "건너뜀",
                StackTemplateDeploymentItemState.Failed => "실패",
                StackTemplateDeploymentItemState.Canceled => "취소됨",
                _ => "대기"
            };

            public event PropertyChangedEventHandler? PropertyChanged;

            private void OnPropertyChanged(string propertyName) =>
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        }

        public sealed class CleanupResultRow
        {
            internal CleanupResultRow(StackTemplateCleanupItemResult item)
            {
                ItemId = item.ItemId;
                CleanupOrder = item.CleanupOrder;
                Identifier = string.IsNullOrWhiteSpace(item.ResourceName)
                    ? item.ResourceId
                    : item.ResourceName;
                Message = item.Message;
                ResourceKindText = item.ResourceKind switch
                {
                    StackTemplateDeploymentResourceKind.Container => "컨테이너",
                    StackTemplateDeploymentResourceKind.Volume => "볼륨",
                    StackTemplateDeploymentResourceKind.Network => "네트워크",
                    _ => "리소스"
                };
                OutcomeText = item.Outcome switch
                {
                    StackTemplateCleanupOutcome.Removed => "삭제됨",
                    StackTemplateCleanupOutcome.AlreadyAbsent => "이미 없음",
                    StackTemplateCleanupOutcome.Blocked => "차단됨",
                    StackTemplateCleanupOutcome.Failed => "실패",
                    _ when item.RequiresOwnershipVerification => "소유권 확인 필요",
                    _ => "대기"
                };
            }

            public string ItemId { get; }
            public int CleanupOrder { get; }
            public string ResourceKindText { get; }
            public string Identifier { get; }
            public string OutcomeText { get; }
            public string Message { get; }
        }

        private sealed class DispatcherProgress<T> : IProgress<T>
        {
            private readonly Dispatcher _dispatcher;
            private readonly Action<T> _handler;

            public DispatcherProgress(Dispatcher dispatcher, Action<T> handler)
            {
                _dispatcher = dispatcher;
                _handler = handler;
            }

            public void Report(T value)
            {
                if (_dispatcher.HasShutdownStarted || _dispatcher.HasShutdownFinished) return;
                if (_dispatcher.CheckAccess())
                {
                    _handler(value);
                    return;
                }

                try
                {
                    _ = _dispatcher.BeginInvoke(
                        DispatcherPriority.Background,
                        new Action(() => _handler(value)));
                }
                catch (InvalidOperationException)
                {
                    // 창의 Dispatcher가 종료 중이면 더 이상 UI에 보고하지 않습니다.
                }
            }
        }
    }
}
