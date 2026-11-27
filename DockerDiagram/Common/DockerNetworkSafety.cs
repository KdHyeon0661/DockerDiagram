using System;
using Docker.DotNet.Models;
using DockerDiagram.Models;

namespace DockerDiagram.Common
{
    /// <summary>
    /// Docker가 직접 관리하므로 일반 리소스 삭제 흐름에서 제거하면 안 되는 네트워크를 판별합니다.
    /// </summary>
    public static class DockerNetworkSafety
    {
        public const string Bridge = "bridge";
        public const string Host = "host";
        public const string None = "none";
        public const string Ingress = "ingress";
        public const string GatewayBridge = "docker_gwbridge";

        public static bool IsBuiltInContainerNetwork(string? name) =>
            EqualsName(name, Bridge) || EqualsName(name, Host) || EqualsName(name, None);

        public static bool IsSwarmManaged(string? name, bool isIngress = false) =>
            isIngress || EqualsName(name, Ingress) || EqualsName(name, GatewayBridge);

        public static bool IsIngress(string? name) => EqualsName(name, Ingress);

        public static bool DisallowsEndpointOptions(string? driver) =>
            EqualsName(driver, Host) || EqualsName(driver, None);

        public static bool ShouldCreateDiagramGroup(string? name) =>
            !string.IsNullOrWhiteSpace(name) && !IsBuiltInContainerNetwork(name) && !IsSwarmManaged(name);

        public static bool IsUserSelectable(string? name) =>
            !string.IsNullOrWhiteSpace(name) &&
            !EqualsName(name, None) &&
            !EqualsName(name, Host) &&
            !IsSwarmManaged(name);

        public static bool IsProtected(string? name, bool isIngress = false)
        {
            return IsBuiltInContainerNetwork(name) || IsSwarmManaged(name, isIngress);
        }

        internal static DockerNetworkGroup? ResolveSelection(IEnumerable<DockerNetworkGroup> networks, string selection)
        {
            var named = new List<DockerNetworkGroup>();
            foreach (DockerNetworkGroup network in networks)
            {
                if (string.IsNullOrWhiteSpace(network.Id))
                    continue;
                if (string.Equals(network.Id, selection, StringComparison.OrdinalIgnoreCase))
                    return network;
                if (string.Equals(network.Name, selection, StringComparison.Ordinal))
                    named.Add(network);
            }
            if (named.Count > 1)
                throw new InvalidOperationException($"'{selection}' 이름의 네트워크가 여러 개 있습니다. Docker ID를 선택해 주세요.");
            return named.SingleOrDefault();
        }

        internal static string RequireEndpointIdentity(string name, EndpointSettings? endpoint)
        {
            if (!string.IsNullOrWhiteSpace(endpoint?.NetworkID))
                return endpoint.NetworkID;
            if (IsProtected(name))
                return name;
            throw new InvalidOperationException($"'{name}' 네트워크의 Docker ID를 확인할 수 없습니다.");
        }

        internal static string ResolveRecreationMode(ContainerInspectResponse source)
        {
            string mode = source.HostConfig?.NetworkMode ?? string.Empty;
            var endpoints = source.NetworkSettings?.Networks;
            if (endpoints != null)
            {
                foreach (var (name, endpoint) in endpoints)
                    _ = RequireEndpointIdentity(name, endpoint);
            }
            if (string.IsNullOrWhiteSpace(mode) || IsBuiltInContainerNetwork(mode) ||
                mode == "default" || mode.StartsWith("container:", StringComparison.Ordinal))
                return mode;
            if (endpoints != null && endpoints.TryGetValue(mode, out EndpointSettings? current))
                return RequireEndpointIdentity(mode, current);
            if (endpoints?.Values.Any(endpoint =>
                    string.Equals(endpoint?.NetworkID, mode, StringComparison.OrdinalIgnoreCase)) == true)
                return mode;
            throw new InvalidOperationException($"'{mode}' 네트워크 모드의 Docker ID를 확인할 수 없습니다.");
        }

        private static bool EqualsName(string? left, string right) =>
            string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
    }
}
