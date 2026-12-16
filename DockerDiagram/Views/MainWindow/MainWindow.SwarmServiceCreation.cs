using DockerDiagram.Models;
using DockerDiagram.ViewModels;

namespace DockerDiagram
{
    public partial class MainWindow
    {
        private async Task ShowSwarmServiceDialogAndCreateAsync(
            MainViewModel viewModel,
            double x,
            double y)
        {
            if (viewModel.ActiveSheet?.RuntimeKind != RuntimeKind.DockerSwarm)
            {
                _dialogService.ShowError("Swarm 서비스는 Docker Swarm 시트에서만 생성할 수 있습니다.", "Create Swarm Service");
                return;
            }
            if (viewModel.ActiveSheet.IsDiagramInteractionLocked)
                return;

            IReadOnlyList<SwarmDataResourceSnapshot> secrets =
                viewModel.Explorer.GetSwarmDataResources(SwarmDataResourceKind.Secret);
            IReadOnlyList<SwarmDataResourceSnapshot> configs =
                viewModel.Explorer.GetSwarmDataResources(SwarmDataResourceKind.Config);

            var keepLocal = viewModel.ActiveSheet.CaptureDockerDesignEdit();
            var dialog = new Views.SwarmServiceCreateDialog(secrets, configs)
            {
                Owner = this
            };
            if (dialog.ShowDialog() == true && dialog.CreateOptions != null)
                await viewModel.CreateSwarmServiceNodeAsync(dialog.CreateOptions, x, y, stageOnly: keepLocal());
        }
    }
}
