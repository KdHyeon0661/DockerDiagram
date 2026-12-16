using System.Windows;
using DockerDiagram.Models;
using DockerDiagram.Views;

namespace DockerDiagram;

public partial class MainWindow
{
    private async void KubernetesDesign_Click(object sender, RoutedEventArgs e)
    {
        OptionPopup.IsOpen = false;
        if (ViewModel.ActiveSheet is not { RuntimeKind: RuntimeKind.Kubernetes } sheet ||
            ViewModel.SheetManager.ActiveWorkspace is not { } workspace)
            return;

        var dialog = new KubernetesDesignWindow(ViewModel, workspace, sheet, _dialogService, _lifetime.Token)
        { Owner = this };
        dialog.ShowDialog();
        if (dialog.RefreshRequested && !_lifetime.Token.IsCancellationRequested)
            await ViewModel.RefreshRuntimeResourcesAsync();
    }
}
