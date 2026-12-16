using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using DockerDiagram.ApplicationServices;
using DockerDiagram.Contracts;
using DockerDiagram.Models;

namespace DockerDiagram.Views
{
    /// <summary>
    /// ViewModel에서 사용하는 메시지, 파일 선택 및 모달 창을 제공합니다.
    /// </summary>
    public class DialogService : IDialogService
    {
        private static StackTemplateDeploymentProgressWindow? _latestStackTemplateLogWindow;
        private readonly Dictionary<object, DockerDiagram.ContainerDetailWindow> _containerDetailWindows =
            new(ReferenceEqualityComparer.Instance);

        public void ShowMessage(string message)
        {
            MessageBox.Show(message);
        }

        public bool ShowConfirm(string message, string title)
        {
            var result = MessageBox.Show(message, title, MessageBoxButton.YesNo, MessageBoxImage.Question);
            return result == MessageBoxResult.Yes;
        }

        public bool ReviewDockerSynchronizationPlan(DiagramSyncPlan plan)
        {
            var window = new DockerSynchronizationReviewWindow(plan);
            Window? owner = Application.Current?.Windows.OfType<Window>().FirstOrDefault(candidate => candidate.IsActive);
            if (owner != null)
                window.Owner = owner;
            return window.ShowDialog() == true;
        }

        public bool ReviewKubernetesManifest(object ownerContext, KubernetesManifestReview review)
        {
            var window = new RawInspectWindow("Kubernetes Manifest 변경 검토", review.Summary,
                "서버 미리 적용 결과", review.HasChanges)
            {
                Owner = ResolveOwner(ownerContext)
            };
            return window.ShowDialog() == true;
        }

        public void ShowInfo(string message, string title)
        {
            MessageBox.Show(message, title, MessageBoxButton.OK, MessageBoxImage.Information);
        }

        public DialogChoice ShowYesNoCancel(string message, string title)
        {
            return MessageBox.Show(message, title, MessageBoxButton.YesNoCancel, MessageBoxImage.Warning) switch
            {
                MessageBoxResult.Yes => DialogChoice.Yes,
                MessageBoxResult.No => DialogChoice.No,
                _ => DialogChoice.Cancel
            };
        }
        public void ShowError(string message, string title)
        {
            MessageBox.Show(message, title, MessageBoxButton.OK, MessageBoxImage.Error);
        }

        public async Task<StackTemplateApplication> RunStackTemplateDeploymentAsync(
            string templateName,
            string projectName,
            Func<
                CancellationToken,
                IProgress<StackTemplateDeploymentProgress>,
                IProgress<StackTemplateDeploymentLogEntry>,
                IProgress<StackTemplateCleanupItemResult>,
                Task<StackTemplateApplication>> operation,
            Action onCanceledByUser,
            CancellationToken lifetimeToken)
        {
            ArgumentNullException.ThrowIfNull(operation);
            if (_latestStackTemplateLogWindow?.IsOperationRunning == true)
            {
                throw new InvalidOperationException("이미 Stack 템플릿 생성 작업이 진행 중입니다.");
            }

            var window = new StackTemplateDeploymentProgressWindow(
                templateName,
                projectName,
                lifetimeToken)
            {
                Owner = Application.Current?.MainWindow
            };
            _latestStackTemplateLogWindow?.ClosePermanently();
            _latestStackTemplateLogWindow = window;

            try
            {
                StackTemplateApplication application = await window.RunAsync(operation);
                window.ShowResolvedProjectName(application.ProjectName);
                return application;
            }
            finally
            {
                if (window.WasCanceledByUser)
                    onCanceledByUser();
            }
        }

        public static bool TryShowLatestStackTemplateLog(Window? owner = null)
        {
            StackTemplateDeploymentProgressWindow? window = _latestStackTemplateLogWindow;
            if (window == null)
                return false;

            if (owner != null && window.Owner == null)
                window.Owner = owner;
            if (!window.IsVisible)
                window.Show();
            window.WindowState = WindowState.Normal;
            window.ShowActivated = true;
            window.Activate();
            return true;
        }

        public static void CloseLatestStackTemplateLog()
        {
            StackTemplateDeploymentProgressWindow? window = _latestStackTemplateLogWindow;
            _latestStackTemplateLogWindow = null;
            window?.ClosePermanently();
        }

