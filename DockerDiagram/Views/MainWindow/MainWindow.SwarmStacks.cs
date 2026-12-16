using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using DockerDiagram.ApplicationServices;
using DockerDiagram.Common;
using DockerDiagram.Infrastructure;
using DockerDiagram.Models;
using DockerDiagram.ViewModels;

namespace DockerDiagram
{
    public partial class MainWindow
    {
        private SwarmStackWindowController? _swarmStackController;
        private SwarmStackWindowController SwarmStackController =>
            _swarmStackController ??= new SwarmStackWindowController(this);

        private void InitializeSwarmStackController() => _ = SwarmStackController;

        private void SheetTab_ContextMenuOpening(object sender, ContextMenuEventArgs e)
        {
            if (sender is not Border { DataContext: SheetViewModel sheet } border ||
                !SwarmStackSheetRegistry.IsStackSheet(sheet) ||
                border.ContextMenu == null)
            {
                return;
            }

            SwarmStackController.EnsureStackMenu(border.ContextMenu, sheet);
        }

        private sealed class SwarmStackWindowController : IDisposable
        {
            private const string MenuMarker = "DockerDiagram.SwarmStack.Menu";
            private readonly MainWindow _window;
            private readonly DockerCliSwarmStackService _deploymentService = new();
            private static readonly TimeSpan OperationTimeout = SwarmOperationTiming.UiOperationTimeout;
            private readonly ApplicationLifetimeCoordinator _lifetime = new();
            private bool _refreshing;
            private bool _disposed;

            public SwarmStackWindowController(MainWindow window)
            {
                _window = window;
                _window.ViewModel.Explorer.PropertyChanged += Explorer_PropertyChanged;
                _window.ViewModel.SheetManager.PropertyChanged += SheetManager_PropertyChanged;
                _window.Closed += Window_Closed;
                _lifetime.Register(() =>
                {
                    _window.ViewModel.Explorer.PropertyChanged -= Explorer_PropertyChanged;
                    _window.ViewModel.SheetManager.PropertyChanged -= SheetManager_PropertyChanged;
                    _window.Closed -= Window_Closed;
                });
                _ = RefreshActiveStackAsync();
            }

            public async Task CreateStackSheetAsync()
            {
                ConnectionWorkspaceViewModel? workspace = _window.ViewModel.SheetManager.ActiveWorkspace;
                if (workspace?.RuntimeKind != RuntimeKind.DockerSwarm) return;

                int ordinal = workspace.Sheets.Count + 1;
                IReadOnlyList<string> reservedNames = GetReservedStackNames(workspace);
                var draftState = new SwarmStackSheetState
                {
                    StackName = SwarmStackIdentityPolicy.SuggestUnique($"stack-{ordinal}", reservedNames, ordinal),
                    DeployState = SwarmStackDeployState.Draft,
                    RuntimeSummary = "Draft stack"
                };
                var dialog = new Views.SwarmStackDialog(_window._dialogService, draftState, reservedNames) { Owner = _window };
                if (dialog.ShowDialog() != true) return;

                SheetViewModel? sheet = _window.ViewModel.SheetManager.AddSwarmStackSheet(workspace);
                if (sheet == null) return;
                SwarmStackSheetState state = SwarmStackSheetRegistry.GetOrCreate(sheet, ordinal);
                ApplyOptions(sheet, state, dialog.Options);
                state.DeployState = SwarmStackDeployState.Draft;
                SwarmStackSheetRegistry.Persist(sheet, state);
                _window.ViewModel.IsModified = true;

                if (dialog.DeployRequested)
                    await DeployAsync(sheet, state, dialog.Options);
            }

