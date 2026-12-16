using System.IO;
using DockerDiagram.ApplicationServices;
using DockerDiagram.Models;
using Newtonsoft.Json.Linq;

namespace DockerDiagram.Infrastructure
{
    public partial class DockerApiService
    {
        private sealed record KubernetesResourceQuery(
            string Resource, string Kind, Func<JObject, string> Summary, Func<JObject, string> State);

        private static readonly KubernetesResourceQuery DeploymentQuery =
            new("deployments", "Deployment", BuildKubernetesDeploymentSummary, ResolveKubernetesDeploymentState);
        private static readonly KubernetesResourceQuery ReplicaSetQuery =
            new("replicasets", "ReplicaSet", BuildKubernetesReplicaSetSummary, ResolveKubernetesReplicaSetState);
        private static readonly KubernetesResourceQuery ServiceQuery =
            new("services", "Service", BuildKubernetesServiceSummary, item => item["spec"]?["type"]?.ToString() ?? "Service");
        private static readonly KubernetesResourceQuery ConfigMapQuery =
            new("configmaps", "ConfigMap", item => BuildKubernetesKeyCountSummary(item, "data"), _ => "ConfigMap");
        private static readonly KubernetesResourceQuery SecretQuery =
            new("secrets", "Secret", BuildKubernetesSecretSummary, _ => "Secret");
        private static readonly KubernetesResourceQuery IngressQuery =
            new("ingresses", "Ingress", BuildKubernetesIngressSummary, _ => "Ingress");
        private static readonly KubernetesResourceQuery ClaimQuery =
            new("persistentvolumeclaims", "PVC", BuildKubernetesPvcSummary, item => item["status"]?["phase"]?.ToString() ?? "PVC");

        private static readonly string NamespacedResources = string.Join(",", new[]
        {
            "pods", DeploymentQuery.Resource, ReplicaSetQuery.Resource, ServiceQuery.Resource,
            ConfigMapQuery.Resource, SecretQuery.Resource, IngressQuery.Resource, ClaimQuery.Resource
        });

        internal async Task<KubernetesRuntimeInventory> GetKubernetesInventoryAsync(CancellationToken cancellationToken)
        {
            await VerifyKubernetesTargetAsync(cancellationToken);
            Task<List<DockerKubernetesNode>> nodesTask = ReadKubernetesNodesAsync(cancellationToken);

            JArray items;
            try
            {
                string json = await ReadKubernetesNamespacedListAsync(NamespacedResources, cancellationToken);
                items = JObject.Parse(json)["items"] as JArray
                    ?? throw new InvalidDataException("kubectl 통합 조회 결과에 리소스 목록이 없습니다.");
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
                return await KubernetesRuntimeInventory.ReadIndividuallyAsync(this, cancellationToken, nodesTask);
            }

            List<DockerKubernetesNode> nodes;
            string[] failures = [];
            try { nodes = await nodesTask; }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
                nodes = [];
                failures = ["Nodes"];
            }

            var byKind = items.Cast<JObject>().ToLookup(item =>
                item["kind"]?.ToString() ?? throw new InvalidDataException("kubectl 통합 조회 결과에 리소스 종류가 없습니다."),
                StringComparer.Ordinal);

            return new KubernetesRuntimeInventory(
                MapKubernetesPods(byKind["Pod"]),
                nodes,
                MapResources(DeploymentQuery),
                MapResources(ReplicaSetQuery),
                MapResources(ServiceQuery),
                MapResources(ConfigMapQuery),
                MapResources(SecretQuery),
                MapResources(IngressQuery, "Ingress"),
                MapResources(ClaimQuery, "PersistentVolumeClaim"))
            { FailedSections = failures };

            List<DockerContainer> MapResources(KubernetesResourceQuery query, string? apiKind = null) =>
                MapKubernetesResources(byKind[apiKind ?? query.Kind], query);
        }
        private async Task<string> ReadKubernetesNamespacedListAsync(string resources, CancellationToken token)
        {
            try
            {
                return await RunKubectlAsync(token, "get", resources, "--all-namespaces", "-o", "json");
            }
            catch (InvalidOperationException ex) when (!token.IsCancellationRequested &&
                ex.Message.Contains("forbidden", StringComparison.OrdinalIgnoreCase))
            {
                string ns = GetKubernetesTarget().Namespace;
                return await RunKubectlAsync(token, "get", resources, "-n", ns, "-o", "json");
            }
        }
    }
}