        public bool ShowHostKeyConfirm(string host, string fingerprintText)
        {
            string msg = $"처음 접속하는 서버({host})입니다.\n\n서버의 고유 지문(Fingerprint):\n{fingerprintText}\n\n이 서버를 신뢰하고 계속 연결하시겠습니까?";

            var result = MessageBox.Show(msg, "새로운 호스트 키 검증 (보안)", MessageBoxButton.YesNo, MessageBoxImage.Warning);
            return result == MessageBoxResult.Yes;
        }

        public string? ShowOpenFileDialog(string filter, string title, string? fileName = null)
        {
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Filter = filter,
                Title = title,
                FileName = fileName ?? string.Empty
            };
            return dlg.ShowDialog() == true ? dlg.FileName : null;
        }

        public string? ShowOpenFolderDialog(string title, string? initialDirectory = null)
        {
            var dlg = new Microsoft.Win32.OpenFolderDialog
            {
                Title = title,
                InitialDirectory = System.IO.Directory.Exists(initialDirectory) ? initialDirectory : string.Empty
            };
            return dlg.ShowDialog() == true ? dlg.FolderName : null;
        }

        public string? ShowSaveFileDialog(string filter, string defaultExt, string defaultFileName, string title)
        {
            var dlg = new Microsoft.Win32.SaveFileDialog
            {
                Filter = filter,
                DefaultExt = defaultExt,
                FileName = defaultFileName,
                Title = title
            };
            return dlg.ShowDialog() == true ? dlg.FileName : null;
        }

        public bool TryShowPruneOptionsDialog(out DockerPruneOptions options)
        {
            var dlg = new DockerDiagram.Views.PruneDialog
            {
                Owner = Application.Current.MainWindow
            };

            if (dlg.ShowDialog() == true)
            {
                options = dlg.PruneOptions;
                return true;
            }

            options = new DockerPruneOptions();
            return false;
        }

        public void ShowPruneResult(
            DockerPruneResult result,
            string operationName,
            IReadOnlyList<string>? failures = null)
        {
            ArgumentNullException.ThrowIfNull(result);

            var dialog = new PruneResultDialog(result, operationName, failures)
            {
                Owner = Application.Current?.MainWindow
            };
            dialog.ShowDialog();
        }

        public void ShowResidualCleanupDialog(
            ResidualCleanupOperation operation,
            ConnectionProfile connectionProfile,
            IDockerService dockerService,
            IResidualResourceCleanupService cleanupService)
        {
            ArgumentNullException.ThrowIfNull(operation);
            ArgumentNullException.ThrowIfNull(connectionProfile);
            ArgumentNullException.ThrowIfNull(dockerService);
            ArgumentNullException.ThrowIfNull(cleanupService);

            var dialog = new ResidualResourceCleanupDialog(
                this,
                operation,
                connectionProfile,
                dockerService,
                cleanupService)
            {
                Owner = Application.Current?.Windows
                    .OfType<Window>()
                    .FirstOrDefault(window => window.IsActive) ?? Application.Current?.MainWindow
            };
            dialog.ShowDialog();
        }

        public bool TryShowVolumeOptionsDialog(VolumeCreateOptions initialOptions, out VolumeCreateOptions options)
        {
            var dlg = new DockerDiagram.Views.VolumeDialog(this, initialOptions)
            {
                Owner = Application.Current.MainWindow
            };

            if (dlg.ShowDialog() == true)
            {
                options = dlg.CreateOptions;
                return true;
            }

            options = initialOptions;
            return false;
        }

        public bool TryShowSwarmPublishedPortDialog(
            SwarmPublishedPortOptions initialOptions,
            out SwarmPublishedPortOptions options)
        {
            var dialog = new DockerDiagram.Views.SwarmPublishedPortDialog(this, initialOptions)
            {
                Owner = Application.Current.MainWindow
            };

            if (dialog.ShowDialog() == true)
            {
                options = dialog.Options;
                return true;
            }

            options = initialOptions;
            return false;
        }

        public bool TryShowSwarmResourceReferenceDialog(
            SwarmDataResourceKind kind,
            string resourceName,
            SwarmResourceTargetOptions initialOptions,
            out SwarmResourceTargetOptions options)
        {
            var dialog = new DockerDiagram.Views.SwarmResourceReferenceDialog(
                kind,
                resourceName,
                initialOptions)
            {
                Owner = Application.Current.MainWindow
            };

            if (dialog.ShowDialog() == true)
            {
                options = dialog.Options;
                return true;
            }

            options = initialOptions;
            return false;
        }

