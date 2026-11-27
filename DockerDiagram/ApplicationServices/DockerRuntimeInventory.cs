using DockerDiagram.Common;
using DockerDiagram.Contracts;
using DockerDiagram.Diagram;
using DockerDiagram.Models;

namespace DockerDiagram.ApplicationServices
{
    internal sealed record DockerRuntimeInventory
    {
        // null은 조회 실패 또는 미지원이며, 빈 목록은 조회에 성공한 결과입니다.
        public List<DockerContainer>? Containers { get; init; }
        public List<DockerVolume>? Volumes { get; init; }
        public List<DockerNetworkGroup>? Networks { get; init; }
        public List<DockerImage>? Images { get; init; }
        public List<DockerSwarmNode>? SwarmNodes { get; init; }
        public List<SwarmDataResourceSnapshot>? Secrets { get; init; }
        public List<SwarmDataResourceSnapshot>? Configs { get; init; }

        public static async Task<DockerRuntimeInventory> ReadAsync(
            IDockerService service,
            bool isSwarm,
            CancellationToken cancellationToken)
        {
            Task<List<DockerContainer>?> containers = ReadSectionAsync<DockerContainer>(
                isSwarm ? "services" : "containers",
                isSwarm ? service.GetSwarmServicesAsync : () => service.GetContainersAsync(cancellationToken),
                cancellationToken);
            Task<List<DockerVolume>?> volumes = ReadSectionAsync(
                "volumes", () => service.GetVolumesAsync(cancellationToken), cancellationToken);
            Task<List<DockerNetworkGroup>?> networks = ReadSectionAsync("networks", async () =>
            {
                List<DockerNetworkGroup> result = await service.GetNetworksAsync(cancellationToken);
                return isSwarm ? result.Where(SwarmResourceFilter.IsOverlayNetwork).ToList() : result;
            }, cancellationToken);

            Task<List<DockerImage>?> images = isSwarm
                ? Task.FromResult<List<DockerImage>?>(null)
                : ReadSectionAsync("images", service.GetImagesAsync, cancellationToken);
            Task<List<DockerSwarmNode>?> nodes = isSwarm
                ? ReadSectionAsync("swarm-nodes", service.GetSwarmNodesAsync, cancellationToken)
                : Task.FromResult<List<DockerSwarmNode>?>(null);
            Task<List<SwarmDataResourceSnapshot>?> secrets =
                ReadSwarmDataAsync(service, isSwarm, SwarmDataResourceKind.Secret, cancellationToken);
            Task<List<SwarmDataResourceSnapshot>?> configs =
                ReadSwarmDataAsync(service, isSwarm, SwarmDataResourceKind.Config, cancellationToken);

            await Task.WhenAll(containers, volumes, networks, images, nodes, secrets, configs);
            cancellationToken.ThrowIfCancellationRequested();
            return new DockerRuntimeInventory
            {
                Containers = await containers,
                Volumes = await volumes,
                Networks = await networks,
                Images = await images,
                SwarmNodes = await nodes,
                Secrets = await secrets,
                Configs = await configs
            };
        }

        internal async Task CompleteContainerAttachmentsAsync(IDockerService service, CancellationToken cancellationToken)
        {
            if (Containers == null)
                return;

            // Normally the list endpoint provides both sections in one call. Some
            // engines omit a section, so inspect only those rows before classifying them.
            foreach (DockerContainer container in Containers.Where(container => !string.IsNullOrWhiteSpace(container.Id) &&
                         (container.ObservedMounts == null || container.ObservedNetworks == null)))
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var inspect = await service.InspectContainerAsync(container.Id, cancellationToken);
                    container.ObservedMounts ??= ContainerMountMapper.FromInspect(inspect.Mounts, inspect.HostConfig?.Mounts);
                    container.ObservedNetworks ??= inspect.NetworkSettings?.Networks?
                        .Select(network => new DockerNetworkAttachment(
                            network.Value?.NetworkID ?? string.Empty, network.Key)).ToArray() ?? [];
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                {
                    AppLog.WarningThrottled("docker-list-attachments", "Docker 컨테이너 연결 정보 조회 실패", ex);
                }
            }
        }

        public DockerRuntimeInventory RetainFailedSections(DockerRuntimeInventory previous) => new()
        {
            Containers = Containers ?? previous.Containers,
            Volumes = Volumes ?? previous.Volumes,
            Networks = Networks ?? previous.Networks,
            Images = Images ?? previous.Images,
            SwarmNodes = SwarmNodes ?? previous.SwarmNodes,
            Secrets = Secrets ?? previous.Secrets,
            Configs = Configs ?? previous.Configs
        };

        public List<string> GetFailedSections(bool isSwarm)
        {
            var failures = new List<string>();
            if (Containers == null) failures.Add(isSwarm ? "Services" : "Containers");
            if (Volumes == null) failures.Add(isSwarm ? "Manager Host Volumes" : "Volumes");
            if (Networks == null) failures.Add(isSwarm ? "Overlay Networks" : "Networks");
            if (!isSwarm && Images == null) failures.Add("Images");
            if (isSwarm)
            {
                if (SwarmNodes == null) failures.Add("Nodes");
                if (Secrets == null) failures.Add("Secrets");
                if (Configs == null) failures.Add("Configs");
            }
            return failures;
        }

        private static Task<List<SwarmDataResourceSnapshot>?> ReadSwarmDataAsync(
            IDockerService service,
            bool isSwarm,
            SwarmDataResourceKind kind,
            CancellationToken cancellationToken)
        {
            return isSwarm && service is ISwarmDataResourceQueryService query
                ? ReadSectionAsync(
                    kind.ToString(),
                    async () => (await query.GetSwarmDataResourcesAsync(kind, cancellationToken)).ToList(),
                    cancellationToken)
                : Task.FromResult<List<SwarmDataResourceSnapshot>?>(null);
        }

        private static async Task<List<T>?> ReadSectionAsync<T>(
            string section,
            Func<Task<List<T>>> readAsync,
            CancellationToken cancellationToken)
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                return await readAsync();
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                AppLog.WarningThrottled($"resource-sync-{section}", $"Docker {section} 목록 갱신 실패", ex);
                return null;
            }
        }
    }
}