            public void EnsureStackMenu(ContextMenu contextMenu, SheetViewModel sheet)
            {
                foreach (FrameworkElement item in contextMenu.Items.OfType<FrameworkElement>()
                             .Where(item => Equals(item.Tag, MenuMarker)).ToArray())
                    contextMenu.Items.Remove(item);

                if (!sheet.IsDiagramEditingEnabled)
                    return;

                var separator = new Separator { Tag = MenuMarker };
                var status = new MenuItem { Tag = MenuMarker, IsEnabled = false };
                var configure = new MenuItem { Tag = MenuMarker, Header = "Stack 설정·배포..." };
                var refresh = new MenuItem { Tag = MenuMarker, Header = "Stack 상태 새로고침" };
                var link = new MenuItem { Tag = MenuMarker, Header = "이전 Stack 배포 기록 연결..." };
                var remove = new MenuItem { Tag = MenuMarker, Header = "Docker에서 Stack 제거", Foreground = System.Windows.Media.Brushes.Firebrick };

                SwarmStackSheetState state = SwarmStackSheetRegistry.GetOrCreate(sheet);
                status.Header = DescribeStack(state);
                configure.Click += async (_, _) => await ConfigureAsync(sheet);
                refresh.Click += async (_, _) => await RefreshStackAsync(sheet, showResult: true);
                link.Click += async (_, _) => await LinkLegacyDeploymentAsync(sheet);
                remove.Click += async (_, _) => await RemoveAsync(sheet);

                contextMenu.Items.Insert(0, separator);
                contextMenu.Items.Insert(0, remove);
                contextMenu.Items.Insert(0, link);
                contextMenu.Items.Insert(0, refresh);
                contextMenu.Items.Insert(0, configure);
                contextMenu.Items.Insert(0, status);
            }

            private static string DescribeStack(SwarmStackSheetState state)
            {
                string draft = string.Equals(state.StackName, state.RuntimeStackName, StringComparison.Ordinal)
                    ? string.Empty : $" · 초안: {state.StackName}";
                return $"Stack: {state.RuntimeStackName} · {state.DeployState} · {state.RuntimeSummary}{draft}";
            }

            private async Task ConfigureAsync(SheetViewModel sheet)
            {
                SwarmStackSheetState state = SwarmStackSheetRegistry.GetOrCreate(sheet);
                ConnectionWorkspaceViewModel? workspace = _window.ViewModel.SheetManager.ActiveWorkspace;
                IReadOnlyList<string> reservedNames = workspace == null
                    ? Array.Empty<string>()
                    : GetReservedStackNames(workspace, sheet);
                var dialog = new Views.SwarmStackDialog(_window._dialogService, state, reservedNames) { Owner = _window };
                if (dialog.ShowDialog() != true) return;

                if (!dialog.DeployRequested)
                {
                    ApplyOptions(sheet, state, dialog.Options);
                    if (!state.LastDeployedAt.HasValue)
                    {
                        state.DeployState = SwarmStackDeployState.Draft;
                        state.LastError = string.Empty;
                        state.RuntimeSummary = "Draft saved";
                    }
                    SwarmStackSheetRegistry.Persist(sheet, state);
                    _window.ViewModel.IsModified = true;
                    FilterExplorerForStack(sheet, state);
                    return;
                }

                await DeployAsync(sheet, state, dialog.Options);
            }

