using DockerDiagram.Contracts;
using DockerDiagram.Common;
using DockerDiagram.Infrastructure;
using DockerDiagram.Models;

namespace DockerDiagram.ApplicationServices
{
    /// <summary>
    /// 자동 롤백에서 남은 Docker 작업을 보관하고 안전하게 다시 처리합니다.
    /// 저장소가 제공되면 미완료 작업을 앱 재시작 뒤에도 이어갑니다.
    /// </summary>
    public sealed class ResidualResourceCleanupService : IResidualResourceCleanupService
    {
        private readonly object _sync = new();
        private readonly List<ResidualCleanupOperation> _operations = [];
        private readonly SemaphoreSlim _retryGate = new(1, 1);
        private readonly object _storeSync = new();
        private readonly IResidualResourceCleanupStore? _store;
        private bool _disposed;

        public string? StorageError => _store?.ErrorMessage;

        public ResidualResourceCleanupService(IResidualResourceCleanupStore? store = null)
        {
            _store = store;
            foreach (ResidualCleanupOperation operation in store?.Load() ?? [])
            {
                operation.Targets = operation.Targets
                    .Where(target => !target.IsResolved)
                    .ToList();
                foreach (ResidualCleanupTarget target in operation.Targets)
                {
                    if (target.State == ResidualCleanupState.Cleaning)
                        target.State = ResidualCleanupState.Pending;
                }

                if (operation.Targets.Count > 0)
                    _operations.Add(operation);
            }
        }

        public event EventHandler? Changed;

        public IReadOnlyList<ResidualCleanupOperation> GetOperations()
        {
            lock (_sync)
            {
                return _operations
                    .OrderByDescending(operation => operation.CreatedAtUtc)
                    .ToArray();
            }
        }

        public ResidualCleanupOperation Register(ResidualCleanupOperation operation)
        {
            ArgumentNullException.ThrowIfNull(operation);
            if (string.IsNullOrWhiteSpace(operation.OperationId))
                operation.OperationId = Guid.NewGuid().ToString("N");

            operation.Targets = operation.Targets
                .Where(target => !string.IsNullOrWhiteSpace(TargetIdentifier(target)))
                .GroupBy(TargetDeduplicationKey, StringComparer.OrdinalIgnoreCase)
                .Select(group => group.OrderByDescending(target => target.AttemptCount).First())
                .ToList();
            if (operation.Targets.Count == 0)
                throw new ArgumentException("정리할 잔여 Docker 리소스가 없습니다.", nameof(operation));

            lock (_sync)
            {
                foreach (ResidualCleanupOperation existingOperation in _operations.ToArray())
                {
                    if (!SameConnection(existingOperation, operation)) continue;

                    foreach (ResidualCleanupTarget incoming in operation.Targets)
                    {
                        ResidualCleanupTarget? duplicate = existingOperation.Targets.FirstOrDefault(existing =>
                            !existing.IsResolved &&
                            TargetDeduplicationKey(existing).Equals(
                                TargetDeduplicationKey(incoming),
                                StringComparison.OrdinalIgnoreCase));
                        if (duplicate == null) continue;

                        incoming.AttemptCount = Math.Max(incoming.AttemptCount, duplicate.AttemptCount);
                        if (string.IsNullOrWhiteSpace(incoming.LastError))
                            incoming.LastError = duplicate.LastError;
                        existingOperation.Targets.Remove(duplicate);
                    }

                    if (existingOperation.Targets.Count == 0)
                        _operations.Remove(existingOperation);
                }

                operation.UpdatedAtUtc = DateTimeOffset.UtcNow;
                _operations.RemoveAll(existing =>
                    existing.OperationId.Equals(operation.OperationId, StringComparison.Ordinal));
                _operations.Add(operation);
            }

            RaiseChanged();
            return operation;
        }

