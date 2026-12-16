using DockerDiagram.Contracts;
using DockerDiagram.Models;

namespace DockerDiagram.ApplicationServices
{
    internal sealed record KubernetesRuntimeInventory(
        List<DockerContainer> Pods,
        List<DockerKubernetesNode> Nodes,
        List<DockerContainer> Deployments,
        List<DockerContainer> ReplicaSets,
        List<DockerContainer> Services,
        List<DockerContainer> ConfigMaps,
        List<DockerContainer> Secrets,
        List<DockerContainer> Ingresses,
        List<DockerContainer> Claims)

    {
        internal IReadOnlyList<string> FailedSections { get; init; } = [];
        internal bool AnySectionAvailable => FailedSections.Count < 9;

        internal static async Task<KubernetesRuntimeInventory> ReadIndividuallyAsync(
            IKubernetesService service, CancellationToken cancellationToken,
            Task<List<DockerKubernetesNode>>? existingNodeQuery = null)
        {
            var failures = new List<string>();
            async Task<List<T>> ReadAsync<T>(string section, Func<Task<List<T>>> read)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try { return await read(); }
                catch (Exception) when (!cancellationToken.IsCancellationRequested)
                {
                    failures.Add(section);
                    return [];
                }
            }

            return new KubernetesRuntimeInventory(
                await ReadAsync("Pods", service.GetKubernetesPodsAsync),
                await ReadAsync("Nodes", () => existingNodeQuery ?? service.GetKubernetesNodesAsync()),
                await ReadAsync("Deployments", service.GetKubernetesDeploymentsAsync),
                await ReadAsync("ReplicaSets", service.GetKubernetesReplicaSetsAsync),
                await ReadAsync("Services", service.GetKubernetesServicesAsync),
                await ReadAsync("ConfigMaps", service.GetKubernetesConfigMapsAsync),
                await ReadAsync("Secrets", service.GetKubernetesSecretsAsync),
                await ReadAsync("Ingresses", service.GetKubernetesIngressesAsync),
                await ReadAsync("PVCs", service.GetKubernetesPersistentVolumeClaimsAsync))
            { FailedSections = failures };
        }
    }
}