            private async Task DeployAsync(
                SheetViewModel sheet,
                SwarmStackSheetState state,
                SwarmStackDeploymentOptions options)
            {
                if (_window.ViewModel.SheetManager.IsSheetInUse(sheet))
                    return;

                using IDisposable sourceMutation = sheet.BeginRuntimeMutation();
                SwarmStackPreflightReport preflight;
                string[] existingServiceIds = [];
                _window._dialogService.SetBusyCursor(true);
                try
                {
                    preflight = await RunPreflightAsync(sheet, options);
                    if (preflight.BlockingIssues.Count == 0)
                    {
                        using CancellationTokenSource inspection = CreateOperationCancellation();
                        existingServiceIds = await _deploymentService.GetStackServiceIdsAsync(
                            options.StackName, sheet.Profile, inspection.Token);
                    }
                }
                catch (OperationCanceledException)
                {
                    _window._dialogService.ShowError(
                        "Swarm Manager 및 노드 상태를 10초 안에 확인하지 못했습니다.",
                        "Deploy Swarm Stack");
                    return;
                }
                catch (Exception ex)
                {
                    _window._dialogService.ShowError(
                        $"Swarm 배포 전 점검에 실패했습니다.\n{ex.GetBaseException().Message}",
                        "Deploy Swarm Stack");
                    return;
                }
                finally
                {
                    _window._dialogService.SetBusyCursor(false);
                }

                if (preflight.BlockingIssues.Count > 0)
                {
                    _window._dialogService.ShowError(
                        "배포할 수 없는 항목이 있습니다.\n\n" + FormatIssues(preflight.BlockingIssues),
                        "Deploy Swarm Stack");
                    return;
                }

                var sheetManager = _window.ViewModel.SheetManager;
                ConnectionWorkspaceViewModel? workspace = sheetManager.Workspaces.FirstOrDefault(
                    candidate => candidate.Sheets.Contains(sheet));
                if (workspace == null) return;
                if (!SwarmStackIdentityPolicy.IsUnique(options.StackName, GetReservedStackNames(workspace, sheet)))
                {
                    _window._dialogService.ShowError(SwarmStackIdentityPolicy.DuplicateMessage(options.StackName),
                        "Deploy Swarm Stack");
                    return;
                }

                bool deployInNewSheet = state.LastDeployedAt.HasValue &&
                    !string.Equals(state.RuntimeStackName, options.StackName, StringComparison.Ordinal);
                bool updatesExistingStack = existingServiceIds.Length > 0;
                if (updatesExistingStack && (!state.MatchesDeployment(existingServiceIds) ||
                    !string.Equals(state.RuntimeStackName, options.StackName, StringComparison.Ordinal)))
                {
                    _window._dialogService.ShowError(
                        $"Stack '{options.StackName}'의 현재 서비스가 이 시트에서 확인한 배포와 일치하지 않습니다. 다른 이름을 사용하거나 기존 시트의 Stack 연결을 확인해 주세요.",
                        "Deploy Swarm Stack");
                    return;
                }

                string preview = SwarmStackCommandBuilder.Preview(
                    SwarmStackCommandBuilder.BuildDeployArguments(options, "<temporary-stack.yml>", updatesExistingStack));
                string warnings = preflight.Warnings.Count == 0
                    ? string.Empty
                    : "\n\n확인이 필요한 항목:\n" + FormatIssues(preflight.Warnings);
                string confirmation = updatesExistingStack
                    ? $"서비스 {existingServiceIds.Length}개가 있는 기존 Stack '{options.StackName}'을 업데이트하시겠습니까?"
                    : $"Swarm Manager에 새 Stack '{options.StackName}'을 배포하시겠습니까?";
                if (deployInNewSheet)
                    confirmation += $"\n새 시트에 배포합니다. '{state.RuntimeStackName}'의 배포 기록은 기존 시트에 유지됩니다.";
                if (updatesExistingStack && options.Prune)
                    confirmation += "\n새 YAML에 없는 서비스는 삭제됩니다.";
                if (!_window._dialogService.ShowConfirm(
                        $"{confirmation}\n\n{preview}{warnings}",
                        "Deploy Swarm Stack"))
                {
                    return;
                }

                if (deployInNewSheet)
                {
                    SheetViewModel? newSheet = sheetManager.AddSwarmStackSheet(workspace, markModified: false);
                    if (newSheet == null) return;
                    sheet = newSheet;
                    state = SwarmStackSheetRegistry.GetOrCreate(sheet);
                }

                using IDisposable? destinationMutation = deployInNewSheet ? sheet.BeginRuntimeMutation() : null;
                ApplyOptions(sheet, state, options);
                state.DeployState = SwarmStackDeployState.Deploying;
                state.LastError = string.Empty;
                state.RuntimeSummary = "Deploying...";
                SwarmStackSheetRegistry.Persist(sheet, state);
                _window.ViewModel.IsModified = true;
                _window._dialogService.SetBusyCursor(true);
                try
                {
                    using CancellationTokenSource operation = CreateOperationCancellation();
                    SwarmStackCommandResult result = await _deploymentService.DeployAsync(
                        options,
                        sheet.Profile,
                        existingServiceIds,
                        operation.Token);
                    if (!result.Success)
                    {
                        state.DeployState = SwarmStackDeployState.Error;
                        state.LastError = string.IsNullOrWhiteSpace(result.CombinedOutput)
                            ? $"docker stack deploy exited with code {result.ExitCode}."
                            : result.CombinedOutput;
                        state.RuntimeSummary = "Deployment failed";
                        SwarmStackSheetRegistry.Persist(sheet, state);
                        _window._dialogService.ShowError(state.LastError, "Deploy Swarm Stack");
                        return;
                    }

                    state.DeployedStackName = options.StackName;
                    state.LastDeployedAt = DateTimeOffset.Now;
                    state.DeployState = SwarmStackDeployState.Deploying;
                    SwarmStackSheetRegistry.Persist(sheet, state);
                    await _window.ViewModel.RefreshRuntimeResourcesAsync().WaitAsync(operation.Token);
                    SwarmStackRuntimeSnapshot snapshot = await SwarmStackSheetSynchronizer.WaitForDeploymentAsync(
                        sheet,
                        state,
                        operation.Token);
                    state.DeployedServiceIds = await _deploymentService.GetStackServiceIdsAsync(
                        options.StackName, sheet.Profile, operation.Token);
                    state.DeployState = SwarmStackDeployState.Deployed;
                    state.RuntimeSummary = snapshot.Services.Count == 0
                        ? "Deploy accepted · services are still converging"
                        : snapshot.Summary;
                    state.LastError = string.Empty;
                    SwarmStackSheetRegistry.Persist(sheet, state);
                    FilterExplorerForStack(sheet, state);
                    _window._dialogService.ShowInfo(
                        $"'{options.StackName}' Stack 배포가 승인되었습니다.\n{state.RuntimeSummary}",
                        "Deploy Swarm Stack");
                }
                catch (OperationCanceledException) when (!_lifetime.IsCancellationRequested)
                {
                    state.DeployState = SwarmStackDeployState.Error;
                    state.LastError = $"Stack 배포가 {OperationTimeout.TotalSeconds:0}초 안에 완료되지 않아 중단되었습니다.";
                    state.RuntimeSummary = "Deployment timed out";
                    SwarmStackSheetRegistry.Persist(sheet, state);
                    _window._dialogService.ShowError(state.LastError, "Deploy Swarm Stack");
                }
                catch (OperationCanceledException)
                {
                    state.DeployState = SwarmStackDeployState.Error;
                    state.LastError = "Application shutdown canceled the Stack deployment.";
                    state.RuntimeSummary = "Deployment canceled";
                    SwarmStackSheetRegistry.Persist(sheet, state);
                }
                catch (Exception ex)
                {
                    state.DeployState = SwarmStackDeployState.Error;
                    state.LastError = ex.GetBaseException().Message;
                    state.RuntimeSummary = "Deployment failed";
                    SwarmStackSheetRegistry.Persist(sheet, state);
                    _window._dialogService.ShowError(state.LastError, "Deploy Swarm Stack");
                }
                finally
                {
                    _window._dialogService.SetBusyCursor(false);
                    _window.ViewModel.IsModified = true;
                }
            }

