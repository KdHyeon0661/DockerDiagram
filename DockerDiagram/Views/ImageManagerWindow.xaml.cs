using System.Windows;

namespace DockerDiagram.Views
{
    /// <summary>
    /// 로컬 도커 엔진에 다운로드된 이미지(Image) 목록을 조회하고 관리(검색, 삭제)할 수 있는 전용 UI 팝업 창(View) 클래스입니다.
    /// 데이터 바인딩을 통해 리소스 탐색 뷰모델과 연결되며, 이미지 빌드는 메인 창에서 주입한 비동기 흐름에 위임합니다.
    /// </summary>
    public partial class ImageManagerWindow : Window
    {
        private bool _isBuildFlowActive;
        private bool _buildsAllowed = true;

        public Func<Task>? BasicBuildRequestedAsync { get; set; }
        public Func<Task>? AdvancedBuildRequestedAsync { get; set; }

        /// <summary>
        /// 도커 이미지 관리 창을 초기화하고 XAML에 정의된 UI 구성요소들을 로드합니다.
        /// </summary>
        public ImageManagerWindow()
        {
            InitializeComponent();
        }

        public void SetBuildAvailability(bool isAvailable, string? unavailableReason = null)
        {
            _buildsAllowed = isAvailable;
            BasicBuildButton.IsEnabled = isAvailable;
            AdvancedBuildButton.IsEnabled = isAvailable;
            if (!isAvailable)
            {
                BasicBuildButton.ToolTip = unavailableReason;
                AdvancedBuildButton.ToolTip = unavailableReason;
            }
        }

        private async void BasicBuildButton_Click(object sender, RoutedEventArgs e) =>
            await RunBuildFlowAsync(BasicBuildRequestedAsync);

        private async void AdvancedBuildButton_Click(object sender, RoutedEventArgs e) =>
            await RunBuildFlowAsync(AdvancedBuildRequestedAsync);

        private async Task RunBuildFlowAsync(Func<Task>? buildFlow)
        {
            if (_isBuildFlowActive || !_buildsAllowed || buildFlow == null) return;

            _isBuildFlowActive = true;
            BasicBuildButton.IsEnabled = false;
            AdvancedBuildButton.IsEnabled = false;
            try
            {
                await buildFlow();
            }
            finally
            {
                _isBuildFlowActive = false;
                BasicBuildButton.IsEnabled = _buildsAllowed;
                AdvancedBuildButton.IsEnabled = _buildsAllowed;
            }
        }
    }
}