        public async Task<ResidualCleanupAttemptResult> RetryAsync(
            string operationId,
            IReadOnlyCollection<string>? targetIds,
            ConnectionProfile connectionProfile,
            IDockerService dockerService,
            IProgress<ResidualCleanupProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(operationId);
            ArgumentNullException.ThrowIfNull(connectionProfile);
            ArgumentNullException.ThrowIfNull(dockerService);

            await _retryGate.WaitAsync(cancellationToken);
            try
            {
                ResidualCleanupOperation operation = FindOperation(operationId);
                EnsureMatchingConnection(operation, connectionProfile);

                HashSet<string>? selectedIds = targetIds == null
                    ? null
                    : targetIds.ToHashSet(StringComparer.Ordinal);
                ResidualCleanupTarget[] targets = operation.Targets
                    .Where(target => target.CanRetry &&
                                     (selectedIds == null || selectedIds.Contains(target.TargetId)))
                    .OrderBy(target => target.CleanupOrder)
                    .ToArray();
                if (targets.Length == 0)
                {
                    return new ResidualCleanupAttemptResult(
                        operation.OperationId,
                        0,
                        0,
                        0,
                        0,
                        0);
                }

                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    if (!await dockerService.PingAsync(cancellationToken))
                        throw new InvalidOperationException("선택한 Docker 연결이 응답하지 않습니다.");
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    foreach (ResidualCleanupTarget target in targets)
                        MarkBlockedByConnection(target, ex);
                    operation.UpdatedAtUtc = DateTimeOffset.UtcNow;
                    RaiseChanged();
                    return CreateAttemptResult(operation.OperationId, targets);
                }

                for (int index = 0; index < targets.Length; index++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    ResidualCleanupTarget target = targets[index];
                    progress?.Report(new ResidualCleanupProgress(
                        target.TargetId,
                        index,
                        targets.Length,
                        target.RequiresOwnershipVerification
                            ? $"'{target.DisplayIdentifier}' 소유권 확인 중"
                            : target.Action == ResidualCleanupAction.RestoreNetworkConnection
                                ? $"네트워크 '{target.DisplayIdentifier}' 연결 복구 중"
                                : $"{target.ResourceKind} '{target.DisplayIdentifier}' 정리 중"));
                    try
                    {
                        await RetryTargetAsync(target, dockerService, cancellationToken);
                    }
                    finally
                    {
                        operation.UpdatedAtUtc = DateTimeOffset.UtcNow;
                        RaiseChanged();
                    }
                }

                progress?.Report(new ResidualCleanupProgress(
                    string.Empty,
                    targets.Length,
                    targets.Length,
                    "잔여 리소스 정리 시도가 완료되었습니다."));
                return CreateAttemptResult(operation.OperationId, targets);
            }
            finally
            {
                _retryGate.Release();
            }
        }

        public bool RemoveResolvedOperation(string operationId)
        {
            if (string.IsNullOrWhiteSpace(operationId)) return false;

            bool removed;
            lock (_sync)
            {
                removed = _operations.RemoveAll(operation =>
                    operation.OperationId.Equals(operationId, StringComparison.Ordinal) &&
                    operation.IsResolved) > 0;
            }

            if (removed) RaiseChanged();
            return removed;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _retryGate.Dispose();
        }

