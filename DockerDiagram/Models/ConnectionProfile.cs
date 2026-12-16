using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json.Serialization;
using DockerDiagram.Infrastructure;

namespace DockerDiagram.Models
{
    /// <summary>
    /// Docker Engine 연결에 필요한 프로필 정보를 담습니다.
    /// 로컬 PC 접속뿐만 아니라 SSH 원격 접속에 필요한 네트워크 정보를 모두 포함합니다.
    /// </summary>
    public class ConnectionProfile
    {
        public const string DefaultRemoteDockerSocketPath = "/var/run/docker.sock";

        public string ProfileId { get; set; } = Guid.NewGuid().ToString(); // 프로필 고유 식별자
        public string Name { get; set; } = "Local Docker"; // UI 탭 등에 표시될 연결 이름
        public EndpointType Type { get; set; } = EndpointType.Local; // 접속 방식 (Local, SshRemote 등)
        public RuntimeKind RuntimeKind { get; set; } = RuntimeKind.DockerEngine; // 이 연결에서 보는 리소스 런타임
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool RequiresRuntimeAttachment { get; set; }
        internal string? RuntimeAttachmentError { get; set; }

        // =====================================
        // [SSH 원격 접속 전용 데이터]
        // =====================================
        public string? HostIp { get; set; } // 원격 서버 IP 주소
        public string? SshUsername { get; set; } // 원격 서버 SSH 로그인 계정명 (예: ubuntu, root)
        public int SshPort { get; set; } = 22; // SSH 접속 포트 (기본값 22)

        internal SshTunnelManager.TunnelLease? SshTunnel { get; set; }
        internal bool HasLiveSshTunnel => SshTunnel?.IsAlive == true;
        public string? SshKeyFilePath { get; set; } // 자동 재접속을 위한 SSH 프라이빗 키(.pem) 파일 경로
        public string RemoteDockerSocketPath { get; set; } = DefaultRemoteDockerSocketPath; // 원격 호스트의 Docker Unix 소켓

