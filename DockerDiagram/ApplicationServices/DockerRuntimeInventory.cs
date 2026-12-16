using Docker.DotNet.Models;
using DockerDiagram.Common;
using DockerDiagram.Contracts;
using DockerDiagram.Diagram;
using DockerDiagram.Infrastructure;
using DockerDiagram.Models;

namespace DockerDiagram.ApplicationServices
{
    [Flags]
    internal enum DockerInventorySections
    {
        None = 0,
        Containers = 1 << 0,
        Volumes = 1 << 1,
        Networks = 1 << 2,
        Images = 1 << 3,
        Nodes = 1 << 4,
        Secrets = 1 << 5,
        Configs = 1 << 6,
        EngineTopology = Containers | Volumes | Networks,
        Engine = EngineTopology | Images,
        Swarm = EngineTopology | Nodes | Secrets | Configs,
        All = Engine | Swarm
    }

    internal sealed record DockerRuntimeInventory
    {
        // null은 요청하지 않았거나 조회에 실패한 구역입니다. 빈 목록은 성공한 조회입니다.
        public List<DockerContainer>? Containers { get; init; }
        public List<DockerVolume>? Volumes { get; init; }
        public List<DockerNetworkGroup>? Networks { get; init; }
        public List<DockerImage>? Images { get; init; }
        public List<DockerSwarmNode>? SwarmNodes { get; init; }
        public List<SwarmDataResourceSnapshot>? Secrets { get; init; }
        public List<SwarmDataResourceSnapshot>? Configs { get; init; }

        private IDockerService? SourceService { get; init; }
        private bool IsSwarm { get; init; }
        private (string Id, ContainerInspectResponse Value)? _selectedInspection;

        internal IReadOnlyList<DockerNetworkGroup>? GetObservedNetworks(INetworkService service) =>
            !IsSwarm && ReferenceEquals(SourceService, service) ? Networks : null;

        internal ContainerInspectResponse? GetObservedInspection(IContainerService service, string containerId) =>
            ReferenceEquals(SourceService, service) && _selectedInspection is { } result &&
            string.Equals(containerId, result.Id, StringComparison.Ordinal) ? result.Value : null;

        internal List<VolumeUsageInfo>? GetObservedVolumeUsage(IVolumeService service, string volumeName) =>
            !IsSwarm && ReferenceEquals(SourceService, service) && Containers is { } containers
                ? DockerApiService.GetObservedVolumeUsage(containers, volumeName)
                : null;

        public static Task<DockerRuntimeInventory> ReadAsync(
            IDockerService service, bool isSwarm, CancellationToken cancellationToken) =>
            ReadAsync(service, isSwarm,
                isSwarm ? DockerInventorySections.Swarm : DockerInventorySections.Engine, cancellationToken);

        internal static async Task<DockerRuntimeInventory> ReadAsync(
            IDockerService service,
            bool isSwarm,
            DockerInventorySections sections,
            CancellationToken cancellationToken)
        {
            sections &= isSwarm ? DockerInventorySections.Swarm : DockerInventorySections.Engine;

            Task<List<DockerContainer>?> containers = ReadIfRequestedAsync<DockerContainer>(
                DockerInventorySections.Containers, isSwarm ? "services" : "containers",
                isSwarm ? service.GetSwarmServicesAsync : () => service.GetContainersAsync(cancellationToken));
            Task<List<DockerVolume>?> volumes = ReadIfRequestedAsync(
                DockerInventorySections.Volumes, "volumes", () => service.GetVolumesAsync(cancellationToken));
            Task<List<DockerNetworkGroup>?> networks = ReadIfRequestedAsync(
                DockerInventorySections.Networks, "networks", async () =>
                {
                    List<DockerNetworkGroup> result = await service.GetNetworksAsync(cancellationToken);
                    return isSwarm ? result.Where(SwarmResourceFilter.IsOverlayNetwork).ToList() : result;
                });
            Task<List<DockerImage>?> images = ReadIfRequestedAsync(
                DockerInventorySections.Images, "images", service.GetImagesAsync);
            Task<List<DockerSwarmNode>?> nodes = ReadIfRequestedAsync(
                DockerInventorySections.Nodes, "swarm-nodes", service.GetSwarmNodesAsync);
            Task<List<SwarmDataResourceSnapshot>?> secrets = ReadSwarmDataIfRequestedAsync(
                DockerInventorySections.Secrets, SwarmDataResourceKind.Secret);
            Task<List<SwarmDataResourceSnapshot>?> configs = ReadSwarmDataIfRequestedAsync(
                DockerInventorySections.Configs, SwarmDataResourceKind.Config);

            await Task.WhenAll(containers, volumes, networks, images, nodes, secrets, configs);
            cancellationToken.ThrowIfCancellationRequested();
            return new DockerRuntimeInventory
            {
                SourceService = service,
                IsSwarm = isSwarm,
                Containers = await containers,
                Volumes = await volumes,
                Networks = await networks,
                Images = await images,
                SwarmNodes = await nodes,
                Secrets = await secrets,
                Configs = await configs
            };

            Task<List<T>?> ReadIfRequestedAsync<T>(
                DockerInventorySections section, string name, Func<Task<List<T>>> read) =>
                (sections & section) != 0
                    ? ReadSectionAsync(name, read, cancellationToken)
                    : Task.FromResult<List<T>?>(null);

            Task<List<SwarmDataResourceSnapshot>?> ReadSwarmDataIfRequestedAsync(
                DockerInventorySections section, SwarmDataResourceKind kind) =>
                service is ISwarmDataResourceQueryService query
                    ? ReadIfRequestedAsync(section, kind.ToString(),
                        async () => (await query.GetSwarmDataResourcesAsync(kind, cancellationToken)).ToList())
                    : Task.FromResult<List<SwarmDataResourceSnapshot>?>(null);
        }

        internal async Task CompleteContainerAttachmentsAsync(
            IDockerService service, string? selectedContainerId, CancellationToken cancellationToken)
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
                    if (string.Equals(selectedContainerId, container.Id, StringComparison.Ordinal))
                        _selectedInspection = (container.Id, inspect);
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

        internal DockerInventorySections GetFailedSections(DockerInventorySections requested)
        {
            DockerInventorySections failed = DockerInventorySections.None;
            if (Containers == null) failed |= DockerInventorySections.Containers;
            if (Volumes == null) failed |= DockerInventorySections.Volumes;
            if (Networks == null) failed |= DockerInventorySections.Networks;
            if (Images == null) failed |= DockerInventorySections.Images;
            if (SwarmNodes == null) failed |= DockerInventorySections.Nodes;
            if (Secrets == null) failed |= DockerInventorySections.Secrets;
            if (Configs == null) failed |= DockerInventorySections.Configs;
            return failed & requested;
        }

        internal static List<string> GetFailedSectionNames(DockerInventorySections failed, bool isSwarm)
        {
            var names = new List<string>();
            if ((failed & DockerInventorySections.Containers) != 0) names.Add(isSwarm ? "Services" : "Containers");
            if ((failed & DockerInventorySections.Volumes) != 0) names.Add(isSwarm ? "Manager Host Volumes" : "Volumes");
            if ((failed & DockerInventorySections.Networks) != 0) names.Add(isSwarm ? "Overlay Networks" : "Networks");
            if ((failed & DockerInventorySections.Images) != 0) names.Add("Images");
            if ((failed & DockerInventorySections.Nodes) != 0) names.Add("Nodes");
            if ((failed & DockerInventorySections.Secrets) != 0) names.Add("Secrets");
            if ((failed & DockerInventorySections.Configs) != 0) names.Add("Configs");
            return names;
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
