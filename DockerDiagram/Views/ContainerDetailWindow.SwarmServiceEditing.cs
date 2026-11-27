using System.Windows.Controls;
using System.Windows.Input;
using System.Windows;
using DockerDiagram.ApplicationServices;
using DockerDiagram.Contracts;
using DockerDiagram.Models;
using DockerDiagram.ViewModels;

namespace DockerDiagram
{
    public partial class ContainerDetailWindow
    {
        private async void EditSwarmService_Click(object sender, RoutedEventArgs e)
        {
            if (DataContext is not NodeViewModel node || !node.CanEditSwarmService) return;
            if (sender is Button actionButton) actionButton.IsEnabled = false;

            try
            {
                Mouse.OverrideCursor = Cursors.Wait;
                SwarmServiceEditSnapshot snapshot = await node.LoadSwarmServiceEditSnapshotAsync();
                Mouse.OverrideCursor = null;

                var dialog = new Views.SwarmServiceCreateDialog(snapshot.Spec) { Owner = this };
                if (dialog.ShowDialog() == true && dialog.CreateOptions != null)
                    await node.ApplySwarmServiceEditAsync(snapshot, dialog.CreateOptions);
            }
            catch (Exception ex)
            {
                _dialogService.ShowError(
                    $"Swarm service 편집 정보를 불러오지 못했습니다:\n{ex.GetBaseException().Message}",
                    "Edit Swarm Service");
            }
            finally
            {
                Mouse.OverrideCursor = null;
                if (sender is Button completedButton) completedButton.IsEnabled = node.CanEditSwarmService;
            }
        }

        private async void ApplySwarmDiagram_Click(object sender, RoutedEventArgs e)
        {
            if (DataContext is not NodeViewModel node || !node.CanEditSwarmService) return;
            if (sender is Button button) button.IsEnabled = false;

            Cursor? previousCursor = Mouse.OverrideCursor;
            Mouse.OverrideCursor = Cursors.Wait;
            try
            {
                await node.ApplySwarmDiagramTopologyWithReferencesAsync();
            }
            finally
            {
                Mouse.OverrideCursor = previousCursor;
                if (sender is Button completedButton) completedButton.IsEnabled = node.CanEditSwarmService;
            }
        }

        private async void EditSwarmPlacement_Click(object sender, RoutedEventArgs e)
        {
            if (DataContext is not NodeViewModel node ||
                !node.CanEditSwarmService)
            {
                return;
            }

            if (sender is Button button) button.IsEnabled = false;
            try
            {
                Mouse.OverrideCursor = Cursors.Wait;
                if (node.UsesStagedSwarmDesign)
                {
                    SwarmServiceEditSnapshot serviceSnapshot = await node.LoadSwarmServiceEditSnapshotAsync();
                    SwarmServiceCreateOptions? storedDesign = SwarmServiceDesignSerializer.Deserialize(
                        node.SwarmServiceDesignJson);
                    IReadOnlyList<string> currentConstraints = storedDesign?.PlacementConstraints ?? Array.Empty<string>();
                    if (storedDesign == null &&
                        !string.IsNullOrWhiteSpace(node.ContainerId) &&
                        node.ParentSheet?.DockerService is ISwarmPlacementConstraintMutationService placementQuery)
                    {
                        SwarmServicePlacementSnapshot actualPlacement =
                            await placementQuery.LoadSwarmServicePlacementAsync(node.ContainerId);
                        currentConstraints = actualPlacement.Constraints;
                    }

                    var design = storedDesign ?? new SwarmServiceCreateOptions
                    {
                        Spec = serviceSnapshot.Spec,
                        PlacementConstraints = currentConstraints
                    };
                    var localSnapshot = new SwarmServicePlacementSnapshot
                    {
                        ServiceId = string.IsNullOrWhiteSpace(node.ContainerId) ? node.SyncBindingId : node.ContainerId,
                        ServiceName = node.Name,
                        Version = 0,
                        Constraints = currentConstraints
                    };
                    Mouse.OverrideCursor = null;
                    var localDialog = new Views.SwarmPlacementConstraintDialog(localSnapshot) { Owner = this };
                    if (localDialog.ShowDialog() != true || localDialog.UpdateOptions == null) return;
                    if (string.IsNullOrWhiteSpace(node.SwarmServiceDesignJson))
                        node.SwarmServiceDesignJson = SwarmServiceDesignSerializer.Serialize(design);
                    node.StageSwarmPlacementConstraints(localDialog.UpdateOptions.Constraints);
                    _dialogService.ShowInfo(
                        $"'{node.Name}' service의 placement constraint를 로컬 설계에 저장했습니다. Docker에는 아직 반영하지 않았습니다.",
                        "Swarm Design Updated");
                    return;
                }

                if (node.ParentSheet?.DockerService is not ISwarmPlacementConstraintMutationService placementService)
                    return;

                SwarmServicePlacementSnapshot snapshot =
                    await placementService.LoadSwarmServicePlacementAsync(node.ContainerId);
                Mouse.OverrideCursor = null;
                var dialog = new Views.SwarmPlacementConstraintDialog(snapshot) { Owner = this };
                if (dialog.ShowDialog() != true || dialog.UpdateOptions == null) return;
                if (!_dialogService.ShowConfirm(
                        "Placement constraint를 변경하면 실행 중인 service task가 다른 노드로 재배치될 수 있습니다. 계속하시겠습니까?",
                        "Update Service Placement"))
                {
                    return;
                }

                Mouse.OverrideCursor = Cursors.Wait;
                SwarmServiceMutationResult result =
                    await placementService.UpdateSwarmServicePlacementAsync(dialog.UpdateOptions);
                await node.RefreshSwarmServiceAsync();
                string warnings = result.Warnings.Count == 0
                    ? string.Empty
                    : $"\n\n경고:\n{string.Join("\n", result.Warnings)}";
                _dialogService.ShowInfo(
                    $"'{node.Name}' service의 placement constraint를 갱신했습니다.{warnings}",
                    "Service Placement Updated");
            }
            catch (SwarmServiceVersionConflictException ex)
            {
                await node.RefreshSwarmServiceAsync();
                _dialogService.ShowError(
                    $"다른 작업에서 service가 먼저 변경되었습니다. 최신 상태를 불러왔으므로 다시 시도해 주세요.\n\n{ex.Message}",
                    "Service Version Conflict");
            }
            catch (Exception ex)
            {
                _dialogService.ShowError(
                    $"Placement constraint 갱신 실패:\n{ex.GetBaseException().Message}",
                    "Service Placement");
            }
            finally
            {
                Mouse.OverrideCursor = null;
                if (sender is Button completedButton) completedButton.IsEnabled = node.CanEditSwarmService;
            }
        }
    }
}
