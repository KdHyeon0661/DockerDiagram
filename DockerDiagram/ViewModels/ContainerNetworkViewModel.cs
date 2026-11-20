using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using System.Windows;
using Docker.DotNet.Models;
using DockerDiagram.Common;
using DockerDiagram.Contracts;
using DockerDiagram.Infrastructure;
using DockerDiagram.Models;

namespace DockerDiagram.ViewModels
{
    public sealed class ContainerNetworkDetailViewModel : ViewModelBase
    {
        private string _staticIPv4 = string.Empty;
        private string _staticIPv6 = string.Empty;
        private string _aliasesText = string.Empty;
        private string _driverOptionsText = string.Empty;
        private string _ipv4 = "-";
        private string _ipv6 = "-";
        private bool _isAdvancedExpanded;
        private bool _hasPendingChanges;
        private bool _suppressChangeTracking;
        private string _actualStaticIPv4 = string.Empty;
        private string _actualStaticIPv6 = string.Empty;
        private string _actualAliasesText = string.Empty;
        private string _actualDriverOptionsText = string.Empty;
        private ContainerNetworkOptions _actualOptions = new();

        public string NetworkName { get; set; } = string.Empty;
        public string IPv4
        {
            get => _ipv4;
            set => SetProperty(ref _ipv4, value);
        }
        public string IPv6
        {
            get => _ipv6;
            set => SetProperty(ref _ipv6, value);
        }
        public bool IsAdvancedExpanded
        {
            get => _isAdvancedExpanded;
            set => SetProperty(ref _isAdvancedExpanded, value);
        }
        public Action<ContainerNetworkDetailViewModel>? OptionsChanged { get; set; }
        public AsyncRelayCommand? ApplyCommand { get; set; }
        public RelayCommand? ResetCommand { get; set; }
        public bool HasPendingChanges
        {
            get => _hasPendingChanges;
            private set => SetProperty(ref _hasPendingChanges, value);
        }

        public string StaticIPv4
        {
            get => _staticIPv4;
            set
            {
                if (SetProperty(ref _staticIPv4, value))
                    TrackChange();
            }
        }

        public string StaticIPv6
        {
            get => _staticIPv6;
            set
            {
                if (SetProperty(ref _staticIPv6, value))
                    TrackChange();
            }
        }

        public string AliasesText
        {
            get => _aliasesText;
            set
            {
                if (SetProperty(ref _aliasesText, value))
                    TrackChange();
            }
        }

        public string DriverOptionsText
        {
            get => _driverOptionsText;
            set
            {
                if (SetProperty(ref _driverOptionsText, value))
                    TrackChange();
            }
        }

        public void SetActualOptions(
            string staticIPv4,
            string staticIPv6,
            IEnumerable<string>? aliases,
            IDictionary<string, string>? driverOptions,
            bool resetEditor)
        {
            _actualStaticIPv4 = staticIPv4 ?? string.Empty;
            _actualStaticIPv6 = staticIPv6 ?? string.Empty;
            _actualAliasesText = string.Join(", ", aliases ?? []);
            _actualDriverOptionsText = string.Join(
                ", ",
                (driverOptions ?? new Dictionary<string, string>())
                    .Select(kv => $"{kv.Key}={kv.Value}"));
            _actualOptions = new ContainerNetworkOptions
            {
                StaticIPv4 = staticIPv4 ?? string.Empty,
                StaticIPv6 = staticIPv6 ?? string.Empty,
                Aliases = (aliases ?? []).ToList(),
                DriverOptions = new Dictionary<string, string>(
                    driverOptions ?? new Dictionary<string, string>())
            };

            if (resetEditor && !HasPendingChanges)
                ResetToActual();
        }

        public void ResetToActual()
        {
            _suppressChangeTracking = true;
            try
            {
                StaticIPv4 = _actualStaticIPv4;
                StaticIPv6 = _actualStaticIPv6;
                AliasesText = _actualAliasesText;
                DriverOptionsText = _actualDriverOptionsText;
                HasPendingChanges = false;
            }
            finally
            {
                _suppressChangeTracking = false;
            }
        }

        public void MarkApplied() => HasPendingChanges = false;

        public ContainerNetworkOptions GetActualOptions() => _actualOptions.Clone();

        private void TrackChange()
        {
            if (_suppressChangeTracking) return;
            HasPendingChanges = true;
            OptionsChanged?.Invoke(this);
        }
    }

