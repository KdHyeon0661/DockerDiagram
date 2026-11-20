using System.ComponentModel;
using System.Windows;

namespace DockerDiagram.Views
{
    public enum DockerUnavailableChoice
    {
        Exit,
        Offline,
        Retry
    }

    public partial class DockerUnavailableWindow : Window
    {
        private bool _choiceMade;

        public DockerUnavailableChoice Choice { get; private set; } = DockerUnavailableChoice.Exit;

        public DockerUnavailableWindow(bool dockerProcessRunning, string unavailableReason)
        {
            InitializeComponent();
            HeadingText.Text = dockerProcessRunning
                ? "Docker Engine이 응답하지 않습니다"
                : "Docker Desktop이 꺼져 있습니다";
            ReasonText.Text = unavailableReason;
            DescriptionText.Text = dockerProcessRunning
                ? "Docker Desktop이 실행 중이지만 엔진이 아직 준비되지 않았습니다. 다시 연결하거나 비동기화 모드로 전환할 수 있습니다."
                : "Docker Desktop을 실행한 뒤 다시 연결하거나, 현재 시트를 비동기화 모드로 전환할 수 있습니다.";
        }

        private void Exit_Click(object sender, RoutedEventArgs e) =>
            Complete(DockerUnavailableChoice.Exit);

        private void Offline_Click(object sender, RoutedEventArgs e) =>
            Complete(DockerUnavailableChoice.Offline);

        private void Retry_Click(object sender, RoutedEventArgs e) =>
            Complete(DockerUnavailableChoice.Retry);

        private void Complete(DockerUnavailableChoice choice)
        {
            _choiceMade = true;
            Choice = choice;
            DialogResult = true;
        }

        protected override void OnClosing(CancelEventArgs e)
        {
            if (!_choiceMade)
                Choice = DockerUnavailableChoice.Exit;
            base.OnClosing(e);
        }
    }
}
