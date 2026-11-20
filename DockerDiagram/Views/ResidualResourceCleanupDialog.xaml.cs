using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Text;
using System.Windows;
using DockerDiagram.Contracts;
using DockerDiagram.Models;
using DockerDiagram.ViewModels;

namespace DockerDiagram.Views
{
    public partial class ResidualResourceCleanupDialog : Window
    {
        private readonly IDialogService _dialogService;
        private readonly ResidualCleanupOperation _operation;
        private readonly ConnectionProfile _connectionProfile;
        private readonly IDockerService _dockerService;
        private readonly IResidualResourceCleanupService _cleanupService;
        private CancellationTokenSource? _retryCancellation;
        private bool _isRetrying;

        public ResidualResourceCleanupDialog(
            IDialogService dialogService,
            ResidualCleanupOperation operation,
            ConnectionProfile connectionProfile,
            IDockerService dockerService,
            IResidualResourceCleanupService cleanupService)
        {
            _dialogService = dialogService ?? throw new ArgumentNullException(nameof(dialogService));
            _operation = operation ?? throw new ArgumentNullException(nameof(operation));
            _connectionProfile = connectionProfile ?? throw new ArgumentNullException(nameof(connectionProfile));
            _dockerService = dockerService ?? throw new ArgumentNullException(nameof(dockerService));
            _cleanupService = cleanupService ?? throw new ArgumentNullException(nameof(cleanupService));
            InitializeComponent();
            DataContext = this;
            DescriptionText.Text = operation.Description;
            ConnectionText.Text = $"연결: {operation.ConnectionName} · 시트: {operation.SheetTitle}";
            InitialFailureText.Text = string.IsNullOrWhiteSpace(operation.InitialFailureMessage)
                ? "자동 롤백 과정에서 일부 후속 작업을 완료하지 못했습니다."
                : operation.InitialFailureMessage;
            RefreshRows();
        }

        public ObservableCollection<ResidualCleanupTargetRowViewModel> Rows { get; } = [];

        private async void RetrySelectedButton_Click(object sender, RoutedEventArgs e)
        {
            string[] selectedIds = Rows
                .Where(row => row.IsSelected && row.CanSelect)
                .Select(row => row.TargetId)
                .ToArray();
            if (selectedIds.Length == 0)
            {
                SummaryText.Text = "다시 시도할 항목을 하나 이상 선택하세요.";
                return;
            }

            await RetryAsync(selectedIds);
        }

        private async void RetryAllButton_Click(object sender, RoutedEventArgs e)
        {
            string[] retryableIds = Rows
                .Where(row => row.CanSelect)
                .Select(row => row.TargetId)
                .ToArray();
            if (retryableIds.Length == 0)
            {
                SummaryText.Text = "다시 시도할 항목이 없습니다.";
                return;
            }

            await RetryAsync(retryableIds);
        }

        private async Task RetryAsync(string[] targetIds)
        {
            if (_isRetrying) return;

            _isRetrying = true;
            var retryCancellation = new CancellationTokenSource();
            _retryCancellation = retryCancellation;
            SetRetryState(true);
            CleanupProgressBar.Maximum = Math.Max(1, targetIds.Length);
            CleanupProgressBar.Value = 0;
            CleanupProgressBar.Visibility = Visibility.Visible;
            SummaryText.Text = "선택한 잔여 작업을 확인하는 중입니다.";

            var progress = new Progress<ResidualCleanupProgress>(update =>
            {
                CleanupProgressBar.Value = update.CompletedCount;
                SummaryText.Text = update.Message;
            });

            try
            {
                ResidualCleanupAttemptResult result = await _cleanupService.RetryAsync(
                    _operation.OperationId,
                    targetIds,
                    _connectionProfile,
                    _dockerService,
                    progress,
                    retryCancellation.Token);
                SummaryText.Text = CreateResultSummary(result);
            }
            catch (OperationCanceledException)
            {
                SummaryText.Text = "재시도를 취소했습니다. 완료되지 않은 항목은 대기 상태로 남습니다.";
            }
            catch (Exception ex)
            {
                SummaryText.Text = "잔여 작업 재시도에 실패했습니다.";
                _dialogService.ShowError(ex.GetBaseException().Message, "잔여 리소스 정리");
            }
            finally
            {
                retryCancellation.Dispose();
                _retryCancellation = null;
                _isRetrying = false;
                RefreshRows();
                SetRetryState(false);
            }
        }