        private async Task RetryTargetAsync(
            ResidualCleanupTarget target,
            IDockerService dockerService,
            CancellationToken cancellationToken)
        {
            target.AttemptCount++;
            target.LastAttemptedAtUtc = DateTimeOffset.UtcNow;
            target.ResolvedAtUtc = null;
            target.LastError = string.Empty;

            if (target.Action == ResidualCleanupAction.DeleteResource && !target.CreatedByOperation)
            {
                MarkBlocked(target, "이 작업에서 생성한 리소스임을 확인할 수 없어 자동 삭제하지 않았습니다.");
                return;
            }

            target.State = ResidualCleanupState.Cleaning;
            RaiseChanged();

            try
            {
                if (target.Action == ResidualCleanupAction.DeleteResource &&
                    target.RequiresOwnershipVerification)
                {
                    if (string.IsNullOrWhiteSpace(target.OwnershipLabelKey) ||
                        string.IsNullOrWhiteSpace(target.OwnershipLabelValue))
                    {
                        MarkBlocked(
                            target,
                            "생성 여부가 불확실한 리소스의 소유권 정보가 없어 자동 삭제하지 않았습니다.");
                        return;
                    }

                    List<OwnedCleanupResource> matches = await FindOwnedResourcesAsync(
                        target,
                        dockerService,
                        cancellationToken);
                    if (matches.Count == 0)
                    {
                        target.State = ResidualCleanupState.AlreadyAbsent;
                        target.RequiresOwnershipVerification = false;
                        target.LastError = string.Empty;
                        target.ResolvedAtUtc = DateTimeOffset.UtcNow;
                        return;
                    }

                    if (matches.Count > 1)
                    {
                        MarkBlocked(
                            target,
                            $"소유권 정보가 일치하는 {matches.Count}개 리소스가 발견되어 자동 삭제하지 않았습니다.");
                        return;
                    }

                    OwnedCleanupResource match = matches[0];
                    target.ResourceId = match.Id;
                    if (!string.IsNullOrWhiteSpace(match.Name))
                        target.ResourceName = match.Name;
                    target.RequiresOwnershipVerification = false;
                }

                string identifier = TargetIdentifier(target);
                if (target.Action == ResidualCleanupAction.RestoreNetworkConnection)
                {
                    if (target.ResourceKind != ResidualCleanupResourceKind.Network ||
                        string.IsNullOrWhiteSpace(target.RelatedResourceId))
                    {
                        throw new InvalidOperationException("복구할 네트워크 또는 컨테이너 식별자가 없습니다.");
                    }

                    await dockerService.ConnectNetworkAsync(
                        identifier,
                        target.RelatedResourceId,
                        target.NetworkConnectionOptions?.HasAnyOption == true
                            ? target.NetworkConnectionOptions
                            : null,
                        cancellationToken);
                    target.State = ResidualCleanupState.Removed;
                    target.ResolvedAtUtc = DateTimeOffset.UtcNow;
                    return;
                }

                switch (target.ResourceKind)
                {
                    case ResidualCleanupResourceKind.Container:
                        Docker.DotNet.Models.ContainerInspectResponse container =
                            await dockerService.InspectContainerAsync(identifier, cancellationToken);
                        if (string.IsNullOrWhiteSpace(target.ResourceId) &&
                            string.IsNullOrWhiteSpace(target.OwnershipLabelKey))
                        {
                            MarkBlocked(target, "안전하게 식별할 컨테이너 ID나 소유권 라벨이 없어 자동 삭제하지 않았습니다.");
                            return;
                        }
                        if (!HasExpectedOwnership(container.Config?.Labels, target))
                        {
                            MarkBlocked(target, CreateOwnershipMismatchMessage(target));
                            return;
                        }
                        cancellationToken.ThrowIfCancellationRequested();
                        await dockerService.RemoveContainerAsync(identifier, cancellationToken);
                        break;

                    case ResidualCleanupResourceKind.SwarmService:
                        DockerContainer? swarmService = (await GetSwarmServicesAsync(
                                dockerService,
                                cancellationToken))
                            .FirstOrDefault(service =>
                                service.Id.Equals(identifier, StringComparison.OrdinalIgnoreCase));
                        if (swarmService == null)
                        {
                            target.State = ResidualCleanupState.AlreadyAbsent;
                            target.ResolvedAtUtc = DateTimeOffset.UtcNow;
                            return;
                        }
                        if (!HasExpectedOwnership(swarmService.Labels, target))
                        {
                            MarkBlocked(target, CreateOwnershipMismatchMessage(target));
                            return;
                        }
                        cancellationToken.ThrowIfCancellationRequested();
                        await dockerService.RemoveSwarmServiceAsync(identifier);
                        break;

                    case ResidualCleanupResourceKind.Volume:
                        if (string.IsNullOrWhiteSpace(target.OwnershipLabelKey))
                        {
                            MarkBlocked(target, "이름이 재사용될 수 있는 볼륨의 소유권 라벨이 없어 자동 삭제하지 않았습니다.");
                            return;
                        }
                        List<string> users = await dockerService.GetContainersUsingVolumeAsync(
                            identifier,
                            cancellationToken);
                        if (users.Count > 0)
                        {
                            MarkBlocked(
                                target,
                                "다른 컨테이너가 이 볼륨을 사용하고 있습니다: " + string.Join(", ", users));
                            return;
                        }
                        Docker.DotNet.Models.VolumeResponse volume =
                            await dockerService.InspectVolumeAsync(identifier, cancellationToken);
                        if (!HasExpectedOwnership(volume.Labels, target))
                        {
                            MarkBlocked(target, CreateOwnershipMismatchMessage(target));
                            return;
                        }
                        if ((target.OwnershipLabelKey == "com.dockerdiagram.binding" ||
                             !string.IsNullOrWhiteSpace(target.VolumeRuntimeVersion)) &&
                            !DiagramSynchronizationOwnership.MatchesVolumeCreationVersion(volume, identifier, target.VolumeRuntimeVersion))
                        {
                            MarkBlocked(target, "볼륨이 교체되었거나 원래 볼륨의 생성 정보를 확인할 수 없어 삭제를 중단했습니다.");
                            return;
                        }
                        cancellationToken.ThrowIfCancellationRequested();
                        await dockerService.RemoveVolumeAsync(
                            identifier,
                            force: false,
                            cancellationToken: cancellationToken);
                        break;

                    case ResidualCleanupResourceKind.Network:
                        Docker.DotNet.Models.NetworkResponse network =
                            await dockerService.InspectNetworkAsync(identifier, cancellationToken);
                        if (string.IsNullOrWhiteSpace(target.ResourceId) &&
                            string.IsNullOrWhiteSpace(target.OwnershipLabelKey))
                        {
                            MarkBlocked(target, "안전하게 식별할 네트워크 ID나 소유권 라벨이 없어 자동 삭제하지 않았습니다.");
                            return;
                        }
                        if (!HasExpectedOwnership(network.Labels, target))
                        {
                            MarkBlocked(target, CreateOwnershipMismatchMessage(target));
                            return;
                        }
                        int connectedContainerCount = network.Containers?.Count ?? 0;
                        if (connectedContainerCount > 0)
                        {
                            MarkBlocked(
                                target,
                                $"{connectedContainerCount}개 컨테이너가 이 네트워크에 연결되어 있습니다.");
                            return;
                        }
                        cancellationToken.ThrowIfCancellationRequested();
                        await dockerService.RemoveNetworkAsync(identifier, cancellationToken);
                        break;

                    case ResidualCleanupResourceKind.Image:
                        if (string.IsNullOrWhiteSpace(target.ResourceId))
                        {
                            MarkBlocked(
                                target,
                                "이름이 재사용될 수 있는 이미지의 정확한 ID가 없어 자동 삭제하지 않았습니다.");
                            return;
                        }
                        cancellationToken.ThrowIfCancellationRequested();
                        await dockerService.DeleteImageAsync(target.ResourceId, force: false);
                        break;

                    default:
                        throw new ArgumentOutOfRangeException(
                            nameof(target),
                            target.ResourceKind,
                            "지원하지 않는 잔여 리소스 종류입니다.");
                }

                target.State = ResidualCleanupState.Removed;
                target.RequiresOwnershipVerification = false;
                target.ResolvedAtUtc = DateTimeOffset.UtcNow;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                target.State = ResidualCleanupState.Pending;
                target.LastError = "정리 작업이 취소되었습니다.";
                throw;
            }
            catch (Exception ex) when (
                target.Action == ResidualCleanupAction.DeleteResource &&
                DockerErrorClassifier.IsNotFound(ex))
            {
                target.State = ResidualCleanupState.AlreadyAbsent;
                target.LastError = string.Empty;
                target.ResolvedAtUtc = DateTimeOffset.UtcNow;
            }
            catch (Exception ex) when (DockerErrorClassifier.IsConflict(ex))
            {
                bool connectionPresent = false;
                if (target.Action == ResidualCleanupAction.RestoreNetworkConnection)
                {
                    try
                    {
                        connectionPresent = await IsExpectedNetworkConnectionPresentAsync(
                            target,
                            dockerService,
                            cancellationToken);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        target.State = ResidualCleanupState.Pending;
                        target.LastError = "정리 작업이 취소되었습니다.";
                        throw;
                    }
                }

                if (connectionPresent)
                {
                    target.State = ResidualCleanupState.Removed;
                    target.LastError = string.Empty;
                    target.ResolvedAtUtc = DateTimeOffset.UtcNow;
                }
                else
                {
                    MarkBlocked(target, ex.GetBaseException().Message);
                }
            }
            catch (Exception ex)
            {
                if (target.Action == ResidualCleanupAction.RestoreNetworkConnection &&
                    DockerErrorClassifier.IsNotFound(ex))
                {
                    MarkBlocked(target, ex.GetBaseException().Message);
                }
                else
                {
                    target.State = ResidualCleanupState.Failed;
                    target.LastError = ex.GetBaseException().Message;
                }
            }
        }