        public void ShowContainerDetail(object dataContext)
        {
            if (_containerDetailWindows.TryGetValue(dataContext, out var existingWindow))
            {
                if (existingWindow.WindowState == WindowState.Minimized)
                    existingWindow.WindowState = WindowState.Normal;

                existingWindow.Activate();
                return;
            }

            var window = new DockerDiagram.ContainerDetailWindow(this)
            {
                DataContext = dataContext,
                Owner = Application.Current.MainWindow
            };
            _containerDetailWindows[dataContext] = window;
            window.Closed += (_, _) =>
            {
                if (_containerDetailWindows.TryGetValue(dataContext, out var registeredWindow) &&
                    ReferenceEquals(registeredWindow, window))
                {
                    _containerDetailWindows.Remove(dataContext);
                }
            };

            try
            {
                ShowOwnedModeless(window);
            }
            catch
            {
                _containerDetailWindows.Remove(dataContext);
                throw;
            }
        }
        public bool TryShowContainerRenameDialog(object ownerContext, string currentName, out string newName)
        {
            var window = new DockerDiagram.Views.ContainerRenameWindow(this, currentName)
            {
                Owner = ResolveOwner(ownerContext)
            };

            if (window.ShowDialog() == true)
            {
                newName = window.NewName;
                return true;
            }

            newName = currentName;
            return false;
        }

        public void ShowContainerExecDialog(
            object ownerContext,
            string containerName,
            string containerId,
            Func<string, Task<ExecCommandResult>> executeCommand)
        {
            var window = new DockerDiagram.Views.ContainerExecWindow(
                containerName,
                containerId,
                executeCommand)
            {
                Owner = ResolveOwner(ownerContext)
            };
            window.ShowDialog();
        }

        public bool TryShowContainerCommitDialog(
            object ownerContext,
            string containerName,
            out string repository,
            out string imageTag,
            out string message,
            out string author,
            out bool pause)
        {
            var window = new DockerDiagram.Views.ContainerCommitWindow(this, containerName)
            {
                Owner = ResolveOwner(ownerContext)
            };

            if (window.ShowDialog() == true)
            {
                repository = window.Repository;
                imageTag = window.ImageTag;
                message = window.Message;
                author = window.Author;
                pause = window.Pause;
                return true;
            }

            repository = string.Empty;
            imageTag = string.Empty;
            message = string.Empty;
            author = string.Empty;
            pause = false;
            return false;
        }

        public void ShowRawInspectDialog(object ownerContext, string inspectTitle, string json)
        {
            var window = new DockerDiagram.Views.RawInspectWindow(inspectTitle, json)
            {
                Owner = ResolveOwner(ownerContext)
            };
            window.ShowDialog();
        }

        private Window? ResolveOwner(object ownerContext)
        {
            if (_containerDetailWindows.TryGetValue(ownerContext, out var detailWindow))
                return detailWindow;

            return Application.Current?.MainWindow;
        }

        public void ShowVolumeDetail(object dataContext)
        {
            var window = new DockerDiagram.Views.VolumeDetailWindow
            {
                DataContext = dataContext,
                Owner = Application.Current.MainWindow
            };
            ShowOwnedModeless(window);
        }

