using System.IO;
using System.Windows;
using System.Windows.Controls;
using DockerDiagram.Contracts;
using DockerDiagram.Models;
using DockerDiagram.ViewModels;
using Microsoft.Win32;

namespace DockerDiagram.Views
{
    public partial class AdvancedImageBuildDialog : Window
    {
        private readonly IDialogService _dialogService;

        public AdvancedImageBuildDialog(
            IDialogService dialogService,
            IEnumerable<BuildxBuilderInfo>? builders = null,
            BuildxHostCapabilities? hostCapabilities = null)
        {
            _dialogService = dialogService ?? throw new ArgumentNullException(nameof(dialogService));
            Settings = new AdvancedImageBuildSettingsViewModel(builders, hostCapabilities);
            InitializeComponent();
            DataContext = Settings;
        }

        public AdvancedImageBuildSettingsViewModel Settings { get; }
        public ImageBuildRequest? BuildRequest { get; private set; }

        private void BrowseContextButton_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new OpenFolderDialog
            {
                Title = "Buildx 빌드 컨텍스트 선택",
                Multiselect = false
            };
            if (dialog.ShowDialog(this) == true)
                Settings.BuildContextPath = dialog.FolderName;
        }

        private void BrowseDockerfileButton_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new OpenFileDialog
            {
                Title = "Buildx에서 사용할 Dockerfile 선택",
                Filter = "Dockerfile|Dockerfile;*.dockerfile|All files (*.*)|*.*"
            };
            if (dialog.ShowDialog(this) != true) return;

            Settings.DockerfilePath = dialog.FileName;
            if (string.IsNullOrWhiteSpace(Settings.BuildContextPath))
                Settings.BuildContextPath = Path.GetDirectoryName(dialog.FileName) ?? string.Empty;
        }

        private void PlatformPresetButton_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button { Tag: string platform })
                Settings.AddPlatformPreset(platform);
        }

        private void BrowseOutputButton_Click(object sender, RoutedEventArgs e)
        {
            if (Settings.SelectedOutput.Type == ImageBuildOutputType.LocalDirectory)
            {
                var folderDialog = new OpenFolderDialog
                {
                    Title = "Buildx 출력 폴더 선택",
                    Multiselect = false
                };
                if (folderDialog.ShowDialog(this) == true)
                    Settings.OutputLocation = folderDialog.FolderName;
                return;
            }

            var fileDialog = new SaveFileDialog
            {
                Title = "Buildx archive 저장 위치",
                Filter = "Tar archive (*.tar)|*.tar|All files (*.*)|*.*",
                AddExtension = true,
                DefaultExt = ".tar"
            };
            if (fileDialog.ShowDialog(this) == true)
                Settings.OutputLocation = fileDialog.FileName;
        }

        private void ApplyButton_Click(object sender, RoutedEventArgs e)
        {
            if (!Settings.TryCreateRequest(out ImageBuildRequest? request, out string error))
            {
                _dialogService.ShowInfo(error, "고급 빌드 설정 확인");
                return;
            }

            if (!string.IsNullOrWhiteSpace(Settings.PreflightWarning) &&
                !_dialogService.ShowConfirm(
                    $"Buildx 사전 점검에서 다음 주의사항을 확인했습니다.\n\n{Settings.PreflightWarning}\n\n계속 빌드할까요?",
                    "Buildx 사전 점검"))
            {
                return;
            }

            BuildRequest = request;
            DialogResult = true;
        }

        private void CancelButton_Click(object sender, RoutedEventArgs e) => DialogResult = false;
    }
}
