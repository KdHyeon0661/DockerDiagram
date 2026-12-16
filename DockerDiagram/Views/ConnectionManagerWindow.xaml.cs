using System;
using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using DockerDiagram.Contracts;
using DockerDiagram.Infrastructure;
using DockerDiagram.Models;
using DockerDiagram.ViewModels;

namespace DockerDiagram.Views
{
    public partial class ConnectionManagerWindow : Window
    {
        private readonly MainViewModel _mainVm;
        private readonly IDialogService _dialogService;
        private readonly DockerContextService _dockerContextService = new();
        private readonly ObservableCollection<DockerContextInfo> _dockerContexts = [];

        public ConnectionManagerWindow(MainViewModel mainVm, IDialogService dialogService)
        {
            InitializeComponent();
            _mainVm = mainVm;
            _dialogService = dialogService;
            ConnectionGrid.ItemsSource = _mainVm.Workspaces;
            ConnectionGrid.SelectedItem = _mainVm.SheetManager.ActiveWorkspace;
            DockerContextGrid.ItemsSource = _dockerContexts;
            SyncNameBox();
            Loaded += async (_, _) => await RefreshDockerContextsAsync();
        }

        private ConnectionWorkspaceViewModel? SelectedWorkspace => ConnectionGrid.SelectedItem as ConnectionWorkspaceViewModel;
        private DockerContextInfo? SelectedContext => DockerContextGrid.SelectedItem as DockerContextInfo;

        private void ConnectionGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            SyncNameBox();
        }

        private void Rename_Click(object sender, RoutedEventArgs e)
        {
            var workspace = SelectedWorkspace;
            if (workspace == null) return;

            string newName = txtConnectionName.Text.Trim();
            if (string.IsNullOrWhiteSpace(newName)) return;

            _mainVm.SheetManager.RenameWorkspace(workspace, newName);
            ConnectionGrid.Items.Refresh();
        }

        private async void ReconnectWorkspace_Click(object sender, RoutedEventArgs e)
        {
            if (SelectedWorkspace is not { CanReconnect: true } workspace)
                return;

            if (workspace.RequiresSshConnection)
            {
                var dialog = new SshConnectionDialog(_mainVm, _dialogService, workspace) { Owner = this };
                dialog.ShowDialog();
                SyncNameBox();
                return;
            }

            ConnectionProfile target = workspace.Profile.CopyForRuntime(workspace.Profile.ProfileId, workspace.RuntimeKind);
            target.RequiresRuntimeAttachment = false;
            if (target.Type == EndpointType.DockerContext && target.DockerTlsEnabled)
            {
                string? folder = _dialogService.ShowOpenFolderDialog("Docker TLS 인증서 폴더 선택 (cert.pem, key.pem, ca.pem)");
                if (string.IsNullOrWhiteSpace(folder)) return;

                target.DockerTlsCertPath = System.IO.Path.Combine(folder, "cert.pem");
                target.DockerTlsKeyPath = System.IO.Path.Combine(folder, "key.pem");
                string caPath = System.IO.Path.Combine(folder, "ca.pem");
                target.DockerTlsCaPath = System.IO.File.Exists(caPath) ? caPath : null;
                target.DockerContextName = null;
            }
            else if (target.Type == EndpointType.DockerContext)
            {
                // API와 CLI 모두 저장된 주소에서 확인한 같은 Docker를 사용합니다.
                target.DockerContextName = null;
            }

            if (!_dialogService.ShowConfirm(
                    $"'{workspace.DisplayName}' 워크스페이스를 {target.DockerEndpoint ?? "로컬 Docker"}에 연결하시겠습니까?",
                    "Docker 연결 확인"))
                return;

            try
            {
                using var verified = new DockerApiService(target);
                await verified.VerifyConnectionAsync(_mainVm.LifetimeToken);
                _mainVm.SheetManager.BindRestoredDockerConnection(workspace, verified);
                await _mainVm.RefreshRuntimeResourcesAsync();
            }
            catch (Exception ex)
            {
                _dialogService.ShowError($"Docker에 다시 연결하지 못했습니다.\n{ex.GetBaseException().Message}", "연결 실패");
            }
        }

        private void Remove_Click(object sender, RoutedEventArgs e)
        {
            var workspace = SelectedWorkspace;
            if (workspace == null) return;

            if (workspace.Profile.Type == EndpointType.Local)
            {
                _dialogService.ShowMessage("Local PC 연결은 삭제할 수 없습니다.");
                return;
            }

            if (!_dialogService.ShowConfirm($"'{workspace.DisplayName}' 연결을 삭제하시겠습니까?\n이 연결 안의 시트도 목록에서 제거됩니다.", "연결 삭제"))
                return;

            if (_mainVm.SheetManager.RemoveWorkspace(workspace))
            {
                ConnectionGrid.Items.Refresh();
                ConnectionGrid.SelectedItem = _mainVm.SheetManager.ActiveWorkspace;
                SyncNameBox();
            }
        }

        private void Close_Click(object sender, RoutedEventArgs e)
        {
            Close();
        }

        private async void RefreshContexts_Click(object sender, RoutedEventArgs e)
        {
            await RefreshDockerContextsAsync();
        }