        /// <summary>
        /// 소유 관계와 비모달 동작은 유지하면서, 사용자가 활성 서브 창을 닫았을 때만
        /// 소유 창을 다시 활성화합니다. 백그라운드에서 닫힌 창은 포커스를 빼앗지 않습니다.
        /// </summary>
        private static void ShowOwnedModeless(Window window)
        {
            ArgumentNullException.ThrowIfNull(window);

            Window? owner = window.Owner;
            bool restoreOwnerActivation = false;
            window.Closing += (_, _) => restoreOwnerActivation = window.IsActive;
            window.Closed += (_, _) =>
            {
                if (!restoreOwnerActivation || owner == null)
                    return;

                owner.Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (owner.IsLoaded && owner.IsVisible &&
                        owner.WindowState != WindowState.Minimized)
                    {
                        owner.Activate();
                    }
                }));
            };

            window.Show();
        }

        public bool TryShowMountDialog(out string mountPath, out string owner)
        {
            var dlg = new DockerDiagram.Views.MountDialog(this)
            {
                Owner = Application.Current.MainWindow
            };

            if (dlg.ShowDialog() == true)
            {
                mountPath = dlg.MountPath;
                owner = dlg.VolumeOwner;
                return true;
            }

            mountPath = string.Empty;
            owner = string.Empty;
            return false;
        }

        public bool TryShowArrangeDialog(out int columns)
        {
            var dlg = new DockerDiagram.Views.ArrangeDialog(this)
            {
                Owner = Application.Current.MainWindow
            };

            if (dlg.ShowDialog() == true)
            {
                columns = dlg.Columns;
                return true;
            }

            columns = 0;
            return false;
        }

        public bool TryShowComposeLayoutDialog(ComposeLayoutOptions initialOptions, out ComposeLayoutOptions options)
        {
            var dialog = new DockerDiagram.Views.ComposeLayoutDialog(initialOptions)
            {
                Owner = Application.Current.MainWindow
            };

            if (dialog.ShowDialog() == true)
            {
                options = dialog.Options;
                return true;
            }

            options = initialOptions;
            return false;
        }

        public bool TryShowImageTagDialog(
            string sourceImage,
            string repository,
            string tag,
            out string newRepository,
            out string newTag,
            out bool force)
        {
            var window = new DockerDiagram.Views.ImageTagWindow(this, sourceImage, repository, tag)
            {
                Owner = Application.Current.MainWindow
            };

            if (window.ShowDialog() == true)
            {
                newRepository = window.Repository;
                newTag = window.ImageTag;
                force = window.Force;
                return true;
            }

            newRepository = repository;
            newTag = tag;
            force = false;
            return false;
        }

        public bool TryShowImagePushDialog(
            string repository,
            string tag,
            out string newRepository,
            out string newTag,
            out string username,
            out string password,
            out string serverAddress)
        {
            var window = new DockerDiagram.Views.ImagePushWindow(this, repository, tag)
            {
                Owner = Application.Current.MainWindow
            };

            if (window.ShowDialog() == true)
            {
                newRepository = window.Repository;
                newTag = window.ImageTag;
                username = window.Username;
                password = window.Password;
                serverAddress = window.ServerAddress;
                return true;
            }

            newRepository = repository;
            newTag = tag;
            username = string.Empty;
            password = string.Empty;
            serverAddress = string.Empty;
            return false;
        }

        public bool TryShowKubernetesPortForwardDialog(
            string kind,
            string target,
            int defaultLocalPort,
            int defaultRemotePort,
            out int localPort,
            out int remotePort)
        {
            var window = new DockerDiagram.Views.KubernetesPortForwardDialog(kind, target, defaultLocalPort, defaultRemotePort)
            {
                Owner = Application.Current.MainWindow
            };

            if (window.ShowDialog() == true)
            {
                localPort = window.LocalPort;
                remotePort = window.RemotePort;
                return true;
            }

            localPort = defaultLocalPort;
            remotePort = defaultRemotePort;
            return false;
        }
        public void SetClipboardText(string text)
        {
            ArgumentNullException.ThrowIfNull(text);
            RunOnUiThread(() => Clipboard.SetText(text));
        }

        public void SetBusyCursor(bool isBusy)
        {
            RunOnUiThread(() => Mouse.OverrideCursor = isBusy ? Cursors.Wait : null);
        }

        public async Task InvokeOnUiThreadAsync(Action action)
        {
            ArgumentNullException.ThrowIfNull(action);
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher == null || dispatcher.CheckAccess())
            {
                action();
                return;
            }

            await dispatcher.InvokeAsync(action).Task;
        }

        public async Task<T> InvokeOnUiThreadAsync<T>(Func<T> action)
        {
            ArgumentNullException.ThrowIfNull(action);
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher == null || dispatcher.CheckAccess()) return action();
            return await dispatcher.InvokeAsync(action).Task;
        }

        public void BeginInvokeOnUiThread(Action action)
        {
            ArgumentNullException.ThrowIfNull(action);
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher == null || dispatcher.CheckAccess())
            {
                action();
                return;
            }

            dispatcher.BeginInvoke(action);
        }

        private static void RunOnUiThread(Action action)
        {
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher == null || dispatcher.CheckAccess())
            {
                action();
                return;
            }

            dispatcher.Invoke(action);
        }
    }
}