            private async Task<SwarmStackPreflightReport> RunPreflightAsync(
                SheetViewModel sheet,
                SwarmStackDeploymentOptions options)
            {
                using CancellationTokenSource timeout =
                    CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
                timeout.CancelAfter(SwarmOperationTiming.ReadinessQueryTimeout);

                SwarmClusterState cluster = await sheet.DockerService
                    .GetSwarmStateAsync(timeout.Token)
                    .WaitAsync(timeout.Token);
                if (!cluster.IsManager)
                {
                    return new SwarmStackPreflightReport([
                        new SwarmStackPreflightIssue(
                            SwarmStackPreflightSeverity.Blocked,
                            $"Stack 배포는 Swarm Manager 연결에서만 가능합니다. 현재 상태: {cluster.Membership}")
                    ]);
                }

                int? nodeCount = null;
                string nodeInventoryWarning = string.Empty;
                try
                {
                    nodeCount = (await sheet.DockerService
                            .GetSwarmNodesAsync()
                            .WaitAsync(timeout.Token))
                        .Count;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    nodeInventoryWarning =
                        "노드 목록을 확인하지 못해 bind/local volume의 다중 노드 위험을 자동 판정할 수 없습니다. " +
                        ex.GetBaseException().Message;
                }

                SwarmStackPreflightReport report = SwarmStackPreflightAnalyzer.Analyze(options.Yaml, nodeCount);
                if (string.IsNullOrWhiteSpace(nodeInventoryWarning)) return report;

                return new SwarmStackPreflightReport(
                    report.Issues
                        .Append(new SwarmStackPreflightIssue(
                            SwarmStackPreflightSeverity.Warning,
                            nodeInventoryWarning))
                        .ToArray());
            }

