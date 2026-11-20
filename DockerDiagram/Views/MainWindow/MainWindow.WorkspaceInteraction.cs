using System.Diagnostics;
using System.Runtime.Versioning;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using DockerDiagram.ApplicationServices;
using DockerDiagram.Models;
using DockerDiagram.ViewModels;

namespace DockerDiagram
{
    public partial class MainWindow
    {
        private void TakeOwnership_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not FrameworkElement { DataContext: ConnectableItemViewModel item } ||
                !item.CanTakeOwnership ||
                item.ParentSheet is not SheetViewModel sheet)
            {
                return;
            }

            string runtimeId = !string.IsNullOrWhiteSpace(item.RuntimeResourceId)
                ? item.RuntimeResourceId
                : item switch
                {
                    NodeViewModel { Type: NodeType.Volume } volume => volume.EffectiveVolumeName,
                    NodeViewModel node => node.ContainerId,
                    GroupViewModel group => group.Id,
                    _ => string.Empty
                };
            if (string.IsNullOrWhiteSpace(runtimeId))
            {
                _dialogService.ShowError(
                    "저장된 Docker ID가 없어 관리 대상으로 가져올 수 없습니다. Docker 연결 상태를 확인해 주세요.",
                    "관리 대상으로 가져오기");
                return;
            }

            if (!_dialogService.ShowConfirm(
                    $"'{item.Name}' 리소스를 이 시트의 관리 대상으로 가져올까요?\n\n" +
                    "이후 시트에서 변경하거나 삭제하면 Docker에도 즉시 반영됩니다. 이름이 아니라 현재 저장된 Docker ID를 기준으로 연결합니다.",
                    "Docker 관리 대상으로 가져오기"))
            {
                return;
            }

            sheet.PrepareCurrentDesignForSynchronization();
            DiagramResourceBinding? binding = sheet.ResourceBindings.FirstOrDefault(candidate =>
                string.Equals(candidate.BindingId, item.SyncBindingId, StringComparison.Ordinal));
            if (binding == null)
            {
                _dialogService.ShowError("리소스 동기화 바인딩을 만들지 못했습니다.", "관리 대상으로 가져오기");
                return;
            }

            string ownershipMarker = DiagramSynchronizationOwnership.CreateExplicitClaim(runtimeId);
            using (sheet.SuppressSynchronizationTracking())
            {
                binding.Ownership = DiagramResourceOwnership.Managed;
                binding.SyncState = DiagramResourceSyncState.Synchronized;
                binding.RuntimeResourceId = runtimeId;
                binding.RuntimeResourceName = item.Name;
                binding.ExternalReference = string.Empty;
                binding.OwnershipLabel = ownershipMarker;
                binding.HasEverApplied = true;
                binding.LastVerifiedAtUtc = DateTime.UtcNow;
                binding.LastError = string.Empty;

                item.ResourceOwnership = DiagramResourceOwnership.Managed;
                item.ResourceSyncState = DiagramResourceSyncState.Synchronized;
                item.RuntimeResourceId = runtimeId;
                item.OwnershipLabel = ownershipMarker;
                item.HasEverApplied = true;
                item.LastSyncVerifiedAtUtc = DateTime.UtcNow;
                item.BindingState = RuntimeBindingState.Bound;
            }

