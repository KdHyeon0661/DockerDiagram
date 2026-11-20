using DockerDiagram.Contracts;
using DockerDiagram.Models;
using DockerDiagram.ViewModels;

namespace DockerDiagram
{
    public partial class MainWindow
    {
        private async Task ShowSwarmDataResourceDialogAsync(
            MainViewModel viewModel,
            RuntimeResourceKind resourceKind,
            double x,
            double y)
        {
            if (viewModel.ActiveSheet?.RuntimeKind != RuntimeKind.DockerSwarm)
            {
                _dialogService.ShowError("Secret/Config는 Docker Swarm 시트에서만 설계할 수 있습니다.", "Docker Swarm");
                return;
            }

            if (viewModel.ActiveSheet.IsRuntimeUnavailable ||
                viewModel.ActiveSheet.DockerService is not ISwarmDataResourceMutationService)
            {
                await viewModel.CreateSwarmDraftNodeAsync(resourceKind, x, y);
                _dialogService.ShowInfo(
                    "오프라인에서는 Secret/Config 원문을 저장하지 않습니다. 자리 표시자를 추가했으며, " +
                    "온라인 전환 후 실제 리소스를 생성하거나 기존 리소스로 연결할 수 있습니다.",
                    "Swarm Data Resource Draft");
                return;
            }

            SwarmDataResourceKind kind = resourceKind == RuntimeResourceKind.SwarmSecret
                ? SwarmDataResourceKind.Secret
                : SwarmDataResourceKind.Config;
            var dialog = new Views.SwarmDataResourceDialog(kind) { Owner = this };
            if (dialog.ShowDialog() == true && dialog.CreateOptions != null)
                await viewModel.CreateSwarmDataResourceNodeAsync(dialog.CreateOptions, x, y);
        }
    }
}