        private static async Task<List<OwnedCleanupResource>> FindOwnedResourcesAsync(
            ResidualCleanupTarget target,
            IDockerService dockerService,
            CancellationToken cancellationToken)
        {
            List<OwnedCleanupResource> resources = target.ResourceKind switch
            {
                ResidualCleanupResourceKind.Container =>
                    (await dockerService.GetContainersAsync(cancellationToken))
                    .Select(resource => new OwnedCleanupResource(
                        resource.Id,
                        resource.Name,
                        resource.Labels))
                    .ToList(),
                ResidualCleanupResourceKind.SwarmService =>
                    (await GetSwarmServicesAsync(dockerService, cancellationToken))
                    .Select(resource => new OwnedCleanupResource(
                        resource.Id,
                        resource.Name,
                        resource.Labels))
                    .ToList(),
                ResidualCleanupResourceKind.Volume =>
                    (await dockerService.GetVolumesAsync(cancellationToken))
                    .Select(resource => new OwnedCleanupResource(
                        resource.Name,
                        resource.Name,
                        resource.Labels))
                    .ToList(),
                ResidualCleanupResourceKind.Network =>
                    (await dockerService.GetNetworksAsync(cancellationToken))
                    .Select(resource => new OwnedCleanupResource(
                        resource.Id,
                        resource.Name,
                        resource.Labels))
                    .ToList(),
                _ => []
            };

            return resources
                .Where(resource => HasExpectedOwnership(resource.Labels, target))
                .Where(resource => HasExpectedResourceIdentity(resource, target))
                .ToList();
        }