        private void RefreshRows()
        {
            HashSet<string> selectedIds = Rows
                .Where(row => row.IsSelected)
                .Select(row => row.TargetId)
                .ToHashSet(StringComparer.Ordinal);
            Rows.Clear();
            foreach (ResidualCleanupTarget target in _operation.Targets.OrderBy(target => target.CleanupOrder))
            {
                var row = new ResidualCleanupTargetRowViewModel(target)
                {
                    IsSelected = target.CanRetry &&
                                 (selectedIds.Count == 0 || selectedIds.Contains(target.TargetId))
                };
                Rows.Add(row);
            }

            int resolved = _operation.Targets.Count(target => target.IsResolved);
            int blocked = _operation.Targets.Count(target => target.State == ResidualCleanupState.Blocked);
            int failed = _operation.Targets.Count(target => target.State == ResidualCleanupState.Failed);
            int verificationRequired = _operation.Targets.Count(target =>
                target.RequiresOwnershipVerification &&
                target.State == ResidualCleanupState.Pending);
            SummaryText.Text = _operation.IsResolved
                ? $"모든 잔여 작업을 처리했습니다. 완료 {_operation.Targets.Count}개"
                : $"전체 {_operation.Targets.Count}개 · 완료 {resolved}개 · 차단 {blocked}개 · " +
                  $"실패 {failed}개 · 소유권 확인 {verificationRequired}개 · 남음 {_operation.UnresolvedCount}개";
            CloseButton.Content = _operation.IsResolved ? "닫기" : "나중에 정리";
            RetrySelectedButton.IsEnabled = !_isRetrying && Rows.Any(row => row.CanSelect);
            RetryAllButton.IsEnabled = !_isRetrying && Rows.Any(row => row.CanSelect);
        }

        private void SetRetryState(bool retrying)
        {
            TargetGrid.IsEnabled = !retrying;
            RetrySelectedButton.IsEnabled = !retrying && Rows.Any(row => row.CanSelect);
            RetryAllButton.IsEnabled = !retrying && Rows.Any(row => row.CanSelect);
            CancelRetryButton.Visibility = retrying ? Visibility.Visible : Visibility.Collapsed;
            CloseButton.IsEnabled = !retrying;
        }

        private void CancelRetryButton_Click(object sender, RoutedEventArgs e) =>
            _retryCancellation?.Cancel();

        private void CopyDetailsButton_Click(object sender, RoutedEventArgs e)
        {
            var text = new StringBuilder()
                .AppendLine(_operation.Description)
                .AppendLine(FormattableString.Invariant($"Operation: {_operation.OperationId}"))
                .AppendLine(FormattableString.Invariant(
                    $"Connection: {_operation.ConnectionName} ({_operation.ConnectionProfileId})"))
                .AppendLine(FormattableString.Invariant(
                    $"Created: {_operation.CreatedAtUtc.ToString("O", CultureInfo.InvariantCulture)}"))
                .AppendLine();
            foreach (ResidualCleanupTarget target in _operation.Targets.OrderBy(target => target.CleanupOrder))
            {
                text.AppendLine(FormattableString.Invariant(
                    $"[{target.State}] {target.Action} {target.ResourceKind} {target.DisplayIdentifier} (attempts: {target.AttemptCount}, ownership-verification: {target.RequiresOwnershipVerification})"));
                if (!string.IsNullOrWhiteSpace(target.LastError))
                    text.AppendLine(FormattableString.Invariant($"  {target.LastError}"));
            }

            _dialogService.SetClipboardText(text.ToString().TrimEnd());
            SummaryText.Text = "세부 정보를 클립보드에 복사했습니다.";
        }

        private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

        private void Window_Closing(object? sender, CancelEventArgs e)
        {
            if (!_isRetrying) return;

            e.Cancel = true;
            _retryCancellation?.Cancel();
            SummaryText.Text = "실행 중인 재시도를 취소하는 중입니다.";
        }

        protected override void OnClosed(EventArgs e)
        {
            if (_operation.IsResolved)
                _cleanupService.RemoveResolvedOperation(_operation.OperationId);
            base.OnClosed(e);
        }

        private static string CreateResultSummary(ResidualCleanupAttemptResult result) =>
            $"시도 {result.AttemptedCount}개 · 완료 {result.RemovedCount}개 · 이미 없음 {result.AlreadyAbsentCount}개 · " +
            $"차단 {result.BlockedCount}개 · 실패 {result.FailedCount}개";
    }
}
