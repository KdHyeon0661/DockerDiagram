using DockerDiagram.Models;

namespace DockerDiagram.Contracts
{
    public interface ISwarmDataResourceQueryService
    {
        Task<IReadOnlyList<SwarmDataResourceSnapshot>> GetSwarmDataResourcesAsync(
            SwarmDataResourceKind kind,
            CancellationToken cancellationToken = default);
    }

    public interface ISwarmDataResourceMutationService
    {
        Task<SwarmDataResourceMutationResult> CreateSwarmDataResourceAsync(
            SwarmDataResourceCreateOptions options,
            CancellationToken cancellationToken = default);

        Task RemoveSwarmDataResourceAsync(
            SwarmDataResourceKind kind,
            string resourceId,
            CancellationToken cancellationToken = default);

        Task<SwarmServiceMutationResult> UpdateSwarmServiceTopologyAsync(
            SwarmServiceTopologyUpdateOptions options,
            CancellationToken cancellationToken = default);
    }
}
