using System.Security.Cryptography;
using System.Text;

namespace DockerDiagram.Models
{
    /// <summary>
    /// 인증 정보 없이 잔여 작업이 발생한 Docker endpoint를 다시 식별합니다.
    /// </summary>
    public static class ResidualCleanupConnectionIdentity
    {
        public static string Create(ConnectionProfile profile)
        {
            ArgumentNullException.ThrowIfNull(profile);

            if (profile.Type == EndpointType.Local)
                return "local-docker-engine";

            string endpoint = profile.Type switch
            {
                EndpointType.SshRemote =>
                    $"ssh-v2|{Normalize(profile.HostIp)}|{profile.SshPort}|" +
                    $"{profile.SshUsername?.Trim()}|" +
                    FirstNonEmpty(profile.RemoteDockerSocketPath, ConnectionProfile.DefaultRemoteDockerSocketPath).Trim(),
                EndpointType.DockerContext =>
                    $"context|{Normalize(FirstNonEmpty(profile.DockerEndpoint, profile.DockerContextName))}|" +
                    $"{profile.DockerTlsEnabled}|{profile.DockerTlsSkipVerify}",
                _ => $"{profile.Type}|{Normalize(profile.Name)}"
            };

            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(endpoint)));
        }

        public static bool Matches(
            ResidualCleanupOperation operation,
            ConnectionProfile profile)
        {
            ArgumentNullException.ThrowIfNull(operation);
            ArgumentNullException.ThrowIfNull(profile);

            if (!string.IsNullOrWhiteSpace(operation.ConnectionIdentity))
            {
                return operation.ConnectionIdentity.Equals(
                    Create(profile),
                    StringComparison.OrdinalIgnoreCase);
            }

            if (operation.ConnectionType == EndpointType.SshRemote || profile.Type == EndpointType.SshRemote)
                return false;

            if (!string.IsNullOrWhiteSpace(operation.ConnectionProfileId) &&
                operation.ConnectionProfileId.Equals(profile.ProfileId, StringComparison.Ordinal))
            {
                return true;
            }

            // 구버전 기록에는 지문이 없으므로 로컬 엔진만 안전하게 호환합니다.
            return operation.ConnectionType == EndpointType.Local &&
                   profile.Type == EndpointType.Local;
        }

        public static bool Matches(
            ResidualCleanupOperation first,
            ResidualCleanupOperation second)
        {
            if (!string.IsNullOrWhiteSpace(first.ConnectionIdentity) &&
                !string.IsNullOrWhiteSpace(second.ConnectionIdentity))
            {
                return first.ConnectionIdentity.Equals(
                    second.ConnectionIdentity,
                    StringComparison.OrdinalIgnoreCase);
            }

            if (first.ConnectionType == EndpointType.SshRemote || second.ConnectionType == EndpointType.SshRemote)
                return false;

            if (!string.IsNullOrWhiteSpace(first.ConnectionProfileId) &&
                !string.IsNullOrWhiteSpace(second.ConnectionProfileId) &&
                first.ConnectionProfileId.Equals(
                    second.ConnectionProfileId,
                    StringComparison.Ordinal))
            {
                return true;
            }

            return first.ConnectionType == EndpointType.Local &&
                   second.ConnectionType == EndpointType.Local;
        }

        private static string Normalize(string? value) =>
            value?.Trim().ToLowerInvariant() ?? string.Empty;

        private static string FirstNonEmpty(string? first, string? second) =>
            !string.IsNullOrWhiteSpace(first) ? first : second ?? string.Empty;
    }
}