            sheet.MarkSynchronizationDirty();
            ViewModel.IsModified = true;
            _dialogService.ShowInfo(
                "관리 대상으로 가져왔습니다. 이후 변경은 Docker와 현재 시트에 함께 반영됩니다.",
                "관리 대상으로 가져오기");
        }

        // --- 스크롤 로직 ---

        /// <summary>
        /// 상단 멀티 탭(시트) 목록이 화면을 넘어갈 정도로 길어질 경우, 좌/우 화살표 버튼을 클릭해 탭을 부드럽게 스크롤하는 로직입니다.
        /// </summary>
        private void ScrollLeft_Click(object sender, RoutedEventArgs e)
        {
            double newOffset = Math.Max(0, TabScrollViewer.HorizontalOffset - SCROLL_OFFSET);
            TabScrollViewer.ScrollToHorizontalOffset(newOffset);
        }

        private void ScrollRight_Click(object sender, RoutedEventArgs e)
        {
            double newOffset = Math.Min(TabScrollViewer.ScrollableWidth, TabScrollViewer.HorizontalOffset + SCROLL_OFFSET);
            TabScrollViewer.ScrollToHorizontalOffset(newOffset);
        }

        private async void AddContextButton_Click(object sender, RoutedEventArgs e)
        {
            if (ViewModel.SheetManager.IsWorkspaceLayer)
            {
                OpenNewSessionWindow();
            }
            else if (ViewModel.SheetManager.ActiveWorkspace?.RuntimeKind == RuntimeKind.DockerSwarm)
            {
                await SwarmStackController.CreateStackSheetAsync();
            }
            else
            {
                ViewModel.SheetManager.AddSheet();
            }
        }

        private void OpenNewSessionWindow()
        {
            var window = new Views.NewSessionWindow(ViewModel, _dialogService) { Owner = this };
            window.ShowDialog();
        }

        private void WorkspaceListBox_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            var hit = VisualTreeHelper.HitTest(WorkspaceListBox, e.GetPosition(WorkspaceListBox))?.VisualHit;
            var item = FindParent<ListBoxItem>(hit, _ => true);
            if (item?.DataContext is ConnectionWorkspaceViewModel workspace)
            {
                ViewModel.SheetManager.EnterWorkspace(workspace);
                TabScrollViewer.ScrollToHorizontalOffset(0);
                e.Handled = true;
            }
        }

        private void WorkspaceCrumb_Click(object sender, RoutedEventArgs e)
        {
            ViewModel.SheetManager.ShowWorkspaceLayer();
            TabScrollViewer.ScrollToHorizontalOffset(0);
        }

        private void ConnectionManagerButton_Click(object sender, RoutedEventArgs e)
        {
            var window = new Views.ConnectionManagerWindow(ViewModel, _dialogService)
            {
                Owner = this
            };
            window.ShowDialog();
        }

        /// <summary>
        /// 시트 탭에서 마우스 우클릭 -> [시트 비우기] 메뉴를 선택했을 때 호출됩니다.
        /// 선택한 시트의 모든 객체를 지우기 전 사용자에게 확인을 받습니다.
        /// </summary>
        private async void ClearSheet_Click(object sender, RoutedEventArgs e)
        {
            if (sender is MenuItem menuItem && menuItem.DataContext is SheetViewModel targetSheet)
                await ViewModel.ClearSheetContentsWithSynchronizationAsync(targetSheet);
        }

        private async void ToggleSheetSynchronization_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not MenuItem menuItem)
                return;

            SheetViewModel? sheet = menuItem.DataContext as SheetViewModel;
            if (sheet == null)
            {
                var contextMenu = menuItem.Parent as ContextMenu;
                sheet = (contextMenu?.PlacementTarget as FrameworkElement)?.DataContext as SheetViewModel;
            }

            if (sheet != null && EnsureDockerSynchronizationSheet(sheet))
                await ViewModel.SheetManager.ToggleSheetSynchronizationAsync(sheet);
        }

        private void ShowManagedSheetResources_Click(object sender, RoutedEventArgs e)
        {
            SheetViewModel? sheet = ResolveSheetFromMenuItem(sender);
            if (sheet == null)
                return;
            if (!EnsureDockerSynchronizationSheet(sheet))
                return;

            string[] resources = sheet.ResourceBindings
                .Where(binding => binding.Ownership == DiagramResourceOwnership.Managed)
                .OrderBy(binding => binding.ResourceKind)
                .ThenBy(binding => binding.RuntimeResourceName, StringComparer.CurrentCultureIgnoreCase)
                .Select(binding =>
                    $"• {binding.ResourceKind} · " +
                    $"{(string.IsNullOrWhiteSpace(binding.RuntimeResourceName) ? binding.LocalResourceId : binding.RuntimeResourceName)} · " +
                    $"{binding.SyncState}")
                .ToArray();
            _dialogService.ShowInfo(
                resources.Length == 0
                    ? "이 시트가 관리하는 Docker 리소스가 없습니다."
                    : string.Join(Environment.NewLine, resources),
                $"{sheet.Title} · 관리 리소스");
        }

        private async void CleanupDockerResourcesAndDeleteSheet_Click(object sender, RoutedEventArgs e)
        {
            SheetViewModel? sheet = ResolveSheetFromMenuItem(sender);
            if (sheet == null)
                return;
            if (!EnsureDockerSynchronizationSheet(sheet))
                return;

            DiagramResourceBinding[] managedBindings = sheet.ResourceBindings
                .Where(binding => binding.Ownership == DiagramResourceOwnership.Managed &&
                                  (binding.HasEverApplied || !string.IsNullOrWhiteSpace(binding.RuntimeResourceId)))
                .ToArray();
            if (managedBindings.Length == 0)
            {
                _dialogService.ShowInfo("정리할 관리 Docker 리소스가 없습니다.", "시트 삭제");
                return;
            }

            Dictionary<string, DiagramResourceSyncState> bindingStates = managedBindings
                .ToDictionary(binding => binding.BindingId, binding => binding.SyncState, StringComparer.Ordinal);
            Dictionary<string, DiagramResourceSyncState> itemStates = sheet.Nodes
                .Cast<ConnectableItemViewModel>()
                .Concat(sheet.Groups)
                .Where(item => bindingStates.ContainsKey(item.SyncBindingId))
                .ToDictionary(item => item.SyncBindingId, item => item.ResourceSyncState, StringComparer.Ordinal);
            SheetSyncCondition previousCondition = sheet.SyncCondition;
            long previousDesiredRevision = sheet.DesiredRevision;

            try
            {
                using (sheet.SuppressSynchronizationTracking())
                {
                    foreach (DiagramResourceBinding binding in managedBindings)
                        binding.SyncState = DiagramResourceSyncState.DeletePending;
                    foreach (ConnectableItemViewModel item in sheet.Nodes.Cast<ConnectableItemViewModel>().Concat(sheet.Groups))
                    {
                        if (bindingStates.ContainsKey(item.SyncBindingId))
                            item.ResourceSyncState = DiagramResourceSyncState.DeletePending;
                    }
                }
                sheet.MarkSynchronizationDirty();

                _dialogService.SetBusyCursor(true);
                DiagramSyncPlan plan = await ViewModel.SynchronizationPlanner.BuildPlanAsync(
                    sheet,
                    ViewModel.LifetimeToken);
                _dialogService.SetBusyCursor(false);

                bool containsVolume = plan.Items.Any(item =>
                    item.Action == DiagramSyncPlanAction.Delete &&
                    item.ResourceKind is RuntimeResourceKind.DockerVolume or RuntimeResourceKind.SwarmVolume);
                string volumeWarning = containsVolume
                    ? "\n\n볼륨은 다른 컨테이너가 사용 중이면 삭제하지 않으며, 데이터 볼륨이 포함될 수 있습니다."
                    : string.Empty;
                if (!_dialogService.ShowConfirm(
                        $"관리 소유권이 확인된 Docker 리소스 {plan.DeleteCount}개를 정리한 뒤 " +
                        $"'{sheet.Title}' 시트를 삭제할까요?" + volumeWarning +
                        "\n\n외부 참조 리소스는 삭제하지 않습니다.",
                        "Docker 리소스 정리 후 시트 삭제"))
                {
                    RestoreSheetCleanupState(
                        sheet,
                        bindingStates,
                        itemStates,
                        previousCondition,
                        previousDesiredRevision);
                    return;
                }

                DiagramSyncExecutionResult result = await ViewModel.SynchronizationExecutor.ApplyAsync(
                    sheet,
                    plan,
                    cancellationToken: ViewModel.LifetimeToken);
                if (result.ResidualCleanup != null)
                {
                    result.ResidualCleanup.Origin = ResidualCleanupOrigin.SheetDeletion;
                    result.ResidualCleanup.Description =
                        $"'{sheet.Title}' 시트 삭제 전 완료하지 못한 Docker 리소스 정리";
                    ViewModel.RegisterAndShowResidualCleanup(result.ResidualCleanup, sheet);
                }

                bool allCleaned = result.FailedCount == 0 &&
                                  result.CancelledCount == 0 &&
                                  result.RejectedCount == 0 &&
                                  result.SkippedCount == 0;
                if (!allCleaned)
                {
                    _dialogService.ShowError(
                        "일부 Docker 리소스를 정리하지 못해 시트를 유지했습니다. " +
                        "실패 항목을 확인한 뒤 다시 시도할 수 있습니다.",
                        "시트 삭제 중단");
                    return;
                }

                ViewModel.SheetManager.DeleteSheet(sheet);
            }
            catch (OperationCanceledException) when (ViewModel.LifetimeToken.IsCancellationRequested)
            {
                // 애플리케이션 종료 중에는 추가 창을 열지 않습니다.
            }
            catch (Exception ex)
            {
                RestoreSheetCleanupState(
                    sheet,
                    bindingStates,
                    itemStates,
                    previousCondition,
                    previousDesiredRevision);
                _dialogService.ShowError(
                    $"시트의 Docker 리소스 정리 계획을 처리하지 못했습니다.\n{ex.GetBaseException().Message}",
                    "시트 삭제");
            }
            finally
            {
                _dialogService.SetBusyCursor(false);
            }
        }

        private bool EnsureDockerSynchronizationSheet(SheetViewModel sheet)
        {
            if (sheet.SupportsDockerSynchronization)
                return true;

            _dialogService.ShowInfo(
                "시트 동기화는 Docker Engine과 Docker Swarm 시트에서만 사용할 수 있습니다.\n" +
                "Kubernetes 리소스는 Kubernetes 전용 기능으로 관리하세요.",
                "런타임 확인");
            return false;
        }

        private static void RestoreSheetCleanupState(
            SheetViewModel sheet,
            Dictionary<string, DiagramResourceSyncState> bindingStates,
            Dictionary<string, DiagramResourceSyncState> itemStates,
            SheetSyncCondition condition,
            long desiredRevision)
        {
            using (sheet.SuppressSynchronizationTracking())
            {
                foreach (DiagramResourceBinding binding in sheet.ResourceBindings)
                {
                    if (bindingStates.TryGetValue(binding.BindingId, out DiagramResourceSyncState state))
                        binding.SyncState = state;
                }
                foreach (ConnectableItemViewModel item in sheet.Nodes.Cast<ConnectableItemViewModel>().Concat(sheet.Groups))
                {
                    if (itemStates.TryGetValue(item.SyncBindingId, out DiagramResourceSyncState state))
                        item.ResourceSyncState = state;
                }
                sheet.DesiredRevision = desiredRevision;
                sheet.SyncCondition = condition;
            }
        }

        private static SheetViewModel? ResolveSheetFromMenuItem(object sender)
        {
            if (sender is not MenuItem menuItem)
                return null;
            if (menuItem.DataContext is SheetViewModel direct)
                return direct;
            return ((menuItem.Parent as ContextMenu)?.PlacementTarget as FrameworkElement)?.DataContext
                as SheetViewModel;
        }

        /// <summary>
        /// 툴바 상단의 프로필/설정 버튼을 클릭했을 때 호출됩니다.
        /// 원격 서버에 SSH 터널링을 통해 새로운 도커 엔진 탭을 연결하는 다이얼로그를 띄웁니다.
        /// </summary>
        private void BtnSettings_Click(object sender, RoutedEventArgs e)
        {
            OpenNewSessionWindow();
        }

        private void TabScrollViewer_ScrollChanged(object sender, ScrollChangedEventArgs e) => UpdateScrollButtonsState();
        private void TabScrollViewer_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateScrollButtonsState();

        /// <summary>
        /// 탭 스크롤 위치에 따라 좌/우 이동 화살표 버튼의 활성화(Enable) 상태를 갱신합니다.
        /// </summary>
        private void UpdateScrollButtonsState()
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Render, new Action(() =>
            {
                bool isScrollable = TabScrollViewer.ScrollableWidth > 0;
                bool isAtStart = TabScrollViewer.HorizontalOffset <= 2.0;
                bool isAtEnd = TabScrollViewer.HorizontalOffset >= TabScrollViewer.ScrollableWidth - 2.0;

                if (BtnScrollLeft != null) BtnScrollLeft.IsEnabled = !isAtStart;
                if (BtnScrollRight != null) BtnScrollRight.IsEnabled = !isAtEnd;
            }));
        }

        // --- 기타 UI 이벤트들 ---

        /// <summary>
        /// 그룹의 헤더(상단 제목 영역)를 마우스로 눌렀을 때, 그룹 전체 이동(드래그) 모드를 활성화합니다.
        /// </summary>
        private void GroupHeader_MouseDown(object sender, MouseButtonEventArgs e)
        {
            if (sender is not FrameworkElement border) return;
            _movingGroup = border.DataContext as GroupViewModel;

            if (_movingGroup != null && DataContext is MainViewModel mainVm)
            {
                bool additive = IsAdditiveSelectionModifier();
                if (additive)
                    mainVm.Inspector.ToggleCanvasItem(_movingGroup);
                else if (!mainVm.Inspector.IsCanvasItemSelected(_movingGroup))
                    mainVm.Inspector.SelectCanvasItem(_movingGroup, additive: false);

                if (!mainVm.Inspector.IsCanvasItemSelected(_movingGroup))
                {
                    _movingGroup = null;
                    e.Handled = true;
                    return;
                }

                if (mainVm.Inspector.SelectedCanvasItems.Count > 1)
                {
                    BeginSelectionMove(border, e, mainVm);
                    _movingGroup = null;
                    e.Handled = true;
                    return;
                }

                _isGroupMoving = true;
                Point mouseWorld = GetWorldPosition(e);
                _groupClickOffset = new Point(mouseWorld.X - _movingGroup.X, mouseWorld.Y - _movingGroup.Y);
                _groupMoveStartRect = new Rect(_movingGroup.X, _movingGroup.Y, _movingGroup.Width, _movingGroup.Height);
                border.CaptureMouse();
                e.Handled = true;
            }
        }

        /// <summary>
        /// 그룹의 본문(배경 영역)을 클릭했을 때 해당 그룹을 선택 상태로 전환합니다.
        /// </summary>
        private void GroupBody_MouseDown(object sender, MouseButtonEventArgs e)
        {
            var rect = sender as FrameworkElement;
            var groupVm = rect?.DataContext as GroupViewModel;
            var vm = DataContext as MainViewModel;
            if (vm != null && groupVm != null)
            {
                vm.Inspector.SelectCanvasItem(
                    groupVm,
                    additive: IsAdditiveSelectionModifier());
            }
            e.Handled = true;
        }

        /// <summary>
        /// 연결선의 양 끝에 위치한 그립(원형 핸들)을 클릭했을 때, 
        /// 기존 선을 떼어내어 다른 대상에게 연결하는 '재연결(Reconnection)' 모드를 시작합니다.
        /// </summary>
        private void ConnectorGrip_MouseDown(object sender, MouseButtonEventArgs e)
        {
            if (sender is not Ellipse ellipse) return;
            if (ellipse.DataContext is not ConnectorViewModel connVm) return;
            _reconnectingConn = connVm;

            if (ellipse.Tag is string tag) _reconnectType = tag;
            else _reconnectType = string.Empty;

            _isReconnecting = true;
            TempPolyline.Visibility = Visibility.Visible;
            TempPolyline.Points = _reconnectingConn.Points;

            ellipse.CaptureMouse();
            e.Handled = true;
        }

        /// <summary>
        /// 상단 다이어그램 탭(시트)을 마우스로 클릭했을 때, 탭 순서를 변경하기 위한 드래그 앤 드롭 준비 상태에 돌입합니다.
        /// </summary>
        private void SheetTab_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            _sheetDragStartPoint = e.GetPosition(null);
            _isSheetDragging = false;
            _isClickedOnTab = true;
        }

        /// <summary>
        /// 탭을 클릭한 상태로 일정 거리 이상 이동하면 드래그 앤 드롭 이벤트를 발생시켜 탭의 순서 변경 작업을 시작합니다.
        /// </summary>
        protected override void OnPreviewMouseMove(MouseEventArgs e)
        {
            base.OnPreviewMouseMove(e);
            if (e.LeftButton == MouseButtonState.Pressed && !_isSheetDragging && _isClickedOnTab)
            {
                var point = e.GetPosition(null);
                // 마우스가 클릭된 상태에서 10픽셀 이상 움직이면 드래그로 간주
                if (Math.Abs(point.X - _sheetDragStartPoint.X) > 10 || Math.Abs(point.Y - _sheetDragStartPoint.Y) > 10)
                {
                    var hitElem = VisualTreeHelper.HitTest(SheetListBox, e.GetPosition(SheetListBox))?.VisualHit;
                    var listBoxItem = FindParent<ListBoxItem>(hitElem, x => true);
                    if (listBoxItem != null && listBoxItem.DataContext is SheetViewModel sheet)
                    {
                        _isSheetDragging = true;
                        DragDrop.DoDragDrop(SheetListBox, new DataObject("SheetData", sheet), DragDropEffects.Move);
                        _isSheetDragging = false;
                        _isClickedOnTab = false;
                    }
                }
            }
        }

        /// <summary>
        /// 드래그 중인 탭을 다른 탭 위에 떨어뜨렸을 때(Drop), 뷰모델에 순서 변경(MoveSheet)을 요청하여 UI에 반영합니다.
        /// </summary>
        private void SheetTab_Drop(object sender, DragEventArgs e)
        {
            if (e.Data.GetDataPresent("SheetData"))
            {
                var sourceSheet = e.Data.GetData("SheetData") as SheetViewModel;
                var vm = DataContext as MainViewModel;
                var pos = e.GetPosition(SheetListBox);
                var result = VisualTreeHelper.HitTest(SheetListBox, pos);

                if (result != null && sourceSheet != null && vm != null)
                {
                    var targetItem = FindParent<ListBoxItem>(result.VisualHit, x => true);
                    if (targetItem != null && targetItem.DataContext is SheetViewModel targetSheet)
                    {
                        int oldIdx = vm.Sheets.IndexOf(sourceSheet!);
                        int newIdx = vm.Sheets.IndexOf(targetSheet);
                        vm.SheetManager.MoveSheet(oldIdx, newIdx);
                    }
                }
            }
        }

        /// <summary>
        /// 시트 이름 변경(Rename) 팝업을 띄우는 이벤트 핸들러입니다.
        /// 시트 탭의 컨텍스트 메뉴에서 호출되며, 현재 시트의 이름을 텍스트 박스에 로드하고 포커스를 줍니다.
        /// </summary>
        private void RenameSheet_Click(object sender, RoutedEventArgs e)
        {
            var menuItem = sender as MenuItem;
            var contextMenu = menuItem?.Parent as ContextMenu;
            var border = contextMenu?.PlacementTarget as FrameworkElement;
            if (border?.DataContext is SheetViewModel sheet)
            {
                _renamingSheet = sheet;
                _renamingWorkspace = null;
                txtRenameTitle.Text = "시트 이름 변경";
                txtRename.Text = sheet.Title;
                RenameOverlay.Visibility = Visibility.Visible;
                txtRename.Focus();
                txtRename.SelectAll();
            }
        }

        private void RenameWorkspace_Click(object sender, RoutedEventArgs e)
        {
            var menuItem = sender as MenuItem;
            var contextMenu = menuItem?.Parent as ContextMenu;
            var border = contextMenu?.PlacementTarget as FrameworkElement;
            if (border?.DataContext is ConnectionWorkspaceViewModel workspace)
            {
                _renamingWorkspace = workspace;
                _renamingSheet = null;
                txtRenameTitle.Text = "연결 이름 변경";
                txtRename.Text = workspace.DisplayName;
                RenameOverlay.Visibility = Visibility.Visible;
                txtRename.Focus();
                txtRename.SelectAll();
            }
        }

        private void ChangeWorkspaceRuntime_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not MenuItem menuItem ||
                menuItem.CommandParameter is not string runtimeText ||
                !Enum.TryParse(runtimeText, out RuntimeKind targetRuntime))
            {
                return;
            }

            var workspace = ResolveWorkspaceFromMenu(menuItem);
            if (workspace == null) return;

            if (workspace.RuntimeKind == targetRuntime)
            {
                _dialogService.ShowInfo($"이미 {workspace.RuntimeLabel} runtime입니다.", "Runtime");
                return;
            }

            string targetLabel = GetRuntimeLabel(targetRuntime);
            bool confirmed = _dialogService.ShowConfirm(
                $"'{workspace.DisplayName}' 연결에 새 {targetLabel} Workspace와 시트를 만듭니다.\n기존 {workspace.RuntimeLabel} 시트는 그대로 유지됩니다.",
                "Runtime 변경");
            if (!confirmed) return;

            ViewModel.SheetManager.CreateRuntimeWorkspace(workspace, targetRuntime, activate: true);
            TabScrollViewer.ScrollToHorizontalOffset(0);
        }

        private ConnectionWorkspaceViewModel? ResolveWorkspaceFromMenu(MenuItem menuItem)
        {
            object? parent = menuItem.Parent;
            while (parent is MenuItem parentMenu)
                parent = parentMenu.Parent;

            if (parent is ContextMenu contextMenu)
            {
                if (contextMenu.DataContext is ConnectionWorkspaceViewModel contextWorkspace)
                    return contextWorkspace;

                if (contextMenu.PlacementTarget is FrameworkElement { DataContext: ConnectionWorkspaceViewModel placementWorkspace })
                    return placementWorkspace;
            }

            return ViewModel.SheetManager.ActiveWorkspace;
        }

        private static string GetRuntimeLabel(RuntimeKind runtimeKind) => runtimeKind switch
        {
            RuntimeKind.DockerEngine => "Docker",
            RuntimeKind.DockerSwarm => "Swarm",
            RuntimeKind.Kubernetes => "Kubernetes",
            _ => runtimeKind.ToString()
        };

        /// <summary>
        /// 시트 이름 변경을 확정(OK)하고 팝업을 닫습니다.
        /// </summary>
        private void RenameOK_Click(object sender, RoutedEventArgs e)
        {
            if (!string.IsNullOrWhiteSpace(txtRename.Text))
            {
                var sheetManager = (DataContext as MainViewModel)?.SheetManager;
                if (_renamingSheet != null)
                {
                    sheetManager?.RenameSheet(_renamingSheet, txtRename.Text.Trim());
                }
                else if (_renamingWorkspace != null)
                {
                    sheetManager?.RenameWorkspace(_renamingWorkspace, txtRename.Text.Trim());
                }
            }
            RenameOverlay.Visibility = Visibility.Collapsed;
            _renamingSheet = null;
            _renamingWorkspace = null;
        }

        /// <summary>
        /// 시트 이름 변경을 취소하고 팝업을 닫습니다.
        /// </summary>
        private void RenameCancel_Click(object sender, RoutedEventArgs e)
        {
            RenameOverlay.Visibility = Visibility.Collapsed;
            _renamingSheet = null;
            _renamingWorkspace = null;
        }

        /// <summary>
        /// 시트 탭의 컨텍스트 메뉴에서 시트 삭제를 클릭했을 때 호출됩니다.
        /// </summary>
        private void DeleteSheet_Click(object sender, RoutedEventArgs e)
        {
            var menuItem = sender as MenuItem;
            var contextMenu = menuItem?.Parent as ContextMenu;
            var border = contextMenu?.PlacementTarget as FrameworkElement;
            if (border?.DataContext is SheetViewModel sheet)
            {
                if (sheet.IsSyncEnabled && sheet.HasManagedRuntimeResources)
                {
                    CleanupDockerResourcesAndDeleteSheet_Click(sender, e);
                    return;
                }

                string retainedRuntimeWarning = sheet.HasManagedRuntimeResources
                    ? "\n\n이 시트가 관리하던 Docker 리소스는 그대로 유지됩니다."
                    : string.Empty;
                string pendingWarning = sheet.IsPendingSynchronization && sheet.HasEverApplied
                    ? "\n동기화 예정 작업과 삭제 예정 정보는 로컬에서 함께 제거됩니다."
                    : string.Empty;
                if (!_dialogService.ShowConfirm(
                        $"'{sheet.Title}' 시트만 삭제할까요?" +
                        pendingWarning +
                        retainedRuntimeWarning +
                        "\n\n이 작업은 Docker 리소스를 생성·수정·삭제하지 않습니다.",
                        "시트만 삭제"))
                {
                    return;
                }

                (DataContext as MainViewModel)?.SheetManager.DeleteSheet(sheet);
            }
        }

        private void DeleteWorkspace_Click(object sender, RoutedEventArgs e)
        {
            var menuItem = sender as MenuItem;
            var contextMenu = menuItem?.Parent as ContextMenu;
            var border = contextMenu?.PlacementTarget as FrameworkElement;
            if (border?.DataContext is not ConnectionWorkspaceViewModel workspace) return;

            if (workspace.Profile.Type == EndpointType.Local &&
                workspace.RuntimeKind == RuntimeKind.DockerEngine)
            {
                _dialogService.ShowMessage("Local PC 연결은 삭제할 수 없습니다.");
                return;
            }

            if (_dialogService.ShowConfirm($"'{workspace.DisplayName}' 연결을 삭제하시겠습니까?\n이 연결 안의 시트도 목록에서 제거됩니다.", "연결 삭제"))
            {
                (DataContext as MainViewModel)?.SheetManager.RemoveWorkspace(workspace);
            }
        }

        /// <summary>
        /// 탭 영역 오른쪽에 위치한 전체 시트 목록 보기 드롭다운 버튼을 클릭했을 때 호출됩니다.
        /// </summary>
        private void SheetMenuButton_Click(object sender, RoutedEventArgs e) => SheetMenuPopup.IsOpen = true;

        /// <summary>
        /// 전체 시트 목록 드롭다운에서 특정 시트를 선택하면, 즉시 해당 시트로 이동하고 팝업을 닫습니다.
        /// </summary>
        private void SheetMenuList_SelectionChanged(object sender, SelectionChangedEventArgs e) => SheetMenuPopup.IsOpen = false;

        /// <summary>
        /// 시트가 변경될 때, 탭 스크롤 영역에서 선택된 탭이 화면에 보이도록(ScrollIntoView) 스크롤을 자동 조절합니다.
        /// </summary>
        private void SheetListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (SheetListBox.SelectedItem != null) SheetListBox.ScrollIntoView(SheetListBox.SelectedItem);
        }

        /// <summary>
        /// 왼쪽 사이드바 도구(Tool)를 마우스로 눌렀을 때 호출됩니다.
        /// 사용자가 버튼을 클릭한 것인지, 아니면 드래그 앤 드롭을 시작하려는 것인지 구분하기 위해 시작 좌표를 기록합니다.
        /// 네트워크나 그룹 도구의 경우, 캔버스 그리기 모드로 즉시 전환하고 이벤트를 소비합니다.
        /// </summary>
        // 1. 사이드바 아이콘 클릭 (네트워크면 그리기 모드 진입)
    }
}