        private static bool HasExpectedResourceIdentity(
            OwnedCleanupResource resource,
            ResidualCleanupTarget target)
        {
            if (!string.IsNullOrWhiteSpace(target.ResourceId))
            {
                return resource.Id.Equals(target.ResourceId, target.ResourceKind == ResidualCleanupResourceKind.Volume
                    ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);
            }

            if (!string.IsNullOrWhiteSpace(target.OwnershipResourceKey))
            {
                return resource.Labels.TryGetValue(
                           "com.dockerdiagram.resource",
                           out string? actualResourceKey) &&
                       string.Equals(
                           actualResourceKey,
                           target.OwnershipResourceKey,
                           StringComparison.OrdinalIgnoreCase) &&
                       resource.Labels.TryGetValue(
                           "com.dockerdiagram.resource-type",
                           out string? actualResourceType) &&
                       string.Equals(
                           actualResourceType,
                           GetExpectedResourceType(target.ResourceKind),
                           StringComparison.OrdinalIgnoreCase);
            }

            return false;
        }

        private static string GetExpectedResourceType(ResidualCleanupResourceKind resourceKind) =>
            resourceKind switch
            {
                ResidualCleanupResourceKind.Container => "container",
                ResidualCleanupResourceKind.SwarmService => "service",
                ResidualCleanupResourceKind.Volume => "volume",
                ResidualCleanupResourceKind.Network => "network",
                ResidualCleanupResourceKind.Image => "image",
                _ => string.Empty
            };