            private static string FormatIssues(IEnumerable<SwarmStackPreflightIssue> issues) =>
                string.Join(Environment.NewLine, issues.Select(issue => $"• {issue.Message}"));

            private async Task LinkLegacyDeploymentAsync(SheetViewModel sheet)
            {
                var state = SwarmStackSheetRegistry.GetOrCreate(sheet);
                if (!state.LastDeployedAt.HasValue || state.DeployedServiceIds.Count != 0)
                {
                    _window._dialogService.ShowInfo("서비스 ID가 없는 이전 배포 기록만 연결할 수 있습니다.", "Stack 연결");
                    return;
                }

                string stackName = state.RuntimeStackName;
                try
                {
                    using CancellationTokenSource operation = CreateOperationCancellation();
                    string[] ids = await _deploymentService.GetStackServiceIdsAsync(stackName, sheet.Profile, operation.Token);
                    if (ids.Length == 0)
                        throw new InvalidOperationException($"Manager에서 '{stackName}' Stack을 찾을 수 없습니다.");

                    if (!_window._dialogService.ShowConfirm(
                            $"'{stackName}'의 현재 서비스 {ids.Length}개를 이 시트의 배포 기록에 연결하시겠습니까?\n\n" +
                            string.Join("\n", ids.Take(12)), "Stack 연결"))
                        return;

                    string[] fresh = await _deploymentService.GetStackServiceIdsAsync(stackName, sheet.Profile, operation.Token);
                    if (!string.Equals(stackName, state.RuntimeStackName, StringComparison.Ordinal) ||
                        !state.LastDeployedAt.HasValue || state.DeployedServiceIds.Count != 0 ||
                        !new HashSet<string>(ids, StringComparer.Ordinal).SetEquals(fresh))
                        throw new InvalidOperationException("확인하는 동안 Stack이 바뀌었습니다.");

                    state.DeployedServiceIds = ids;
                    SwarmStackSheetRegistry.Persist(sheet, state);
                    _window.ViewModel.IsModified = true;
                }
                catch (Exception ex)
                {
                    _window._dialogService.ShowError(ex.GetBaseException().Message, "Stack 연결");
                }
            }

