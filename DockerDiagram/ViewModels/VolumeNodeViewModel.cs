using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Input;
using DockerDiagram.ApplicationServices;
using DockerDiagram.Common;
using DockerDiagram.Contracts;
using DockerDiagram.Infrastructure;
using DockerDiagram.Models;

namespace DockerDiagram.ViewModels
{
    /// <summary>
    /// 볼륨 메타데이터, 사용 현황, 백업·복원 및 재생성 작업을 관리합니다.
    /// </summary>
    public sealed class VolumeNodeViewModel : ViewModelBase
    {
        private const int SidebarUsageLimit = 3;
        private readonly NodeViewModel _node;
        private readonly IVolumeService _volumeService;
        private readonly IDialogService _dialogService;
        private string _dockerVolumeName = string.Empty;
        private bool _external;
        private Dictionary<string, string> _labels = [];
        private Dictionary<string, string> _driverOptions = [];
        private string _labelsText = "없음";
        private string _driverOptionsText = "없음";
        private string _scope = "확인 불가";
        private string _driverStatusText = string.Empty;
        private bool _hasDriverStatus;
        private bool _usageLoadFailed;
        private string _sizeText = "Unknown";
        private long _refCount;
        private int _usedContainerCount;

        public VolumeNodeViewModel(
            NodeViewModel node,
            IVolumeService volumeService,
            IDialogService dialogService)
        {
            _node = node;
            _volumeService = volumeService;
            _dialogService = dialogService;

            BackupCommand = new AsyncRelayCommand(
                ExecuteBackupAsync,
                _ => _node.Type == NodeType.Volume && !_node.IsDraft && _node.IsDockerConnected);
            RestoreCommand = new AsyncRelayCommand(
                ExecuteRestoreAsync,
                _ => _node.Type == NodeType.Volume && !_node.IsDraft && _node.IsDockerConnected &&
                    !string.IsNullOrWhiteSpace(_node.VolumeRuntimeVersion));
            RecreateCommand = new AsyncRelayCommand(ExecuteRecreateAsync, _ => _node.Type == NodeType.Volume);
            OpenDetailCommand = new AsyncRelayCommand(OpenDetailAsync, _ => _node.Type == NodeType.Volume && _node.IsDockerConnected);
            CopyNameCommand = new RelayCommand(_ => CopyVolumeName(), _ => _node.Type == NodeType.Volume);
        }

        public ICommand BackupCommand { get; }
        public ICommand RestoreCommand { get; }
        public ICommand RecreateCommand { get; }
        public ICommand OpenDetailCommand { get; }
        public ICommand CopyNameCommand { get; }