    /// <summary>
    /// 컨테이너별 네트워크 연결 옵션과 사전 검증, 적용 작업을 관리합니다.
    /// </summary>
    public sealed class ContainerNetworkViewModel : ViewModelBase
    {
        private readonly NodeViewModel _node;
        private readonly IDialogService _dialogService;
        private Dictionary<string, string> _ipMap = [];
        private Dictionary<string, ContainerNetworkOptions> _optionsMap = [];
        private string? _selectedNetworkToConnect;
        private DateTimeOffset _availableNetworksRefreshedAt = DateTimeOffset.MinValue;

        public ContainerNetworkViewModel(NodeViewModel node, IDialogService dialogService)
        {
            _node = node;
            _dialogService = dialogService;
            ConnectSelectedNetworkCommand = new AsyncRelayCommand(
                _ => ConnectSelectedNetworkAsync(),
                _ => !string.IsNullOrWhiteSpace(SelectedNetworkToConnect));
            DisconnectNetworkCommand = new AsyncRelayCommand(
                item => DisconnectNetworkAsync(item as ContainerNetworkDetailViewModel),
                item => item is ContainerNetworkDetailViewModel);
        }

        public ObservableCollection<ContainerNetworkDetailViewModel> Details { get; } = [];
        public ObservableCollection<string> AvailableNetworks { get; } = [];
        public string? SelectedNetworkToConnect
        {
            get => _selectedNetworkToConnect;
            set
            {
                if (SetProperty(ref _selectedNetworkToConnect, value))
                    ConnectSelectedNetworkCommand.RaiseCanExecuteChanged();
            }
        }
        public AsyncRelayCommand ConnectSelectedNetworkCommand { get; }
        public AsyncRelayCommand DisconnectNetworkCommand { get; }

        public string NetworkSummary => FormatSummary(Details.Select(detail => detail.NetworkName), 28);
        public string IPv4Summary => FormatSummary(Details.Select(detail => detail.IPv4), 28);
        public string IPv6Summary => FormatSummary(Details.Select(detail => detail.IPv6), 22);

        public string NetworkDetails => FormatDetails(Details.Select(detail => detail.NetworkName));
        public string IPv4Details => FormatDetails(Details.Select(detail => detail.IPv4));
        public string IPv6Details => FormatDetails(Details.Select(detail => detail.IPv6));