        private static async Task<List<DockerContainer>> GetSwarmServicesAsync(
            IDockerService dockerService,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            List<DockerContainer> services = await dockerService.GetSwarmServicesAsync();
            cancellationToken.ThrowIfCancellationRequested();
            return services;
        }

        private sealed record OwnedCleanupResource(
            string Id,
            string Name,
            IDictionary<string, string> Labels);

        private static async Task<bool> IsExpectedNetworkConnectionPresentAsync(
            ResidualCleanupTarget target,
            IDockerService dockerService,
            CancellationToken cancellationToken)
        {
            try
            {
                Docker.DotNet.Models.ContainerInspectResponse container =
                    await dockerService.InspectContainerAsync(
                        target.RelatedResourceId,
                        cancellationToken);
                if (container.NetworkSettings?.Networks == null) return false;

                Docker.DotNet.Models.EndpointSettings? actual =
                    container.NetworkSettings.Networks
                    .Where(pair => string.Equals(
                            pair.Value.NetworkID,
                            target.ResourceId,
                            StringComparison.OrdinalIgnoreCase))
                    .Select(pair => pair.Value)
                    .FirstOrDefault();
                if (actual == null) return false;

                ContainerNetworkOptions? expected = target.NetworkConnectionOptions;
                if (expected?.HasAnyOption != true) return true;

                if (!MatchesOptionalValue(
                        expected.StaticIPv4,
                        actual.IPAMConfig?.IPv4Address)) return false;
                if (!MatchesOptionalValue(
                        expected.StaticIPv6,
                        actual.IPAMConfig?.IPv6Address)) return false;
                if (expected.Aliases.Any(alias =>
                        actual.Aliases?.Contains(alias, StringComparer.OrdinalIgnoreCase) != true))
                {
                    return false;
                }

                return expected.DriverOptions.All(option =>
                    actual.DriverOpts != null &&
                    actual.DriverOpts.TryGetValue(option.Key, out string? value) &&
                    string.Equals(value, option.Value, StringComparison.Ordinal));
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception inspectException)
            {
                AppLog.Warning("네트워크 연결 복구 상태 확인 실패", inspectException);
                return false;
            }
        }

        private static bool MatchesOptionalValue(string expected, string? actual) =>
            string.IsNullOrWhiteSpace(expected) ||
            string.Equals(expected.Trim(), actual?.Trim(), StringComparison.OrdinalIgnoreCase);

        private ResidualCleanupOperation FindOperation(string operationId)
        {
            lock (_sync)
            {
                return _operations.FirstOrDefault(operation =>
                           operation.OperationId.Equals(operationId, StringComparison.Ordinal)) ??
                       throw new InvalidOperationException("잔여 리소스 정리 작업을 찾을 수 없습니다.");
            }
        }

        private static void EnsureMatchingConnection(
            ResidualCleanupOperation operation,
            ConnectionProfile connectionProfile)
        {
            if (!ResidualCleanupConnectionIdentity.Matches(operation, connectionProfile))
            {
                throw new InvalidOperationException(
                    $"이 잔여 리소스는 '{operation.ConnectionName}' 연결에서 생성되었습니다. " +
                    "동일한 Docker 연결에서 다시 시도하세요.");
            }
        }

