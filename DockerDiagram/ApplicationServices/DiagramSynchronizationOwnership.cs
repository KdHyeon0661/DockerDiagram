using System.Text.Json;
using Docker.DotNet.Models;
using DockerDiagram.Contracts;
using DockerDiagram.Models;

namespace DockerDiagram.ApplicationServices
{
    internal static class DiagramSynchronizationOwnership
    {
        private const string ExplicitPrefix = "explicit-runtime-id:";

        internal static bool HasManagementLabels(IDictionary<string, string>? labels) =>
            TryGetLabel(labels, "com.dockerdiagram.sheet", out _) ||
            TryGetLabel(labels, "com.dockerdiagram.binding", out _);

        public static bool HasManagedIdentity(
            IDictionary<string, string>? labels,
            string sheetId,
            string bindingId) =>
            TryGetLabel(labels, "com.dockerdiagram.sheet", out string managedSheetId) &&
            TryGetLabel(labels, "com.dockerdiagram.binding", out string managedBindingId) &&
            string.Equals(managedSheetId, sheetId, StringComparison.Ordinal) &&
            string.Equals(managedBindingId, bindingId, StringComparison.Ordinal);

        private static bool TryGetLabel(
            IDictionary<string, string>? labels,
            string key,
            out string value)
        {
            if (labels != null)
            {
                if (labels.TryGetValue(key, out string? direct))
                {
                    value = direct ?? string.Empty;
                    return true;
                }
                foreach ((string candidateKey, string candidateValue) in labels)
                {
                    if (!string.Equals(candidateKey, key, StringComparison.OrdinalIgnoreCase))
                        continue;
                    value = candidateValue ?? string.Empty;
                    return true;
                }
            }

            value = string.Empty;
            return false;
        }

        internal static string CreateVolumeVersion(string? createdAt, IDictionary<string, string>? labels)
        {
            TryGetLabel(labels, "com.dockerdiagram.sheet", out string sheetId);
            TryGetLabel(labels, "com.dockerdiagram.binding", out string bindingId);
            TryGetLabel(labels, ResidualCleanupOwnership.OperationLabelKey, out string operationId);
            if (string.IsNullOrWhiteSpace(createdAt) &&
                (string.IsNullOrWhiteSpace(sheetId) || string.IsNullOrWhiteSpace(bindingId)) &&
                string.IsNullOrWhiteSpace(operationId))
                return string.Empty;

            return JsonSerializer.Serialize(new[] { createdAt ?? string.Empty, sheetId, bindingId, operationId });
        }

        internal static bool HasVolumeCreationTime(string version)
        {
            if (string.IsNullOrWhiteSpace(version)) return false;
            try
            {
                return JsonSerializer.Deserialize<string[]>(version) is [string createdAt, ..] &&
                       !string.IsNullOrWhiteSpace(createdAt);
            }
            catch (JsonException)
            {
                return false;
            }
        }

        internal static bool MatchesVolumeCreationVersion(VolumeResponse volume, string name, string version) =>
            !string.IsNullOrWhiteSpace(volume.CreatedAt) &&
            string.Equals(volume.Name, name, StringComparison.Ordinal) &&
            string.Equals(CreateVolumeVersion(volume.CreatedAt, volume.Labels), version, StringComparison.Ordinal);

        internal static async Task<string> TryReadVolumeVersionAsync(
            IVolumeService service, string name, CancellationToken cancellationToken = default)
        {
            try
            {
                var current = await service.InspectVolumeAsync(name, cancellationToken);
                return string.Equals(current.Name, name, StringComparison.Ordinal)
                    ? CreateVolumeVersion(current.CreatedAt, current.Labels) : string.Empty;
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                Common.AppLog.Warning($"볼륨 '{name}'의 생성 정보 확인 실패", error);
                return string.Empty;
            }
        }

        internal static async Task<string> ReadCreatedVolumeVersionAsync(
            IVolumeService service, string name, string operationId)
        {
            var current = await service.InspectVolumeAsync(name);
            if (!string.Equals(current.Name, name, StringComparison.Ordinal) ||
                !TryGetLabel(current.Labels, ResidualCleanupOwnership.OperationLabelKey, out string observedOperationId) ||
                !string.Equals(observedOperationId, operationId, StringComparison.Ordinal))
                throw new InvalidOperationException($"볼륨 '{name}'이 현재 작업에서 만든 볼륨인지 확인할 수 없습니다.");

            return CreateVolumeVersion(current.CreatedAt, current.Labels);
        }

        internal static async Task RequireVolumeVersionAsync(
            IVolumeService service, string name, string expectedVersion, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(expectedVersion))
                throw new InvalidOperationException("볼륨 생성 정보를 확인할 수 없습니다. Docker 목록을 새로고침한 뒤 볼륨을 다시 선택하세요.");

            var current = await service.InspectVolumeAsync(name, cancellationToken);
            if (!string.Equals(current.Name, name, StringComparison.Ordinal) ||
                !string.Equals(CreateVolumeVersion(current.CreatedAt, current.Labels), expectedVersion, StringComparison.Ordinal))
                throw new InvalidOperationException($"볼륨 '{name}'이 교체되었거나 소유 정보가 변경되었습니다. 목록에서 다시 선택하세요.");
        }

        public static string CreateExplicitClaim(string runtimeResourceId) =>
            string.IsNullOrWhiteSpace(runtimeResourceId)
                ? string.Empty
                : ExplicitPrefix + runtimeResourceId.Trim();

        public static bool IsExplicitlyClaimed(
            DiagramResourceBinding binding,
            string runtimeResourceId) =>
            IsExplicitlyClaimed(binding.OwnershipLabel, runtimeResourceId);

        public static bool IsExplicitlyClaimed(
            string ownershipMarker,
            string runtimeResourceId) =>
            !string.IsNullOrWhiteSpace(runtimeResourceId) &&
            string.Equals(
                ownershipMarker,
                CreateExplicitClaim(runtimeResourceId),
                StringComparison.OrdinalIgnoreCase);
    }
}
