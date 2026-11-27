using System.Net.Http;
using System.Text;
using Docker.DotNet;
using DockerDiagram.Contracts;
using DockerDiagram.Models;
using Newtonsoft.Json.Linq;

namespace DockerDiagram.Infrastructure
{
    public partial class DockerApiService :
        ISwarmDataResourceQueryService,
        ISwarmDataResourceMutationService
    {
        public async Task<IReadOnlyList<SwarmDataResourceSnapshot>> GetSwarmDataResourcesAsync(
            SwarmDataResourceKind kind,
            CancellationToken cancellationToken = default)
        {
            JArray resources = await MakeRawDockerRequestAsync<JArray>(
                HttpMethod.Get,
                ResourceCollection(kind),
                cancellationToken: cancellationToken);

            return resources
                .OfType<JObject>()
                .Select(resource =>
                {
                    string id = resource["ID"]?.Value<string>()?.Trim() ?? string.Empty;
                    string name = resource["Spec"]?["Name"]?.Value<string>()?.Trim() ?? id;
                    ulong version = resource["Version"]?["Index"]?.Value<ulong>() ?? 0;
                    DateTimeOffset? updatedAt = DateTimeOffset.TryParse(
                        resource["UpdatedAt"]?.Value<string>(),
                        out DateTimeOffset parsed)
                        ? parsed
                        : null;
                    var labels = resource["Spec"]?["Labels"] is JObject labelsObject
                        ? labelsObject.Properties().ToDictionary(
                            property => property.Name,
                            property => property.Value.Value<string>() ?? string.Empty,
                            StringComparer.OrdinalIgnoreCase)
                        : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

                    return new SwarmDataResourceSnapshot(id, name, kind, version, updatedAt, labels);
                })
                .Where(resource => !string.IsNullOrWhiteSpace(resource.Id))
                .OrderBy(resource => resource.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        public async Task<SwarmDataResourceMutationResult> CreateSwarmDataResourceAsync(
            SwarmDataResourceCreateOptions options,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(options);
            options.Validate();
            await EnsureSwarmManagerForMutationAsync(cancellationToken);

            string collection = ResourceCollection(options.Kind);
            var body = new JObject
            {
                ["Name"] = options.Name.Trim(),
                ["Labels"] = JObject.FromObject(options.Labels),
                ["Data"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(options.Data))
            };

            string response;
            try
            {
                response = await MakeRawDockerApiRequestAsync(
                    HttpMethod.Post,
                    $"{collection}/create",
                    body,
                    cancellationToken);
            }
            catch (DockerApiException ex)
            {
                throw TranslateSwarmMutationError($"create {options.Kind.ToString().ToLowerInvariant()}", ex);
            }

            string id = JObject.Parse(response)["ID"]?.Value<string>()?.Trim() ?? string.Empty;
            if (id.Length == 0)
                throw new InvalidOperationException($"Docker Engine의 {options.Kind} 생성 응답에 ID가 없습니다.");
            return new SwarmDataResourceMutationResult(id, options.Kind, options.Name.Trim());
        }

        public async Task RemoveSwarmDataResourceAsync(
            SwarmDataResourceKind kind,
            string resourceId,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(resourceId))
                throw new ArgumentException("Swarm resource ID가 비어 있습니다.", nameof(resourceId));
            await EnsureSwarmManagerForMutationAsync(cancellationToken);

            try
            {
                await MakeRawDockerApiRequestAsync(
                    HttpMethod.Delete,
                    $"{ResourceCollection(kind)}/{Uri.EscapeDataString(resourceId.Trim())}",
                    cancellationToken: cancellationToken);
            }
            catch (DockerApiException ex)
            {
                throw TranslateSwarmMutationError($"remove {kind.ToString().ToLowerInvariant()}", ex);
            }
        }

        public async Task<SwarmServiceMutationResult> UpdateSwarmServiceTopologyAsync(
            SwarmServiceTopologyUpdateOptions options,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(options);
            options.Validate();
            await EnsureSwarmManagerForMutationAsync(cancellationToken);

            string serviceId = options.Service.ServiceId.Trim();
            ulong version = options.Service.Version!.Value;
            JObject currentSpec = await ReadSwarmServiceSpecForUpdateAsync(
                serviceId, version, "inspect", cancellationToken);
            JObject desired = SwarmServiceSpecMapper.MergeForUpdate(currentSpec, options.Service.Spec);
            JObject task = SwarmServiceSpecMapper.GetOrCreateObject(desired, "TaskTemplate");
            JObject container = SwarmServiceSpecMapper.GetOrCreateObject(task, "ContainerSpec");
            if (options.ApplySecrets)
                container["Secrets"] = SwarmServiceSpecMapper.BuildReferences(options.Secrets, "Secret");
            if (options.ApplyConfigs)
                container["Configs"] = SwarmServiceSpecMapper.BuildReferences(options.Configs, "Config");

            return await SubmitSwarmServiceUpdateAsync(
                serviceId, version, desired, "update topology", cancellationToken);
        }

        private static string ResourceCollection(SwarmDataResourceKind kind) => kind switch
        {
            SwarmDataResourceKind.Secret => "secrets",
            SwarmDataResourceKind.Config => "configs",
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null)
        };
    }
}