        private static void MarkBlockedByConnection(
            ResidualCleanupTarget target,
            Exception exception)
        {
            target.AttemptCount++;
            target.LastAttemptedAtUtc = DateTimeOffset.UtcNow;
            MarkBlocked(
                target,
                "Docker 연결을 확인할 수 없어 정리를 시작하지 않았습니다: " +
                exception.GetBaseException().Message);
        }

        private static void MarkBlocked(ResidualCleanupTarget target, string message)
        {
            target.State = ResidualCleanupState.Blocked;
            target.LastError = message;
            target.ResolvedAtUtc = null;
        }

        private static bool HasExpectedOwnership(
            IDictionary<string, string>? labels,
            ResidualCleanupTarget target)
        {
            if (string.IsNullOrWhiteSpace(target.OwnershipLabelKey))
                return true;

            if (labels == null ||
                !labels.TryGetValue(target.OwnershipLabelKey, out string? actualValue) ||
                !string.Equals(
                    actualValue,
                    target.OwnershipLabelValue,
                    StringComparison.Ordinal))
            {
                return false;
            }

            if (string.IsNullOrWhiteSpace(target.OwnershipResourceKey))
                return true;

            return labels.TryGetValue(
                       "com.dockerdiagram.resource",
                       out string? actualResourceKey) &&
                   string.Equals(
                       actualResourceKey,
                       target.OwnershipResourceKey,
                       StringComparison.OrdinalIgnoreCase) &&
                   labels.TryGetValue(
                       "com.dockerdiagram.resource-type",
                       out string? actualResourceType) &&
                   string.Equals(
                       actualResourceType,
                       GetExpectedResourceType(target.ResourceKind),
                       StringComparison.OrdinalIgnoreCase);
        }

        private static string CreateOwnershipMismatchMessage(ResidualCleanupTarget target) =>
            $"리소스의 소유권 또는 식별 라벨이 원래 작업과 일치하지 않아 삭제하지 않았습니다. " +
            $"확인한 소유권 라벨: '{target.OwnershipLabelKey}'";

        private static ResidualCleanupAttemptResult CreateAttemptResult(
            string operationId,
            ResidualCleanupTarget[] targets) =>
            new(
                operationId,
                targets.Length,
                targets.Count(target => target.State == ResidualCleanupState.Removed),
                targets.Count(target => target.State == ResidualCleanupState.AlreadyAbsent),
                targets.Count(target => target.State == ResidualCleanupState.Blocked),
                targets.Count(target => target.State == ResidualCleanupState.Failed));

        private static string TargetIdentifier(ResidualCleanupTarget target) =>
            target.ResourceKind == ResidualCleanupResourceKind.Volume
                ? FirstNonEmpty(target.ResourceName, target.ResourceId)
                : FirstNonEmpty(target.ResourceId, target.ResourceName);

        private static string TargetDeduplicationKey(ResidualCleanupTarget target) =>
            $"{target.Action}:{target.ResourceKind}:{TargetIdentifier(target).Trim()}:" +
            $"{target.RelatedResourceId}:{target.OwnershipLabelKey}:" +
            $"{target.OwnershipLabelValue}:{target.OwnershipResourceKey}:{target.VolumeRuntimeVersion}";

        private static string FirstNonEmpty(string? first, string? second) =>
            !string.IsNullOrWhiteSpace(first)
                ? first.Trim()
                : second?.Trim() ?? string.Empty;

        private static bool SameConnection(
            ResidualCleanupOperation first,
            ResidualCleanupOperation second) =>
            ResidualCleanupConnectionIdentity.Matches(first, second);

        private void RaiseChanged()
        {
            if (_store != null)
            {
                lock (_storeSync)
                    _store.Save(GetOperations());
            }
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }
}