        private async void UseContext_Click(object sender, RoutedEventArgs e)
        {
            var context = SelectedContext;
            if (context == null)
            {
                _dialogService.ShowInfo("사용할 Docker context를 선택해 주세요.", "Docker Context");
                return;
            }

            try
            {
                await DockerContextService.UseContextAsync(context.Name);
                await RefreshDockerContextsAsync();
                _dialogService.ShowInfo($"현재 Docker context를 '{context.Name}'(으)로 변경했습니다.", "Docker Context");
            }
            catch (System.Exception ex)
            {
                _dialogService.ShowError($"Docker context 변경 실패:\n{ex.Message}", "Docker Context");
            }
        }

        private async void CreateContext_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new DockerContextCreateDialog(_dialogService) { Owner = this };
            if (dialog.ShowDialog() != true) return;

            try
            {
                await DockerContextService.CreateContextAsync(dialog.ContextName, dialog.DockerEndpoint);
                await RefreshDockerContextsAsync();
                _dialogService.ShowInfo($"Docker context '{dialog.ContextName}'을(를) 생성했습니다.", "Docker Context");
            }
            catch (System.Exception ex)
            {
                _dialogService.ShowError($"Docker context 생성 실패:\n{ex.Message}", "Docker Context");
            }
        }

        private async void RemoveContext_Click(object sender, RoutedEventArgs e)
        {
            var context = SelectedContext;
            if (context == null)
            {
                _dialogService.ShowInfo("삭제할 Docker context를 선택해 주세요.", "Docker Context");
                return;
            }

            if (context.IsDefault)
            {
                _dialogService.ShowInfo("default context는 삭제할 수 없습니다.", "Docker Context");
                return;
            }

            if (context.IsCurrent)
            {
                _dialogService.ShowInfo("현재 사용 중인 context는 삭제할 수 없습니다. 다른 context로 Use 한 뒤 삭제해 주세요.", "Docker Context");
                return;
            }

            if (!_dialogService.ShowConfirm($"Docker context '{context.Name}'을(를) 삭제하시겠습니까?", "Docker Context"))
            {
                return;
            }

            try
            {
                await DockerContextService.RemoveContextAsync(context.Name);
                await RefreshDockerContextsAsync();
                _dialogService.ShowInfo($"Docker context '{context.Name}'을(를) 삭제했습니다.", "Docker Context");
            }
            catch (System.Exception ex)
            {
                _dialogService.ShowError($"Docker context 삭제 실패:\n{ex.Message}", "Docker Context");
            }
        }

        private async void OpenContextWorkspace_Click(object sender, RoutedEventArgs e) =>
            await OpenContextWorkspaceAsync(null);

        private async void AttachContextWorkspace_Click(object sender, RoutedEventArgs e)
        {
            if (SelectedWorkspace is { CanAttachDockerContext: true } workspace)
                await OpenContextWorkspaceAsync(workspace);
        }

        private async System.Threading.Tasks.Task OpenContextWorkspaceAsync(ConnectionWorkspaceViewModel? workspace)
        {
            var context = SelectedContext;
            if (context == null)
            {
                _dialogService.ShowInfo("워크스페이스로 열 Docker context를 선택해 주세요.", "Docker Context");
                return;
            }

            if (string.IsNullOrWhiteSpace(context.DockerEndpoint))
            {
                _dialogService.ShowInfo("선택한 context에 Docker endpoint 정보가 없습니다.", "Docker Context");
                return;
            }

            ConnectionProfile? profile = null;
            IDockerService? service = null;
            bool connectionHandled = false;

            try
            {
                DockerContextStatusText.Text = $"{context.Name} 작업 공간을 여는 중...";
                profile = await CreateProfileFromContextAsync(context);
                if (workspace != null)
                {
                    if (profile.Type != EndpointType.DockerContext)
                        throw new InvalidOperationException("SSH 연결은 앱 연결 탭에서 직접 다시 연결해 주세요.");
                    if (!_dialogService.ShowConfirm(
                            $"'{workspace.DisplayName}' 워크스페이스를 '{context.Name}'의 Docker에 연결하시겠습니까?\n{profile.DockerEndpoint}",
                            "Docker 연결 확인"))
                        return;
                    profile.RuntimeKind = workspace.RuntimeKind;
                }

                service = _mainVm.DockerServiceFactory.Create(profile);

                if (!await service.PingAsync())
                {
                    _dialogService.ShowError($"'{context.Name}' context의 Docker 엔진에 연결할 수 없습니다.", "Docker Context");
                    return;
                }

                if (workspace != null)
                {
                    if (service is not DockerApiService verified)
                        throw new InvalidOperationException("Docker 연결을 작업 공간에 인계받을 수 없습니다.");
                    _mainVm.SheetManager.BindRestoredDockerConnection(workspace, verified);
                    connectionHandled = true;
                    if (!_mainVm.DockerServiceFactory.Release(verified))
                        verified.Dispose();
                }
                else
                {
                    _mainVm.SheetManager.AddWorkspace(profile, service, activate: true, createInitialSheet: true);
                    connectionHandled = true;
                }
                ConnectionGrid.Items.Refresh();
                DockerContextStatusText.Text = $"작업 공간을 열었습니다: {context.Name}";
                _dialogService.ShowInfo($"'{context.Name}' context를 앱 워크스페이스로 열었습니다.", "Docker Context");
            }
            catch (Exception ex)
            {
                DockerContextStatusText.Text = "작업 공간 열기에 실패했습니다.";
                _dialogService.ShowError($"Docker context 워크스페이스 열기 실패:\n{ex.Message}", "Docker Context");
            }
            finally
            {
                if (!connectionHandled && profile != null)
                {
                    CleanupFailedContextService(profile, service);
                }
            }
        }

        private async System.Threading.Tasks.Task RefreshDockerContextsAsync()
        {
            try
            {
                DockerContextStatusText.Text = "Docker Context 목록을 불러오는 중...";
                var contexts = await DockerContextService.ListContextsAsync();

                _dockerContexts.Clear();
                foreach (var context in contexts)
                {
                    _dockerContexts.Add(context);
                }

                DockerContextStatusText.Text = $"Docker Context {_dockerContexts.Count}개를 불러왔습니다.";
            }
            catch (System.Exception ex)
            {
                _dockerContexts.Clear();
                DockerContextStatusText.Text = "Docker Context 목록을 불러오지 못했습니다.";
                _dialogService.ShowError($"Docker context 목록 조회 실패:\n{ex.Message}", "Docker Context");
            }
        }

        private async System.Threading.Tasks.Task<ConnectionProfile> CreateProfileFromContextAsync(DockerContextInfo context)
        {
            context = await DockerContextService.InspectContextAsync(context.Name);
            var endpoint = context.DockerEndpoint.Trim();
            if (string.IsNullOrWhiteSpace(endpoint))
                throw new InvalidOperationException($"'{context.Name}' context에 Docker endpoint가 없습니다.");
            var endpointUri = new Uri(endpoint);

            if (endpointUri.Scheme.Equals("ssh", StringComparison.OrdinalIgnoreCase))
            {
                var keyPath = _dialogService.ShowOpenFileDialog(
                    "OpenSSH Key Files (*.pem;*.key)|*.pem;*.key|All Files (*.*)|*.*",
                    $"SSH key for Docker context '{context.Name}'");

                if (string.IsNullOrWhiteSpace(keyPath))
                {
                    throw new InvalidOperationException("SSH key file selection was cancelled.");
                }

                var (host, sshPort, username) = await SshTunnelManager.ResolveContextTargetAsync(
                    endpointUri, _mainVm.LifetimeToken);
                var remoteSocketPath = endpointUri.AbsolutePath.Length > 1
                    ? Uri.UnescapeDataString(endpointUri.AbsolutePath)
                    : SshTunnelManager.DefaultRemoteDockerSocketPath;
                remoteSocketPath = SshTunnelManager.NormalizeRemoteDockerSocketPath(remoteSocketPath);
                var tunnel = await SshTunnelManager.GetOrStartTunnelAsync(
                    host, sshPort, username, keyPath, remoteSocketPath, _dialogService, _mainVm.LifetimeToken);

                return new ConnectionProfile
                {
                    Name = $"Context: {context.Name}",
                    Type = EndpointType.SshRemote,
                    HostIp = host,
                    SshUsername = username,
                    SshPort = sshPort,
                    SshTunnel = tunnel,
                    SshKeyFilePath = keyPath,
                    RemoteDockerSocketPath = remoteSocketPath
                };
            }

            if (endpointUri.Scheme.Equals("npipe", StringComparison.OrdinalIgnoreCase) ||
                endpointUri.Scheme.Equals("unix", StringComparison.OrdinalIgnoreCase) ||
                endpointUri.Scheme.Equals("tcp", StringComparison.OrdinalIgnoreCase) ||
                endpointUri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase) ||
                endpointUri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase))
            {
                return new ConnectionProfile
                {
                    Name = $"Context: {context.Name}",
                    Type = EndpointType.DockerContext,
                    DockerContextName = context.Name,
                    DockerEndpoint = endpoint,
                    DockerTlsEnabled = context.TlsEnabled,
                    DockerTlsSkipVerify = context.TlsSkipVerify,
                    DockerTlsCaPath = DockerContextService.ResolveTlsFilePath(context, "ca.pem"),
                    DockerTlsCertPath = DockerContextService.ResolveTlsFilePath(context, "cert.pem"),
                    DockerTlsKeyPath = DockerContextService.ResolveTlsFilePath(context, "key.pem")
                };
            }

            throw new NotSupportedException($"지원하지 않는 Docker context endpoint입니다: {endpointUri.Scheme}");
        }

        private void CleanupFailedContextService(ConnectionProfile profile, IDockerService? service)
        {
            try
            {
                if (service != null && !_mainVm.DockerServiceFactory.Release(service))
                    service.Dispose();
            }
            finally
            {
                profile.SshTunnel?.Dispose();
            }
        }

        private void SyncNameBox()
        {
            txtConnectionName.Text = SelectedWorkspace?.DisplayName ?? "";
        }
    }
}