            private async Task RemoveAsync(SheetViewModel sheet)
            {
                if (_window.ViewModel.SheetManager.IsSheetInUse(sheet))
                    return;

                SwarmStackSheetState state = SwarmStackSheetRegistry.GetOrCreate(sheet);
                string stackName = state.RuntimeStackName;
                if (!state.LastDeployedAt.HasValue)
                {
                    _window._dialogService.ShowInfo("이 시트에서 배포한 Stack이 없습니다.", "Remove Swarm Stack");
                    return;
                }

                using IDisposable mutation = sheet.BeginRuntimeMutation();
                _window._dialogService.SetBusyCursor(true);
                try
                {
                    using CancellationTokenSource inspection = CreateOperationCancellation();
                    string[] existingServiceIds = await _deploymentService.GetStackServiceIdsAsync(
                        stackName, sheet.Profile, inspection.Token);
                    if (existingServiceIds.Length == 0)
                    {
                        _window._dialogService.ShowInfo($"Swarm Manager에 Stack '{stackName}'이 없습니다.", "Remove Swarm Stack");
                        return;
                    }
                    if (!state.MatchesDeployment(existingServiceIds))
                    {
                        _window._dialogService.ShowInfo(
                            "현재 서비스 ID가 이 시트의 배포 기록과 일치하지 않아 제거를 중단했습니다.",
                            "Remove Swarm Stack");
                        return;
                    }
                    if (!_window._dialogService.ShowConfirm(
                            $"Swarm Stack '{stackName}'의 서비스 {existingServiceIds.Length}개를 Docker에서 제거하시겠습니까?\n" +
                            "시트와 YAML은 오프라인 기록으로 유지됩니다.",
                            "Remove Swarm Stack"))
                        return;

                    using CancellationTokenSource operation = CreateOperationCancellation();
                    SwarmStackCommandResult result = await _deploymentService.RemoveAsync(
                        stackName,
                        sheet.Profile,
                        existingServiceIds,
                        operation.Token);
                    if (!result.Success)
                    {
                        state.DeployState = SwarmStackDeployState.Error;
                        state.LastError = string.IsNullOrWhiteSpace(result.CombinedOutput)
                            ? $"docker stack rm exited with code {result.ExitCode}."
                            : result.CombinedOutput;
                        SwarmStackSheetRegistry.Persist(sheet, state);
                        _window._dialogService.ShowError(state.LastError, "Remove Swarm Stack");
                        return;
                    }

                    SwarmStackSheetSynchronizer.MarkRemoved(sheet, state);
                    state.LastDeployedAt = null;
                    state.DeployedStackName = null;
                    state.DeployedServiceIds = [];
                    state.LastError = string.Empty;
                    if (!string.Equals(state.StackName, stackName, StringComparison.Ordinal))
                    {
                        state.DeployState = SwarmStackDeployState.Draft;
                        state.RuntimeSummary = "Draft saved";
                    }
                    SwarmStackSheetRegistry.Persist(sheet, state);
                    _window.ViewModel.IsModified = true;
                    _window._dialogService.ShowInfo(
                        $"'{stackName}' Stack 제거가 승인되었습니다.",
                        "Remove Swarm Stack");
                }
                catch (OperationCanceledException) when (!_lifetime.IsCancellationRequested)
                {
                    state.DeployState = SwarmStackDeployState.Error;
                    state.LastError = $"Stack 제거가 {OperationTimeout.TotalSeconds:0}초 안에 완료되지 않아 중단되었습니다.";
                    state.RuntimeSummary = "Removal timed out";
                    SwarmStackSheetRegistry.Persist(sheet, state);
                    _window._dialogService.ShowError(state.LastError, "Remove Swarm Stack");
                }
                catch (OperationCanceledException)
                {
                    state.DeployState = SwarmStackDeployState.Error;
                    state.LastError = "Application shutdown canceled the Stack removal.";
                    state.RuntimeSummary = "Removal canceled";
                    SwarmStackSheetRegistry.Persist(sheet, state);
                }
                catch (Exception ex)
                {
                    state.DeployState = SwarmStackDeployState.Error;
                    state.LastError = ex.GetBaseException().Message;
                    SwarmStackSheetRegistry.Persist(sheet, state);
                    _window._dialogService.ShowError(state.LastError, "Remove Swarm Stack");
                }
                finally
                {
                    _window._dialogService.SetBusyCursor(false);
                }
            }

            private async Task RefreshStackAsync(SheetViewModel sheet, bool showResult)
            {
                SwarmStackSheetState state = SwarmStackSheetRegistry.GetOrCreate(sheet);
                try
                {
                    using CancellationTokenSource operation = CreateOperationCancellation();
                    SwarmStackRuntimeSnapshot snapshot = await SwarmStackSheetSynchronizer.SynchronizeAsync(
                        sheet,
                        state,
                        operation.Token);
                    SwarmStackSheetRegistry.Persist(sheet, state);
                    FilterExplorerForStack(sheet, state);
                    if (showResult)
                        _window._dialogService.ShowInfo(snapshot.Summary, $"Stack: {snapshot.StackName}");
                }
                catch (OperationCanceledException) when (!_lifetime.IsCancellationRequested)
                {
                    AppLog.WarningThrottled(
                        $"swarm-stack-refresh-timeout-{state.RuntimeStackName}",
                        $"Swarm stack '{state.RuntimeStackName}' 상태 조회 시간 초과");
                    if (showResult)
                        _window._dialogService.ShowError(
                            $"Stack 상태 조회가 {OperationTimeout.TotalSeconds:0}초 안에 완료되지 않았습니다.",
                            "Refresh Swarm Stack");
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception ex)
                {
                    AppLog.WarningThrottled(
                        $"swarm-stack-refresh-{state.RuntimeStackName}",
                        $"Swarm stack '{state.RuntimeStackName}' 상태 새로 고침 실패",
                        ex);
                    if (showResult)
                        _window._dialogService.ShowError(ex.GetBaseException().Message, "Refresh Swarm Stack");
                }
            }

