using System.ComponentModel;
using System.Globalization;
using System.Windows;
using DockerDiagram.Infrastructure;

namespace DockerDiagram.Views
{
    public partial class DockerStartupProgressWindow : Window
    {
        private bool _allowClose;
        private bool _cancellationRequested;

        public event EventHandler? CancellationRequested;

        public DockerStartupProgressWindow()
        {
            InitializeComponent();
        }

        public void UpdateProgress(DockerStartupProgress progress)
        {
            PhaseText.Text = progress.Phase switch
            {
                DockerStartupPhase.Checking => "Docker 상태 확인 중",
                DockerStartupPhase.Launching => "Docker Desktop 실행 중",
                DockerStartupPhase.ProcessRunning => "Docker Desktop 프로세스 확인 중",
                DockerStartupPhase.WaitingForEngine => "Docker Engine 준비 중",
                DockerStartupPhase.Ready => "Docker 연결 완료",
                _ => "Docker 상태 확인 중"
            };
            DetailText.Text = progress.Message;
            ElapsedText.Text = $"경과 시간 {FormatElapsed(progress.Elapsed)}";
        }

        public void ShowStoppingState()
        {
            CancelButton.IsEnabled = false;
            PhaseText.Text = "연결 대기 중지 중";
            DetailText.Text = "현재 상태 확인이 끝나면 오프라인 상태로 돌아갑니다.";
        }

        public void CloseAfterOperation()
        {
            _allowClose = true;
            Close();
        }

        private void Cancel_Click(object sender, RoutedEventArgs e) => RequestCancellation();

        private void RequestCancellation()
        {
            if (_cancellationRequested)
                return;
            _cancellationRequested = true;
            ShowStoppingState();
            CancellationRequested?.Invoke(this, EventArgs.Empty);
        }

        protected override void OnClosing(CancelEventArgs e)
        {
            if (!_allowClose)
            {
                e.Cancel = true;
                RequestCancellation();
            }
            base.OnClosing(e);
        }

        private static string FormatElapsed(TimeSpan elapsed) =>
            elapsed.TotalHours >= 1
                ? elapsed.ToString(@"h\:mm\:ss", CultureInfo.InvariantCulture)
                : elapsed.ToString(@"m\:ss", CultureInfo.InvariantCulture);
    }
}