        // =====================================
        // [Docker CLI context 직접 연결 전용 데이터]
        // =====================================
        public string? DockerContextName { get; set; } // 원본 Docker CLI context 이름
        public string? DockerEndpoint { get; set; } // npipe://, unix://, tcp:// 등 Docker context의 endpoint
        public bool DockerTlsEnabled { get; set; }
        public bool DockerTlsSkipVerify { get; set; }
        public string? DockerTlsCaPath { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool DockerTlsRequiresCustomCa { get; set; }

        internal bool UsesCustomDockerCa => DockerTlsRequiresCustomCa || !string.IsNullOrWhiteSpace(DockerTlsCaPath);
        public string? DockerTlsCertPath { get; set; }
        public string? DockerTlsKeyPath { get; set; }

        public string? KubernetesContextName { get; set; }
        public string? KubernetesServer { get; set; }
        public string? KubernetesNamespace { get; set; }
        public bool HasKubernetesTarget => !string.IsNullOrWhiteSpace(KubernetesContextName) &&
            !string.IsNullOrWhiteSpace(KubernetesServer);

        internal bool IsSameKubernetesTarget(ConnectionProfile other) =>
            HasKubernetesTarget && other.HasKubernetesTarget
                ? string.Equals(KubernetesContextName, other.KubernetesContextName, StringComparison.Ordinal) &&
                  string.Equals(KubernetesServer, other.KubernetesServer, StringComparison.Ordinal) &&
                  string.Equals(KubernetesNamespace ?? "default", other.KubernetesNamespace ?? "default", StringComparison.Ordinal)
                : !HasKubernetesTarget && !other.HasKubernetesTarget && ProfileId == other.ProfileId;

        internal static string GetRemoteDockerSocketPath(ConnectionProfile profile)
            => string.IsNullOrWhiteSpace(profile.RemoteDockerSocketPath)
                ? DefaultRemoteDockerSocketPath
                : profile.RemoteDockerSocketPath.Trim();

        internal static bool IsSameConnection(ConnectionProfile left, ConnectionProfile right)
        {
            if (left.RuntimeKind == RuntimeKind.Kubernetes || right.RuntimeKind == RuntimeKind.Kubernetes)
                return left.RuntimeKind == right.RuntimeKind && left.IsSameKubernetesTarget(right);

            if (left.Type != right.Type) return false;

            return left.Type switch
            {
                EndpointType.Local => true,
                EndpointType.SshRemote => IsSameSshConnection(left, right),
                EndpointType.DockerContext =>
                    IsSameDockerContextConnection(left, right),
                _ => false
            };
        }

        internal static bool IsSameSshConnection(ConnectionProfile left, ConnectionProfile right) =>
            IsSameSshTarget(left, right) &&
            string.Equals(NormalizeSshKeyPath(left.SshKeyFilePath), NormalizeSshKeyPath(right.SshKeyFilePath),
                StringComparison.OrdinalIgnoreCase);

        internal static bool IsSameSshTarget(ConnectionProfile left, ConnectionProfile right) =>
            string.Equals(left.HostIp, right.HostIp, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(left.SshUsername ?? "root", right.SshUsername ?? "root", StringComparison.Ordinal) &&
            left.SshPort == right.SshPort &&
            string.Equals(GetRemoteDockerSocketPath(left), GetRemoteDockerSocketPath(right), StringComparison.Ordinal);

        internal static string NormalizeSshKeyPath(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return string.Empty;
            try { return Path.GetFullPath(path.Trim()); }
            catch (ArgumentException) { return path.Trim(); }
            catch (NotSupportedException) { return path.Trim(); }
        }

        internal static bool IsSameDockerContextConnection(ConnectionProfile left, ConnectionProfile right) =>
            string.Equals(left.DockerEndpoint, right.DockerEndpoint, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(left.DockerTlsCaPath, right.DockerTlsCaPath, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(left.DockerTlsCertPath, right.DockerTlsCertPath, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(left.DockerTlsKeyPath, right.DockerTlsKeyPath, StringComparison.OrdinalIgnoreCase) &&
            left.DockerTlsEnabled == right.DockerTlsEnabled &&
            left.UsesCustomDockerCa == right.UsesCustomDockerCa &&
            left.DockerTlsSkipVerify == right.DockerTlsSkipVerify;

        internal void ApplySshAttachment(ConnectionProfile target)
        {
            SshTunnel = target.SshTunnel;
            SshKeyFilePath = target.SshKeyFilePath;
            HostIp = target.HostIp;
            SshUsername = target.SshUsername;
            SshPort = target.SshPort;
            RemoteDockerSocketPath = target.RemoteDockerSocketPath;
            RequiresRuntimeAttachment = false;
            RuntimeAttachmentError = null;
        }

        internal void ApplyDockerAttachment(ConnectionProfile target)
        {
            DockerContextName = target.DockerContextName;
            DockerEndpoint = target.DockerEndpoint;
            DockerTlsEnabled = target.DockerTlsEnabled;
            DockerTlsSkipVerify = target.DockerTlsSkipVerify;
            DockerTlsCaPath = target.DockerTlsCaPath;
            DockerTlsRequiresCustomCa = target.DockerTlsRequiresCustomCa;
            DockerTlsCertPath = target.DockerTlsCertPath;
            DockerTlsKeyPath = target.DockerTlsKeyPath;
            RequiresRuntimeAttachment = false;
            RuntimeAttachmentError = null;
        }

        internal ConnectionProfile CopyForRuntime(string profileId, RuntimeKind runtimeKind) =>
            new()
            {
                ProfileId = profileId,
                Name = Name,
                Type = Type,
                RuntimeKind = runtimeKind,
                RequiresRuntimeAttachment = RequiresRuntimeAttachment,
                RuntimeAttachmentError = RuntimeAttachmentError,
                HostIp = HostIp,
                SshUsername = SshUsername,
                SshPort = SshPort,
                SshTunnel = runtimeKind == RuntimeKind.Kubernetes ? null : SshTunnel,
                SshKeyFilePath = SshKeyFilePath,
                RemoteDockerSocketPath = RemoteDockerSocketPath,
                DockerContextName = DockerContextName,
                DockerEndpoint = DockerEndpoint,
                DockerTlsEnabled = DockerTlsEnabled,
                DockerTlsSkipVerify = DockerTlsSkipVerify,
                DockerTlsCaPath = DockerTlsCaPath,
                DockerTlsRequiresCustomCa = DockerTlsRequiresCustomCa,
                DockerTlsCertPath = DockerTlsCertPath,
                DockerTlsKeyPath = DockerTlsKeyPath,
                KubernetesContextName = KubernetesContextName,
                KubernetesServer = KubernetesServer,
                KubernetesNamespace = KubernetesNamespace
            };
    }

    public class DockerContextInfo
    {
        public string Name { get; set; } = "";
        public string Description { get; set; } = "";
        public string DockerEndpoint { get; set; } = "";
        public string Error { get; set; } = "";
        public bool IsCurrent { get; set; }
        public bool TlsEnabled { get; set; }
        public bool TlsSkipVerify { get; set; }
        public string TlsPath { get; set; } = "";
        public List<string> TlsFiles { get; set; } = [];

        public bool IsDefault => string.Equals(Name, "default", System.StringComparison.OrdinalIgnoreCase);
        public string CurrentText => IsCurrent ? "*" : "";
        public string StatusText => string.IsNullOrWhiteSpace(Error) ? "준비" : Error;
    }
}