            private async Task RefreshActiveStackAsync()
            {
                if (_disposed || _refreshing) return;
                SheetViewModel? sheet = _window.ViewModel.ActiveSheet;
                if (!SwarmStackSheetRegistry.IsStackSheet(sheet) || sheet!.IsRuntimeUnavailable) return;

                _refreshing = true;
                try { await RefreshStackAsync(sheet, showResult: false); }
                finally { _refreshing = false; }
            }

            private void Explorer_PropertyChanged(object? sender, PropertyChangedEventArgs e)
            {
                if (e.PropertyName != nameof(ResourceExplorerViewModel.LastSyncTime)) return;
                string status = _window.ViewModel.Explorer.LastSyncTime;
                if (!status.StartsWith("Last updated:", StringComparison.OrdinalIgnoreCase) &&
                    !status.StartsWith("Partial sync:", StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }
                _ = RefreshActiveStackAsync();
            }

            private void SheetManager_PropertyChanged(object? sender, PropertyChangedEventArgs e)
            {
                if (e.PropertyName == nameof(SheetManagerViewModel.ActiveSheet))
                    _ = RefreshActiveStackAsync();
            }

            private void FilterExplorerForStack(SheetViewModel sheet, SwarmStackSheetState state)
            {
                if (!ReferenceEquals(sheet, _window.ViewModel.ActiveSheet)) return;
                string? stackName = state.LastDeployedAt.HasValue ? state.RuntimeStackName : null;
                for (int index = _window.ViewModel.Explorer.ExistingContainers.Count - 1; index >= 0; index--)
                {
                    DockerContainer service = _window.ViewModel.Explorer.ExistingContainers[index];
                    if (stackName == null || !service.IsSwarmService ||
                        !string.Equals(service.ComposeProjectName, stackName, StringComparison.OrdinalIgnoreCase))
                    {
                        _window.ViewModel.Explorer.ExistingContainers.RemoveAt(index);
                    }
                }
            }

            private static string[] GetReservedStackNames(
                ConnectionWorkspaceViewModel workspace,
                SheetViewModel? excludedSheet = null) =>
                workspace.Sheets
                    .Where(sheet => !ReferenceEquals(sheet, excludedSheet))
                    .Where(SwarmStackSheetRegistry.IsStackSheet)
                    .Select(sheet => SwarmStackSheetRegistry.GetOrCreate(sheet).RuntimeStackName)
                    .Where(name => !string.IsNullOrWhiteSpace(name))
                    .ToArray();

            private CancellationTokenSource CreateOperationCancellation()
            {
                var operation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
                operation.CancelAfter(OperationTimeout);
                return operation;
            }

            private static void ApplyOptions(
                SheetViewModel sheet,
                SwarmStackSheetState state,
                SwarmStackDeploymentOptions options)
            {
                if (state.LastDeployedAt.HasValue)
                    state.DeployedStackName ??= state.StackName;
                state.StackName = options.StackName;
                state.SourcePath = options.SourcePath;
                state.Yaml = options.Yaml;
                state.Prune = options.Prune;
                state.WithRegistryAuth = options.WithRegistryAuth;
                sheet.Title = state.RuntimeStackName;
            }

            private void Window_Closed(object? sender, EventArgs e) => Dispose();

            public void Dispose()
            {
                if (_disposed) return;
                _disposed = true;
                _lifetime.Dispose();
            }
        }
    }
}