        private static List<string> NormalizeSummaryValues(IEnumerable<string> values)
        {
            return values
                .Where(value => !string.IsNullOrWhiteSpace(value) && value != "-")
                .Select(value => value.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        private static string FormatSummary(IEnumerable<string> values, int maxLength)
        {
            List<string> items = NormalizeSummaryValues(values);
            if (items.Count == 0) return "-";

            string first = items[0].Length <= maxLength
                ? items[0]
                : $"{items[0][..(maxLength - 1)]}…";
            return items.Count == 1 ? first : $"{first} +{items.Count - 1}";
        }

        private static string FormatDetails(IEnumerable<string> values)
        {
            List<string> items = NormalizeSummaryValues(values);
            return items.Count == 0 ? "-" : string.Join(Environment.NewLine, items);
        }

        public Dictionary<string, string> IpMap
        {
            get => _ipMap;
            set => SetProperty(ref _ipMap, value ?? []);
        }

        public Dictionary<string, ContainerNetworkOptions> OptionsMap
        {
            get => _optionsMap;
            set => SetProperty(ref _optionsMap, value ?? []);
        }

        private static readonly char[] separator = new[] { ',', ';', '\r', '\n' };

        public ContainerNetworkOptions? GetOptions(string networkName)
        {
            if (OptionsMap.TryGetValue(networkName, out var options))
            {
                var cloned = options.Clone();
                return cloned.HasAnyOption ? cloned : null;
            }

            if (IpMap.TryGetValue(networkName, out var staticIp) && !string.IsNullOrWhiteSpace(staticIp))
                return new ContainerNetworkOptions { StaticIPv4 = staticIp.Trim() };

            var diagramNetworkName = ResolveDiagramNetworkName(networkName);
            if (string.IsNullOrWhiteSpace(diagramNetworkName) ||
                string.Equals(diagramNetworkName, networkName, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            if (OptionsMap.TryGetValue(diagramNetworkName, out var diagramOptions))
            {
                var cloned = diagramOptions.Clone();
                return cloned.HasAnyOption ? cloned : null;
            }

            if (IpMap.TryGetValue(diagramNetworkName, out var diagramStaticIp) &&
                !string.IsNullOrWhiteSpace(diagramStaticIp))
            {
                return new ContainerNetworkOptions { StaticIPv4 = diagramStaticIp.Trim() };
            }

            return null;
        }

        public void UpdateDetails(IEnumerable<KeyValuePair<string, EndpointSettings>> networks)
        {
            var snapshot = networks.ToList();
            var names = new List<string>();
            var addresses = new List<string>();
            var desiredNames = new HashSet<string>(
                snapshot.Select(network => network.Key),
                StringComparer.OrdinalIgnoreCase);

            for (int targetIndex = 0; targetIndex < snapshot.Count; targetIndex++)
            {
                var network = snapshot[targetIndex];
                names.Add(network.Key);
                string ipv4 = network.Value.IPAddress;
                string ipv6 = network.Value.GlobalIPv6Address;
                if (!string.IsNullOrEmpty(ipv4)) addresses.Add(ipv4);

                var detail = Details.FirstOrDefault(existing =>
                    string.Equals(existing.NetworkName, network.Key, StringComparison.OrdinalIgnoreCase));

                if (detail == null)
                {
                    string networkName = network.Key;
                    detail = new ContainerNetworkDetailViewModel
                    {
                        NetworkName = networkName,
                        IPv4 = string.IsNullOrEmpty(ipv4) ? "-" : ipv4,
                        IPv6 = string.IsNullOrEmpty(ipv6) ? "-" : ipv6,
                        OptionsChanged = MarkOptionsPending,
                        ApplyCommand = new AsyncRelayCommand(_ => ApplyOptionsAsync(networkName))
                    };
                    detail.ResetCommand = new RelayCommand(_ => detail.ResetToActual());
                    detail.SetActualOptions(
                        network.Value.IPAMConfig?.IPv4Address ?? string.Empty,
                        network.Value.IPAMConfig?.IPv6Address ?? string.Empty,
                        network.Value.Aliases,
                        network.Value.DriverOpts,
                        resetEditor: true);
                    Details.Insert(targetIndex, detail);
                }
                else
                {
                    int currentIndex = Details.IndexOf(detail);
                    if (currentIndex != targetIndex)
                        Details.Move(currentIndex, targetIndex);

                    detail.IPv4 = string.IsNullOrEmpty(ipv4) ? "-" : ipv4;
                    detail.IPv6 = string.IsNullOrEmpty(ipv6) ? "-" : ipv6;
                    detail.SetActualOptions(
                        network.Value.IPAMConfig?.IPv4Address ?? string.Empty,
                        network.Value.IPAMConfig?.IPv6Address ?? string.Empty,
                        network.Value.Aliases,
                        network.Value.DriverOpts,
                        resetEditor: true);
                }
            }

            for (int index = Details.Count - 1; index >= 0; index--)
            {
                if (!desiredNames.Contains(Details[index].NetworkName))
                    Details.RemoveAt(index);
            }

            _node.ConnectedNetworksString = names.Count > 0 ? string.Join(", ", names) : "None";
            _node.IpAddresses = addresses.Count > 0 ? string.Join(", ", addresses) : "-";
            _node.IPAddress = addresses.Count > 0 ? addresses[0] : "-";

            OnPropertyChanged(nameof(NetworkSummary));
            OnPropertyChanged(nameof(IPv4Summary));
            OnPropertyChanged(nameof(IPv6Summary));
            OnPropertyChanged(nameof(NetworkDetails));
            OnPropertyChanged(nameof(IPv4Details));
            OnPropertyChanged(nameof(IPv6Details));
        }

        public async Task RefreshAvailableNetworksAsync(
            bool force = false,
            CancellationToken cancellationToken = default)
        {
            if (!force && DateTimeOffset.UtcNow - _availableNetworksRefreshedAt < RuntimeSyncTiming.ResourceCacheTtl)
                return;
            if (_node.ParentSheet is not SheetViewModel sheet)
                return;

            var connected = new HashSet<string>(Details.Select(item => item.NetworkName), StringComparer.OrdinalIgnoreCase);
            if (UsesLocalNetworkDesign(sheet))
            {
                var localCandidates = sheet.Groups
                    .Where(group => group.Type == GroupType.Network && !group.ContainedNodes.Contains(_node))
                    .Select(group => group.Title)
                    .Where(name => !connected.Contains(name))
                    .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
                    .ToList();
                AvailableNetworks.Clear();
                foreach (string network in localCandidates)
                    AvailableNetworks.Add(network);
                SelectedNetworkToConnect = AvailableNetworks.FirstOrDefault();
                _availableNetworksRefreshedAt = DateTimeOffset.UtcNow;
                return;
            }

            if (sheet.DockerService is not INetworkService networkService)
                return;
            var networks = await networkService.GetNetworksAsync(cancellationToken);
            var candidates = networks
                .Select(network => string.IsNullOrWhiteSpace(network.Name) ? network.Id : network.Name)
                .Where(name => DockerNetworkSafety.IsUserSelectable(name) && !connected.Contains(name))
                .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
                .ToList();

            AvailableNetworks.Clear();
            foreach (string network in candidates)
                AvailableNetworks.Add(network);
            if (SelectedNetworkToConnect == null || !AvailableNetworks.Contains(SelectedNetworkToConnect))
                SelectedNetworkToConnect = AvailableNetworks.FirstOrDefault();
            _availableNetworksRefreshedAt = DateTimeOffset.UtcNow;
        }

        private async Task ConnectSelectedNetworkAsync()
        {
            if (_node.ParentSheet is not SheetViewModel sheet ||
                string.IsNullOrWhiteSpace(SelectedNetworkToConnect)) return;

            string networkName = SelectedNetworkToConnect;
            if (UsesLocalNetworkDesign(sheet))
            {
                GroupViewModel? group = sheet.Groups.FirstOrDefault(candidate =>
                    candidate.Type == GroupType.Network &&
                    (candidate.Title.Equals(networkName, StringComparison.OrdinalIgnoreCase) ||
                     candidate.DockerNetworkName.Equals(networkName, StringComparison.OrdinalIgnoreCase)));
                if (group == null)
                {
                    _dialogService.ShowInfo(
                        $"'{networkName}' 네트워크 그룹을 시트에 먼저 배치해 주세요.",
                        "Network Design");
                    return;
                }

                await group.AddNodeAsync(_node);
                await RefreshAvailableNetworksAsync(force: true);
                _node.NotifyModified();
                return;
            }

            if (sheet.DockerService is not INetworkService networkService ||
                string.IsNullOrWhiteSpace(_node.ContainerId)) return;
            try
            {
                await networkService.ConnectNetworkAsync(networkName, _node.ContainerId);
                GroupViewModel? runtimeGroup = sheet.Groups.FirstOrDefault(candidate =>
                    candidate.Type == GroupType.Network &&
                    (candidate.Title.Equals(networkName, StringComparison.OrdinalIgnoreCase) ||
                     candidate.DockerNetworkName.Equals(networkName, StringComparison.OrdinalIgnoreCase) ||
                     candidate.Id.Equals(networkName, StringComparison.OrdinalIgnoreCase)));
                if (runtimeGroup != null && !runtimeGroup.ContainedNodes.Contains(_node))
                    runtimeGroup.ContainedNodes.Add(_node);
                await _node.RefreshDetailsAsync(refreshMonitoring: false);
                await RefreshAvailableNetworksAsync(force: true);
            }
            catch (Exception ex)
            {
                _dialogService.ShowError($"'{networkName}' 네트워크 연결 실패:\n{ex.GetBaseException().Message}", "네트워크 연결");
            }
        }

        private async Task DisconnectNetworkAsync(ContainerNetworkDetailViewModel? detail)
        {
            if (detail == null || _node.ParentSheet is not SheetViewModel sheet) return;
            if (UsesLocalNetworkDesign(sheet))
            {
                GroupViewModel? group = sheet.Groups.FirstOrDefault(candidate =>
                    candidate.Type == GroupType.Network &&
                    candidate.ContainedNodes.Contains(_node) &&
                    (candidate.Title.Equals(detail.NetworkName, StringComparison.OrdinalIgnoreCase) ||
                     candidate.DockerNetworkName.Equals(detail.NetworkName, StringComparison.OrdinalIgnoreCase)));
                if (group == null)
                {
                    _dialogService.ShowInfo(
                        "이 연결은 로컬 네트워크 그룹으로 표현되지 않아 여기서 안전하게 변경할 수 없습니다.",
                        "Network Design");
                    return;
                }

                if (!_dialogService.ShowConfirm(
                        $"'{detail.NetworkName}' 연결을 로컬 설계에서 제거하시겠습니까?\nDocker에는 아직 반영하지 않습니다.",
                        "Network Design")) return;
                await group.RemoveNodeAsync(_node);
                Details.Remove(detail);
                await RefreshAvailableNetworksAsync(force: true);
                _node.NotifyModified();
                return;
            }

            if (sheet.DockerService is not INetworkService networkService ||
                string.IsNullOrWhiteSpace(_node.ContainerId)) return;
            if (!_dialogService.ShowConfirm(
                    $"'{detail.NetworkName}' 네트워크 연결을 해제하시겠습니까?\n통신이 즉시 중단됩니다.",
                    "네트워크 연결 해제")) return;

            try
            {
                await networkService.DisconnectNetworkAsync(detail.NetworkName, _node.ContainerId);
                foreach (GroupViewModel runtimeGroup in sheet.Groups.Where(candidate =>
                             candidate.Type == GroupType.Network &&
                             candidate.ContainedNodes.Contains(_node) &&
                             (candidate.Title.Equals(detail.NetworkName, StringComparison.OrdinalIgnoreCase) ||
                              candidate.DockerNetworkName.Equals(detail.NetworkName, StringComparison.OrdinalIgnoreCase) ||
                              candidate.Id.Equals(detail.NetworkName, StringComparison.OrdinalIgnoreCase))))
                {
                    runtimeGroup.ContainedNodes.Remove(_node);
                }
                await _node.RefreshDetailsAsync(refreshMonitoring: false);
                await RefreshAvailableNetworksAsync(force: true);
            }
            catch (Exception ex)
            {
                _dialogService.ShowError($"'{detail.NetworkName}' 네트워크 연결 해제 실패:\n{ex.GetBaseException().Message}", "네트워크 연결 해제");
            }
        }

        public async Task<bool> ValidateBeforeConnectAsync(
            INetworkService networkService,
            string networkName,
            string? dockerNetworkName = null,
            ContainerNetworkOptions? pendingOptions = null)
        {
            var options = pendingOptions ?? GetOptions(networkName);
            if (options == null || !options.HasAnyOption) return true;

            string inspectName = string.IsNullOrWhiteSpace(dockerNetworkName)
                ? networkName
                : dockerNetworkName;

            NetworkResponse network;
            try
            {
                network = await networkService.InspectNetworkAsync(inspectName);
            }
            catch (Exception ex)
            {
                _dialogService.ShowError(
                    $"'{networkName}' 네트워크 정보를 확인할 수 없어 연결 옵션을 적용할 수 없습니다.\n{ex.Message}",
                    "Network Options");
                return false;
            }

            if (options.DriverOptions.Count > 0 &&
                IsEndpointDriverOptionsDefinitelyUnsupported(network.Driver))
            {
                _dialogService.ShowError(
                    $"'{networkName}' 네트워크의 드라이버({network.Driver})는 endpoint driver options를 지원하지 않습니다.",
                    "Network Options");
                return false;
            }

            if (!string.IsNullOrWhiteSpace(options.StaticIPv4) &&
                !ValidateStaticIp(network, options.StaticIPv4, isIPv6: false, out var ipv4Error))
            {
                _dialogService.ShowError(ipv4Error, "Static IPv4");
                return false;
            }

            if (!string.IsNullOrWhiteSpace(options.StaticIPv6))
            {
                if (network.EnableIPv6 != true)
                {
                    _dialogService.ShowError(
                        $"'{networkName}' 네트워크는 IPv6가 활성화되어 있지 않습니다.\n" +
                        "먼저 네트워크 생성 옵션에서 IPv6를 켜야 Static IPv6를 사용할 수 있습니다.",
                        "Static IPv6");
                    return false;
                }

                if (!ValidateStaticIp(network, options.StaticIPv6, isIPv6: true, out var ipv6Error))
                {
                    _dialogService.ShowError(ipv6Error, "Static IPv6");
                    return false;
                }
            }

            if (IsStaticIpInUseByAnotherContainer(
                network,
                options.StaticIPv4,
                isIPv6: false,
                out var ipv4Owner))
            {
                _dialogService.ShowError(
                    $"Static IPv4 '{options.StaticIPv4}'는 이미 '{ipv4Owner}' 컨테이너가 사용 중입니다.",
                    "IP Conflict");
                return false;
            }

            if (IsStaticIpInUseByAnotherContainer(
                network,
                options.StaticIPv6,
                isIPv6: true,
                out var ipv6Owner))
            {
                _dialogService.ShowError(
                    $"Static IPv6 '{options.StaticIPv6}'는 이미 '{ipv6Owner}' 컨테이너가 사용 중입니다.",
                    "IP Conflict");
                return false;
            }

            return true;
        }

        private void MarkOptionsPending(ContainerNetworkDetailViewModel detail)
        {
            // 편집 중인 값은 Docker에 적용되기 전까지 다이어그램 저장 상태를 변경하지 않습니다.
        }

        private static ContainerNetworkOptions BuildOptions(ContainerNetworkDetailViewModel detail)
        {
            return new ContainerNetworkOptions
            {
                StaticIPv4 = detail.StaticIPv4.Trim(),
                StaticIPv6 = detail.StaticIPv6.Trim(),
                Aliases = ParseList(detail.AliasesText),
                DriverOptions = ParseKeyValueText(detail.DriverOptionsText)
            };
        }

        private void SaveOptions(string networkName, ContainerNetworkOptions options)
        {
            string optionKey = ResolveDiagramNetworkName(networkName) ?? networkName;

            if (options.HasAnyOption)
                OptionsMap[optionKey] = options.Clone();
            else
                OptionsMap.Remove(optionKey);

            if (!string.Equals(optionKey, networkName, StringComparison.OrdinalIgnoreCase))
            {
                OptionsMap.Remove(networkName);
                IpMap.Remove(networkName);
            }

            if (string.IsNullOrWhiteSpace(options.StaticIPv4))
                IpMap.Remove(optionKey);
            else
                IpMap[optionKey] = options.StaticIPv4;

            OnPropertyChanged(nameof(IpMap));
            OnPropertyChanged(nameof(OptionsMap));
            _node.NotifyModified();
        }

        private string? ResolveDiagramNetworkName(string dockerNetworkName)
        {
            return _node.ParentSheet?.Groups
                .Where(group => group.Type == GroupType.Network && group.ContainedNodes.Contains(_node))
                .FirstOrDefault(group =>
                    string.Equals(group.Title, dockerNetworkName, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(group.DockerNetworkName, dockerNetworkName, StringComparison.OrdinalIgnoreCase))
                ?.Title;
        }

        private async Task ApplyOptionsAsync(string networkName)
        {
            if (_node.ParentSheet is not SheetViewModel sheet)
            {
                return;
            }

            if (UsesLocalNetworkDesign(sheet))
            {
                if (!ValidateDriverOptionsText(networkName)) return;
                ContainerNetworkDetailViewModel? localDetail = Details.FirstOrDefault(item => item.NetworkName == networkName);
                if (localDetail == null) return;
                SaveOptions(networkName, BuildOptions(localDetail));
                localDetail.MarkApplied();
                _dialogService.ShowInfo(
                    $"'{networkName}' 네트워크 옵션을 로컬 설계에 저장했습니다. Docker에는 아직 반영하지 않았습니다.",
                    "Network Design Updated");
                return;
            }

            if (sheet.DockerService is not INetworkService networkService ||
                string.IsNullOrWhiteSpace(_node.ContainerId)) return;

            try
            {
                if (!ValidateDriverOptionsText(networkName)) return;
                var detail = Details.FirstOrDefault(item => item.NetworkName == networkName);
                if (detail == null) return;
                ContainerNetworkOptions originalOptions = detail.GetActualOptions();
                ContainerNetworkOptions pendingOptions = BuildOptions(detail);
                if (!await ValidateBeforeConnectAsync(
                        networkService,
                        networkName,
                        pendingOptions: pendingOptions)) return;
                NetworkResponse targetNetwork = await networkService.InspectNetworkAsync(networkName);
                string networkId = string.IsNullOrWhiteSpace(targetNetwork.ID)
                    ? networkName
                    : targetNetwork.ID;

                var result = _dialogService.ShowYesNoCancel(
                    $"'{networkName}' 네트워크 옵션을 적용하려면 컨테이너 네트워크 연결을 재생성해야 합니다.\n" +
                    "작업 중 아주 짧게 해당 네트워크 연결이 끊길 수 있습니다.\n\n계속하시겠습니까?",
                    "Apply Network Options");
                if (result != DialogChoice.Yes) return;

                try
                {
                    await networkService.DisconnectNetworkAsync(networkId, _node.ContainerId);
                }
                catch (Exception ex) when (DockerErrorClassifier.IsNotConnected(ex))
                {
                    AppLog.Info($"네트워크 옵션 적용 전 연결 해제를 건너뜁니다: {ex.Message}");
                }

                try
                {
                    await networkService.ConnectNetworkAsync(
                        networkId,
                        _node.ContainerId,
                        pendingOptions.HasAnyOption ? pendingOptions : null);
                }
                catch (Exception applyException)
                {
                    try
                    {
                        await networkService.ConnectNetworkAsync(
                            networkId,
                            _node.ContainerId,
                            originalOptions.HasAnyOption ? originalOptions : null);
                    }
                    catch (Exception rollbackException)
                    {
                        AppLog.Warning("컨테이너 네트워크 옵션 롤백 실패", rollbackException);
                        _node.ParentSheet?.ReportResidualCleanup(
                            CreateNetworkConnectionRecoveryOperation(
                                networkName,
                                networkId,
                                originalOptions,
                                applyException,
                                rollbackException));
                    }

                    throw;
                }

                SaveOptions(networkName, pendingOptions);
                detail.MarkApplied();
                await _node.RefreshDetailsAsync();
            }
            catch (Exception ex)
            {
                _dialogService.ShowError(
                    $"'{_node.Name}' 컨테이너의 '{networkName}' 네트워크 옵션 적용 중 오류가 발생했습니다.\n{ex.Message}",
                    "Network Options Error");
            }
        }

        private ResidualCleanupOperation CreateNetworkConnectionRecoveryOperation(
            string networkName,
            string networkId,
            ContainerNetworkOptions originalOptions,
            Exception applyException,
            Exception rollbackException)
        {
            SheetViewModel? sheet = _node.ParentSheet;
            DateTimeOffset now = DateTimeOffset.UtcNow;
            string rollbackMessage = rollbackException.GetBaseException().Message;

            return new ResidualCleanupOperation
            {
                Origin = ResidualCleanupOrigin.NetworkOptionUpdate,
                Description = $"'{_node.Name}' 컨테이너의 '{networkName}' 네트워크 연결 복구",
                InitialFailureMessage =
                    $"옵션 적용 실패: {applyException.GetBaseException().Message}\n" +
                    $"연결 복구 실패: {rollbackMessage}",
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
                        ResourceKind = ResidualCleanupResourceKind.Network,
                        Action = ResidualCleanupAction.RestoreNetworkConnection,
                        ResourceId = networkId,
                        ResourceName = networkName,
                        RelatedResourceId = _node.ContainerId,
                        NetworkConnectionOptions = originalOptions.HasAnyOption
                            ? originalOptions.Clone()
                            : null,
                        CreatedByOperation = false,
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

        private bool UsesLocalNetworkDesign(SheetViewModel sheet) =>
            sheet.RuntimeKind is RuntimeKind.DockerEngine or RuntimeKind.DockerSwarm &&
            (sheet.IsRuntimeUnavailable ||
             _node.IsDraft ||
             _node.ResourceOwnership == DiagramResourceOwnership.LocalOnly ||
             string.IsNullOrWhiteSpace(_node.ContainerId));

        private bool ValidateDriverOptionsText(string networkName)
        {
            var detail = Details.FirstOrDefault(item => item.NetworkName == networkName);
            if (detail == null || string.IsNullOrWhiteSpace(detail.DriverOptionsText)) return true;

            var invalid = detail.DriverOptionsText
                .Split(separator, StringSplitOptions.RemoveEmptyEntries)
                .Select(item => item.Trim())
                .FirstOrDefault(item => !item.Contains('=') || item.StartsWith('='));
            if (invalid == null) return true;

            _dialogService.ShowError(
                $"Endpoint driver options는 key=value 형식으로 입력해야 합니다.\n\n문제 항목: {invalid}",
                "Network Options");
            return false;
        }

        private bool IsStaticIpInUseByAnotherContainer(
            NetworkResponse network,
            string ip,
            bool isIPv6,
            out string owner)
        {
            owner = string.Empty;
            if (string.IsNullOrWhiteSpace(ip) || network.Containers == null) return false;

            foreach (var container in network.Containers)
            {
                if (IsSameContainer(container.Key)) continue;

                string endpointIp = NormalizeEndpointIp(
                    isIPv6 ? container.Value.IPv6Address : container.Value.IPv4Address);
                if (string.IsNullOrWhiteSpace(endpointIp) ||
                    !string.Equals(endpointIp, ip, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                owner = string.IsNullOrWhiteSpace(container.Value.Name)
                    ? container.Key
                    : container.Value.Name;
                return true;
            }

            return false;
        }

        private bool IsSameContainer(string id)
        {
            return !string.IsNullOrWhiteSpace(id) &&
                   !string.IsNullOrWhiteSpace(_node.ContainerId) &&
                   (id.StartsWith(_node.ContainerId, StringComparison.OrdinalIgnoreCase) ||
                    _node.ContainerId.StartsWith(id, StringComparison.OrdinalIgnoreCase));
        }

        private static bool ValidateStaticIp(
            NetworkResponse network,
            string ip,
            bool isIPv6,
            out string error)
        {
            error = string.Empty;
            string familyName = isIPv6 ? "IPv6" : "IPv4";

            if (!IPAddress.TryParse(ip, out var parsed) || IsIPv6Address(parsed) != isIPv6)
            {
                error = $"'{ip}'는 올바른 {familyName} 주소가 아닙니다.";
                return false;
            }

            var subnets = network.IPAM?.Config?
                .Select(config => config.Subnet)
                .Where(subnet => !string.IsNullOrWhiteSpace(subnet) && IsCidrFamily(subnet!, isIPv6))
                .ToList() ?? [];

            if (subnets.Count == 0)
            {
                error =
                    $"'{network.Name}' 네트워크에서 {familyName} subnet 정보를 찾을 수 없어 Static {familyName}를 안전하게 검증할 수 없습니다.";
                return false;
            }

            if (!subnets.Any(subnet => IsIpInCidr(ip, subnet!)))
            {
                error =
                    $"'{ip}'는 '{network.Name}' 네트워크의 {familyName} subnet 범위 안에 없습니다.\n" +
                    $"Subnet: {string.Join(", ", subnets)}";
                return false;
            }

            return true;
        }

        private static bool IsEndpointDriverOptionsDefinitelyUnsupported(string? driver)
        {
            return DockerNetworkSafety.DisallowsEndpointOptions(driver);
        }

        private static string NormalizeEndpointIp(string? endpointIp)
        {
            return string.IsNullOrWhiteSpace(endpointIp)
                ? string.Empty
                : endpointIp.Split('/')[0].Trim();
        }

        private static bool IsCidrFamily(string cidr, bool isIPv6)
        {
            string ipPart = cidr.Split('/')[0];
            return IPAddress.TryParse(ipPart, out var ip) && IsIPv6Address(ip) == isIPv6;
        }

        private static bool IsIpInCidr(string ip, string cidr)
        {
            var parts = cidr.Split('/');
            if (parts.Length != 2 ||
                !IPAddress.TryParse(ip, out var address) ||
                !IPAddress.TryParse(parts[0], out var network) ||
                !int.TryParse(parts[1], out var prefixLength))
            {
                return false;
            }

            var addressBytes = address.GetAddressBytes();
            var networkBytes = network.GetAddressBytes();
            if (addressBytes.Length != networkBytes.Length ||
                prefixLength < 0 ||
                prefixLength > addressBytes.Length * 8)
            {
                return false;
            }

            int fullBytes = prefixLength / 8;
            int remainingBits = prefixLength % 8;
            for (int i = 0; i < fullBytes; i++)
            {
                if (addressBytes[i] != networkBytes[i]) return false;
            }

            if (remainingBits == 0) return true;

            var mask = (byte)(0xFF << (8 - remainingBits));
            return (addressBytes[fullBytes] & mask) == (networkBytes[fullBytes] & mask);
        }

        private static bool IsIPv6Address(IPAddress ip) => ip.GetAddressBytes().Length == 16;

        private static List<string> ParseList(string text)
        {
            return (text ?? string.Empty)
                .Split(separator, StringSplitOptions.RemoveEmptyEntries)
                .Select(item => item.Trim())
                .Where(item => !string.IsNullOrWhiteSpace(item))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        private static Dictionary<string, string> ParseKeyValueText(string text)
        {
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string entry in KeyValueTextParser.ReadEntries(text, separator))
            {
                if (KeyValueTextParser.TrySplitEntry(entry, out string key, out string value))
                    result[key] = value;
            }

            return result;
        }
    }
}