        internal void RaiseCommandStates()
        {
            (BackupCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
            (RestoreCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
            (RecreateCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
            (OpenDetailCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
            (CopyNameCommand as RelayCommand)?.RaiseCanExecuteChanged();
        }

        public string DockerVolumeName
        {
            get => _dockerVolumeName;
            set
            {
                if (SetProperty(ref _dockerVolumeName, value))
                    OnPropertyChanged(nameof(EffectiveVolumeName));
            }
        }

        public bool External
        {
            get => _external;
            set
            {
                if (SetProperty(ref _external, value))
                {
                    OnPropertyChanged(nameof(ExternalText));
                    OnPropertyChanged(nameof(ManagementText));
                }
            }
        }

        public string ExternalText => External ? "Yes" : "No";
        public string ManagementText => External ? "기존/외부 참조" : "앱에서 생성";

        public Dictionary<string, string> Labels
        {
            get => _labels;
            set
            {
                if (SetProperty(ref _labels, value ?? []))
                    LabelsText = FormatVolumeLabels(_labels);
            }
        }

        public Dictionary<string, string> DriverOptions
        {
            get => _driverOptions;
            set
            {
                if (SetProperty(ref _driverOptions, value ?? []))
                    DriverOptionsText = FormatKeyValueMap(_driverOptions);
            }
        }

        public string LabelsText
        {
            get => _labelsText;
            private set => SetProperty(ref _labelsText, value);
        }

        public string DriverOptionsText
        {
            get => _driverOptionsText;
            private set => SetProperty(ref _driverOptionsText, value);
        }

        public string Scope
        {
            get => _scope;
            private set
            {
                if (SetProperty(ref _scope, value))
                    OnPropertyChanged(nameof(ShowScopeInSidebar));
            }
        }

        public bool ShowScopeInSidebar =>
            !string.IsNullOrWhiteSpace(Scope) &&
            !string.Equals(Scope, "local", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(Scope, "확인 불가", StringComparison.OrdinalIgnoreCase);

        public string DriverStatusText
        {
            get => _driverStatusText;
            private set => SetProperty(ref _driverStatusText, value);
        }

        public bool HasDriverStatus
        {
            get => _hasDriverStatus;
            private set => SetProperty(ref _hasDriverStatus, value);
        }

        public bool UsageLoadFailed
        {
            get => _usageLoadFailed;
            private set
            {
                if (SetProperty(ref _usageLoadFailed, value))
                    OnPropertyChanged(nameof(UsedContainerCountText));
            }
        }

        public string SizeText
        {
            get => _sizeText;
            private set
            {
                if (SetProperty(ref _sizeText, value))
                    OnPropertyChanged(nameof(DisplaySizeText));
            }
        }

        public string DisplaySizeText =>
            string.Equals(SizeText, "Unknown", StringComparison.OrdinalIgnoreCase)
                ? "확인 불가"
                : SizeText;

        public long RefCount
        {
            get => _refCount;
            private set => SetProperty(ref _refCount, value);
        }

        public int UsedContainerCount
        {
            get => _usedContainerCount;
            private set
            {
                if (!SetProperty(ref _usedContainerCount, value)) return;

                OnPropertyChanged(nameof(UsedContainerCountText));
                OnPropertyChanged(nameof(HasVolumeUsage));
                OnPropertyChanged(nameof(HasSidebarUsageOverflow));
                OnPropertyChanged(nameof(SidebarUsageOverflowText));
            }
        }

        public string UsedContainerCountText =>
            UsageLoadFailed ? "조회 실패" : $"컨테이너 {UsedContainerCount}개";

        public bool HasVolumeUsage => UsedContainerCount > 0;
        public bool HasSidebarUsageOverflow => UsedContainerCount > SidebarUsageLimit;
        public string SidebarUsageOverflowText => $"외 {Math.Max(0, UsedContainerCount - SidebarUsageLimit)}개";

        public string EffectiveVolumeName =>
            string.IsNullOrWhiteSpace(DockerVolumeName) ? _node.Name : DockerVolumeName;
        private string RuntimeOperationVolumeName => _node.DockerVolumeIdentity;

        public ObservableCollection<string> UsedByContainers { get; } = [];
        public ObservableCollection<VolumeUsageInfo> UsageDetails { get; } = [];
        public IReadOnlyList<VolumeUsageInfo> SidebarUsageDetails
        {
            get
            {
                var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var result = new List<VolumeUsageInfo>(SidebarUsageLimit);
                foreach (VolumeUsageInfo usage in UsageDetails)
                {
                    if (!names.Add(usage.ContainerName)) continue;
                    result.Add(usage);
                    if (result.Count == SidebarUsageLimit) break;
                }
                return result;
            }
        }

        private async Task OpenDetailAsync(object? parameter)
        {
            await _node.RefreshDetailsAsync();

            if (_node.IsDockerConnected)
                _dialogService.ShowVolumeDetail(_node);
        }

        private void CopyVolumeName()
        {
            if (string.IsNullOrWhiteSpace(EffectiveVolumeName)) return;

            _dialogService.SetClipboardText(EffectiveVolumeName);
        }

        public Task RefreshDetailsAsync() => RefreshDetailsAsync(null);

        internal async Task RefreshDetailsAsync(DockerRuntimeInventory? observed)
        {
            var volumeName = RuntimeOperationVolumeName;
            if (string.IsNullOrWhiteSpace(volumeName))
                throw new InvalidOperationException("조회할 Docker 볼륨 이름이 없습니다.");
            SheetViewModel? sheetAtStart = _node.ParentSheet;
            long? revisionAtStart = sheetAtStart?.RuntimeMutationRevision;
            var volume = await _volumeService.InspectVolumeAsync(volumeName);
            if (observed != null &&
                (!ReferenceEquals(_node.ParentSheet, sheetAtStart) || RuntimeOperationVolumeName != volumeName))
                return;
            if (_node.ParentSheet?.RuntimeMutationRevision != revisionAtStart ||
                _node.ParentSheet?.IsRuntimeMutationInProgress == true)
                observed = null;

            string version = DiagramSynchronizationOwnership.CreateVolumeVersion(volume.CreatedAt, volume.Labels);
            if (!string.IsNullOrWhiteSpace(_node.VolumeRuntimeVersion) &&
                !string.Equals(_node.VolumeRuntimeVersion, version, StringComparison.Ordinal))
            {
                _node.SetDockerConnection(false);
                _node.DetailStatus = "같은 이름의 새 볼륨을 찾았습니다. 다시 연결해 주세요.";
                return;
            }

            if (string.IsNullOrWhiteSpace(_node.VolumeRuntimeVersion) &&
                _node.ParentSheet is { } sheet &&
                DiagramSynchronizationOwnership.HasManagedIdentity(volume.Labels, sheet.SheetId, _node.SyncBindingId))
                _node.VolumeRuntimeVersion = version;

            _node.SetDockerConnection(true);
            bool preserveLocalDesign = _node.ParentSheet != null &&
                _node.ResourceOwnership == DiagramResourceOwnership.Managed;
            _node.DetailStatus = preserveLocalDesign &&
                                 _node.ResourceSyncState != DiagramResourceSyncState.Synchronized
                ? "Local changes pending"
                : "Created";
            if (!preserveLocalDesign)
            {
                _node.Driver = volume.Driver;
                Labels = volume.Labels?.ToDictionary(kv => kv.Key, kv => kv.Value ?? string.Empty)
                         ?? [];
                DriverOptions = volume.Options?.ToDictionary(kv => kv.Key, kv => kv.Value ?? string.Empty)
                                ?? [];
            }
            Scope = string.IsNullOrWhiteSpace(volume.Scope) ? "확인 불가" : volume.Scope;
            ApplyDriverStatus(volume.Status);
            _node.CreatedDate = DateTime.TryParse(volume.CreatedAt, out var created)
                ? created.ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture)
                : volume.CreatedAt;

            List<VolumeUsageInfo> usageDetails;
            bool usageLoadFailed = false;
            try
            {
                usageDetails = observed?.GetObservedVolumeUsage(_volumeService, volumeName) ??
                    await _volumeService.GetVolumeUsageDetailsAsync(volumeName);
            }
            catch (Exception ex)
            {
                AppLog.WarningThrottled(
                    $"volume-usage-{volumeName}",
                    $"볼륨 사용 정보 조회 실패: {volumeName}",
                    ex);
                usageDetails = [];
                usageLoadFailed = true;
            }
            UsageLoadFailed = usageLoadFailed;

            string resolvedMountpoint = volume.Mountpoint ?? string.Empty;
            if (string.IsNullOrWhiteSpace(resolvedMountpoint))
            {
                resolvedMountpoint = usageDetails
                    .Select(usage => usage.Source)
                    .FirstOrDefault(source => !string.IsNullOrWhiteSpace(source))
                    ?? string.Empty;
            }
            _node.Mountpoint = resolvedMountpoint;

            var users = usageDetails
                .Select(usage => usage.ContainerName)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            ObservableCollectionUpdates.Update(UsedByContainers, users.Count == 0 ? ["None"] : users);
            bool detailsChanged = ObservableCollectionUpdates.Update(UsageDetails, usageDetails, (left, right) =>
                left.ContainerId == right.ContainerId && left.ContainerName == right.ContainerName &&
                left.Source == right.Source && left.Destination == right.Destination &&
                left.ReadWrite == right.ReadWrite && left.Mode == right.Mode);

            UsedContainerCount = users.Count;
            if (detailsChanged) OnPropertyChanged(nameof(SidebarUsageDetails));

            if (_volumeService is ISystemService systemService)
            {
                try
                {
                    var diskUsage = await systemService.GetSystemDiskUsageAsync();
                    var volumeUsage = diskUsage.Volumes.FirstOrDefault(item =>
                        string.Equals(item.Name, volumeName, StringComparison.Ordinal));
                    SizeText = volumeUsage?.FormattedSize ?? "Unknown";
                    RefCount = Math.Max(volumeUsage?.RefCount ?? 0, users.Count);
                }
                catch (Exception ex)
                {
                    AppLog.WarningThrottled(
                        $"volume-disk-usage-{volumeName}",
                        $"볼륨 디스크 사용량 조회 실패: {volumeName}",
                        ex);
                    SizeText = "Unknown";
                    RefCount = users.Count;
                }
            }
            else
            {
                SizeText = "Unknown";
                RefCount = users.Count;
            }

            _node.StatusColor = "#E67E22";
        }

        public async Task<bool> ReconnectAsync()
        {
            string runtimeIdentity = _node.DockerVolumeIdentity;
            if (string.IsNullOrWhiteSpace(runtimeIdentity))
            {
                _dialogService.ShowInfo(
                    "저장된 Docker ID가 없어 자동으로 연결할 수 없습니다. Docker의 볼륨 상태를 확인한 뒤 시트에 다시 추가해 주세요.",
                    "Reconnect");
                return false;
            }

            var volumes = await _volumeService.GetVolumesAsync();
            var match = volumes.FirstOrDefault(volume =>
                string.Equals(volume.Name, runtimeIdentity, StringComparison.Ordinal));

            if (match == null)
            {
                _dialogService.ShowInfo(
                    $"Docker에서 '{EffectiveVolumeName}' 볼륨을 찾지 못했습니다.",
                    "Reconnect");
                _node.SetDockerConnection(false);
                return false;
            }

            if (string.IsNullOrWhiteSpace(match.RuntimeVersion))
            {
                _dialogService.ShowInfo($"Docker에서 '{match.Name}' 볼륨의 생성 정보를 확인할 수 없습니다.", "볼륨 다시 연결");
                return false;
            }

            if (!string.Equals(_node.VolumeRuntimeVersion, match.RuntimeVersion, StringComparison.Ordinal) &&
                !_dialogService.ShowConfirm($"현재 Docker의 '{match.Name}' 볼륨을 이 노드에 연결할까요?", "볼륨 다시 연결"))
                return false;

            if (_node.ParentSheet == null ||
                _node.ResourceOwnership != DiagramResourceOwnership.Managed)
            {
                DockerVolumeName = match.Name;
            }
            string previousVersion = _node.VolumeRuntimeVersion;
            _node.VolumeRuntimeVersion = match.RuntimeVersion;
            _node.SetDockerConnection(true);
            await _node.RefreshDetailsAsync();
            if (!_node.IsDockerConnected)
            {
                _node.VolumeRuntimeVersion = previousVersion;
                return false;
            }
            _node.NotifyModified();
            return true;
        }

        private async Task ExecuteBackupAsync(object? parameter)
        {
            var backupPath = _dialogService.ShowSaveFileDialog(
                "Tar Archive (*.tar)|*.tar",
                ".tar",
                $"{RuntimeOperationVolumeName}_backup_{DateTime.Now:yyyyMMdd_HHmmss}.tar",
                $"[{RuntimeOperationVolumeName}] 볼륨 백업 저장");
            if (string.IsNullOrWhiteSpace(backupPath)) return;

            _node.DetailStatus = "Backing up...";
            _node.StatusColor = "#007ACC";

            try
            {
                await _volumeService.BackupVolumeAsync(RuntimeOperationVolumeName, backupPath);
                _dialogService.ShowInfo($"볼륨 백업이 완료되었습니다.\n저장 위치: {backupPath}", "백업 성공");
            }
            catch (Exception ex)
            {
                _dialogService.ShowError($"백업 중 오류가 발생했습니다.\n{ex.Message}", "백업 실패");
            }
            finally
            {
                await _node.RefreshDetailsAsync();
            }
        }

        private async Task ExecuteRestoreAsync(object? parameter)
        {
            string volumeName = RuntimeOperationVolumeName;
            string volumeVersion = _node.VolumeRuntimeVersion;
            bool confirm = _dialogService.ShowConfirm(
                $"[{RuntimeOperationVolumeName}] 볼륨에 데이터를 복원하시겠습니까?\n기존 데이터가 덮어씌워질 수 있습니다.",
                "복원 경고");
            if (!confirm) return;

            var backupPath = _dialogService.ShowOpenFileDialog(
                "Tar Archive (*.tar)|*.tar|All Files (*.*)|*.*",
                "복원할 백업 파일(.tar) 선택");
            if (string.IsNullOrWhiteSpace(backupPath)) return;

            _node.DetailStatus = "Restoring...";
            _node.StatusColor = "#E67E22";

            try
            {
                await DiagramSynchronizationOwnership.RequireVolumeVersionAsync(_volumeService, volumeName, volumeVersion);
                await _volumeService.RestoreVolumeAsync(volumeName, backupPath);
                _dialogService.ShowInfo("볼륨 데이터가 성공적으로 복원되었습니다.", "복원 성공");
            }
            catch (Exception ex)
            {
                _dialogService.ShowError($"복원 중 오류가 발생했습니다.\n{ex.Message}", "복원 실패");
            }
            finally
            {
                await _node.RefreshDetailsAsync();
            }
        }

        private async Task ExecuteRecreateAsync(object? parameter)
        {
            var currentOptions = new VolumeCreateOptions
            {
                Name = _node.Name,
                DockerVolumeName = DockerVolumeName,
                Driver = string.IsNullOrWhiteSpace(_node.Driver) || _node.Driver == "-" ? "local" : _node.Driver,
                External = External,
                Labels = new Dictionary<string, string>(Labels),
                DriverOptions = new Dictionary<string, string>(DriverOptions)
            };

            if (!_dialogService.TryShowVolumeOptionsDialog(currentOptions, out var newOptions)) return;

            string oldVolumeName = RuntimeOperationVolumeName;
            string oldVolumeVersion = _node.VolumeRuntimeVersion;
            string newVolumeName = newOptions.EffectiveDockerVolumeName;

            if (_node.ParentSheet?.RuntimeKind is RuntimeKind.DockerEngine or RuntimeKind.DockerSwarm &&
                (_node.ParentSheet.IsRuntimeUnavailable ||
                 _node.IsDraft ||
                 !_node.IsDockerConnected))
            {
                ApplyOptions(newOptions, newVolumeName, newOptions.External);
                _node.Driver = string.IsNullOrWhiteSpace(newOptions.Driver) ? "local" : newOptions.Driver;
                _node.ImageName = _node.Driver;
                _node.DetailStatus = _node.IsDraft ? "Docker 반영 대기" : "로컬 변경 반영 대기";
                _node.NotifyModified();
                _dialogService.ShowInfo(
                    $"볼륨 '{EffectiveVolumeName}'의 변경을 로컬 설계에 저장했습니다. Docker에는 아직 반영하지 않았습니다.",
                    "볼륨 설계 저장");
                return;
            }

            using IDisposable? runtimeMutation = _node.ParentSheet?.BeginRuntimeMutation();
            try
            {
                _dialogService.SetBusyCursor(true);

                if (newOptions.External)
                {
                    var existing = await _volumeService.InspectVolumeAsync(newVolumeName);
                    ApplyOptions(newOptions, newVolumeName, external: true);
                    UpdateRuntimeVolumeIdentity(newVolumeName);
                    _node.VolumeRuntimeVersion = DiagramSynchronizationOwnership.CreateVolumeVersion(existing.CreatedAt, existing.Labels);
                    _node.Driver = string.IsNullOrWhiteSpace(existing.Driver) ? newOptions.Driver : existing.Driver;
                    _node.ImageName = _node.Driver;
                    await _node.RefreshDetailsAsync();
                    return;
                }

                if (string.IsNullOrWhiteSpace(oldVolumeName))
                    throw new InvalidOperationException("재생성할 Docker 볼륨 이름이 없습니다.");
                if (External)
                {
                    _dialogService.ShowError(
                        $"외부 볼륨 '{oldVolumeName}'은(는) 앱이 소유한 볼륨이 아니므로 삭제/재생성하지 않습니다.\n" +
                        "관리형 볼륨으로 바꾸려면 새 볼륨을 별도로 생성한 뒤 데이터를 직접 이전해 주세요.",
                        "Volume Recreate");
                    return;
                }

                var users = await _volumeService.GetContainersUsingVolumeAsync(oldVolumeName);
                if (users.Count > 0)
                {
                    _dialogService.ShowError(
                        $"볼륨 '{oldVolumeName}'은(는) 현재 컨테이너에서 사용 중이라 재생성할 수 없습니다.\n\n" +
                        $"사용 중인 컨테이너:\n{string.Join("\n", users.Select(user => $"- {user}"))}",
                        "Volume Recreate");
                    return;
                }

                if (!_dialogService.ShowConfirm(
                    $"볼륨 '{oldVolumeName}'을(를) 백업한 뒤 새 옵션으로 재생성하시겠습니까?\n\n" +
                    "진행 순서: backup -> remove -> create -> restore",
                    "Volume Recreate"))
                {
                    return;
                }

                string backupPath = Path.Combine(
                    Path.GetTempPath(),
                    $"DockerDiagram_volume_recreate_{Guid.NewGuid():N}.tar");
                bool backupCreated = false;
                bool oldRemoved = false;
                bool newCreated = false;
                string newVolumeVersion = string.Empty;
                bool newVolumeRemoved = false;
                bool recreateSucceeded = false;
                string cleanupOperationId = Guid.NewGuid().ToString("N");
                var creationOptions = CloneForCreation(newOptions);
                creationOptions.Labels[ResidualCleanupOwnership.OperationLabelKey] = cleanupOperationId;

                try
                {
                    await DiagramSynchronizationOwnership.RequireVolumeVersionAsync(_volumeService, oldVolumeName, oldVolumeVersion);
                    await _volumeService.BackupVolumeAsync(oldVolumeName, backupPath);
                    backupCreated = File.Exists(backupPath);
                    if (!backupCreated)
                        throw new InvalidOperationException("볼륨 백업 파일이 생성되지 않아 재생성을 중단했습니다.");

                    await DiagramSynchronizationOwnership.RequireVolumeVersionAsync(_volumeService, oldVolumeName, oldVolumeVersion);
                    await _volumeService.RemoveVolumeAsync(oldVolumeName, force: false);
                    oldRemoved = true;
                    await _volumeService.CreateVolumeAsync(creationOptions);
                    newVolumeVersion = await DiagramSynchronizationOwnership.ReadCreatedVolumeVersionAsync(
                        _volumeService, newVolumeName, cleanupOperationId);
                    newCreated = true;
                    await _volumeService.RestoreVolumeAsync(newVolumeName, backupPath);
                    recreateSucceeded = true;
                }
                catch (Exception recreateException)
                {
                    if (oldRemoved && backupCreated)
                    {
                        try
                        {
                            if (newCreated)
                            {
                                await DiagramSynchronizationOwnership.RequireVolumeVersionAsync(
                                    _volumeService, newVolumeName, newVolumeVersion);
                                await _volumeService.RemoveVolumeAsync(newVolumeName, force: false);
                                newVolumeRemoved = true;
                            }

                            currentOptions.External = false;
                            string rollbackOperationId = Guid.NewGuid().ToString("N");
                            currentOptions.Labels[ResidualCleanupOwnership.OperationLabelKey] = rollbackOperationId;
                            await _volumeService.CreateVolumeAsync(currentOptions);
                            _node.VolumeRuntimeVersion = await DiagramSynchronizationOwnership.ReadCreatedVolumeVersionAsync(
                                _volumeService, oldVolumeName, rollbackOperationId);
                            await _volumeService.RestoreVolumeAsync(oldVolumeName, backupPath);
                            await _node.RefreshDetailsAsync();

                            _dialogService.ShowError(
                                $"볼륨 재생성에 실패해서 원래 볼륨 '{oldVolumeName}'으로 롤백했습니다.\n\n" +
                                $"실패 원인:\n{recreateException.Message}",
                                "Volume Recreate Rollback");
                            return;
                        }
                        catch (Exception rollbackException)
                        {
                            if (newCreated && !newVolumeRemoved)
                            {
                                ResidualCleanupOperation cleanupOperation = CreateVolumeCleanupOperation(
                                    cleanupOperationId,
                                    newVolumeName,
                                    recreateException,
                                    rollbackException);
                                _node.ParentSheet?.ReportResidualCleanup(cleanupOperation);
                            }

                            _dialogService.ShowError(
                                $"볼륨 재생성과 롤백이 모두 실패했습니다.\n\n" +
                                $"백업 파일은 삭제하지 않았습니다:\n{backupPath}\n\n" +
                                $"재생성 실패:\n{recreateException.Message}\n\n" +
                                $"롤백 실패:\n{rollbackException.Message}",
                                "Volume Recreate Failed");
                            return;
                        }
                    }

                    _dialogService.ShowError(
                        $"볼륨 재생성 중 오류가 발생했습니다.\n{recreateException.Message}\n\n" +
                        (backupCreated
                            ? $"백업 파일은 삭제하지 않았습니다:\n{backupPath}"
                            : "볼륨 삭제 전 단계에서 실패했습니다."),
                        "Volume Recreate");
                    return;
                }
                finally
                {
                    if (recreateSucceeded && backupCreated && File.Exists(backupPath))
                        File.Delete(backupPath);
                }

                ApplyOptions(newOptions, newVolumeName, external: false);
                UpdateRuntimeVolumeIdentity(newVolumeName);
                _node.VolumeRuntimeVersion = newVolumeVersion;
                await _node.RefreshDetailsAsync();
                _dialogService.ShowInfo($"볼륨 '{newVolumeName}' 재생성이 완료되었습니다.", "Volume Recreate");
            }
            catch (Exception ex)
            {
                _dialogService.ShowError($"볼륨 재생성 중 오류가 발생했습니다.\n{ex.Message}", "Volume Recreate");
            }
            finally
            {
                _dialogService.SetBusyCursor(false);
            }
        }

        private static VolumeCreateOptions CloneForCreation(VolumeCreateOptions source) => new()
        {
            Name = source.Name,
            DockerVolumeName = source.DockerVolumeName,
            Driver = source.Driver,
            External = source.External,
            Labels = new Dictionary<string, string>(source.Labels),
            DriverOptions = new Dictionary<string, string>(source.DriverOptions)
        };

        private ResidualCleanupOperation CreateVolumeCleanupOperation(
            string operationId,
            string volumeName,
            Exception recreateException,
            Exception rollbackException)
        {
            SheetViewModel? sheet = _node.ParentSheet;
            DateTimeOffset now = DateTimeOffset.UtcNow;
            string rollbackMessage = rollbackException.GetBaseException().Message;

            return new ResidualCleanupOperation
            {
                OperationId = operationId,
                Origin = ResidualCleanupOrigin.VolumeRecreation,
                Description = $"재생성 실패 볼륨 '{volumeName}' 정리",
                InitialFailureMessage =
                    $"재생성 실패: {recreateException.GetBaseException().Message}\n" +
                    $"롤백 실패: {rollbackMessage}",
                CreatedAtUtc = now,
                UpdatedAtUtc = now,
                ConnectionProfileId = sheet?.Profile.ProfileId ?? string.Empty,
                ConnectionIdentity = sheet == null
                    ? string.Empty
                    : ResidualCleanupConnectionIdentity.Create(sheet.Profile),
                ConnectionName = sheet?.Profile.Name ?? string.Empty,
                ConnectionType = sheet?.Profile.Type ?? EndpointType.Local,
                RuntimeKind = sheet?.RuntimeKind ?? RuntimeKind.DockerEngine,
                SheetTitle = sheet?.Title ?? string.Empty,
                Targets =
                [
                    new ResidualCleanupTarget
                    {
                        ResourceKind = ResidualCleanupResourceKind.Volume,
                        ResourceId = volumeName,
                        ResourceName = volumeName,
                        CreatedByOperation = true,
                        OwnershipLabelKey = ResidualCleanupOwnership.OperationLabelKey,
                        OwnershipLabelValue = operationId,
                        State = DockerErrorClassifier.IsConflict(rollbackException)
                            ? ResidualCleanupState.Blocked
                            : ResidualCleanupState.Failed,
                        AttemptCount = 1,
                        LastError = rollbackMessage,
                        LastAttemptedAtUtc = now
                    }
                ]
            };
        }

        private void ApplyOptions(VolumeCreateOptions options, string dockerVolumeName, bool external)
        {
            _node.Name = options.Name;
            DockerVolumeName = dockerVolumeName;
            External = external;
            _node.Driver = string.IsNullOrWhiteSpace(options.Driver) ? "local" : options.Driver;
            _node.ImageName = _node.Driver;
            Labels = new Dictionary<string, string>(options.Labels);
            DriverOptions = new Dictionary<string, string>(options.DriverOptions);
        }

        private void UpdateRuntimeVolumeIdentity(string volumeName)
        {
            _node.RuntimeResourceId = volumeName;
            _node.LastSyncVerifiedAtUtc = DateTime.UtcNow;
            if (_node.ParentSheet is not SheetViewModel sheet)
                return;

            using (sheet.SuppressSynchronizationTracking())
            {
                DiagramResourceBinding? binding = sheet.ResourceBindings.FirstOrDefault(candidate =>
                    string.Equals(candidate.BindingId, _node.SyncBindingId, StringComparison.Ordinal));
                if (binding != null)
                {
                    binding.RuntimeResourceId = volumeName;
                    binding.RuntimeResourceName = volumeName;
                    binding.LastVerifiedAtUtc = DateTime.UtcNow;
                }
            }
        }

        private static string FormatKeyValueMap(Dictionary<string, string>? values)
        {
            if (values == null || values.Count == 0) return "없음";
            return string.Join("\n", values.OrderBy(kv => kv.Key).Select(kv => $"{kv.Key}={kv.Value}"));
        }

        private void ApplyDriverStatus(IDictionary<string, object>? status)
        {
            if (status == null || status.Count == 0)
            {
                DriverStatusText = string.Empty;
                HasDriverStatus = false;
                return;
            }

            DriverStatusText = string.Join(
                "\n",
                status
                    .OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                    .Select(kv => $"{kv.Key}={FormatDriverStatusValue(kv.Value)}"));
            HasDriverStatus = true;
        }

        private static string FormatDriverStatusValue(object? value)
        {
            if (value == null) return "null";
            if (value is string text) return text;
            if (value is IFormattable formattable)
                return formattable.ToString(null, System.Globalization.CultureInfo.InvariantCulture);

            return value.ToString() ?? string.Empty;
        }

        private static string FormatVolumeLabels(Dictionary<string, string>? values)
        {
            if (values == null || values.Count == 0) return "없음";

            var visibleLabels = values
                .Where(kv => !string.Equals(
                    kv.Key,
                    "com.docker.volume.anonymous",
                    StringComparison.OrdinalIgnoreCase))
                .OrderBy(kv => kv.Key)
                .Select(kv => $"{kv.Key}={kv.Value}")
                .ToList();

            return visibleLabels.Count == 0 ? "없음" : string.Join("\n", visibleLabels);
        }
    }
}
