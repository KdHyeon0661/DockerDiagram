using System.Net.Http;
using System.Net;
using Docker.DotNet;
using DockerDiagram.Contracts;
using DockerDiagram.Models;
using Newtonsoft.Json.Linq;

namespace DockerDiagram.Infrastructure
{
    public partial class DockerApiService :
        ISwarmServiceMutationService,
        ISwarmPlacementConstraintMutationService
    {
        public async Task<SwarmServiceMutationResult> CreateSwarmServiceAsync(
            SwarmServiceCreateOptions options,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(options);
            options.Validate();
            cancellationToken.ThrowIfCancellationRequested();
            await EnsureSwarmManagerForMutationAsync(cancellationToken);

            JObject serviceSpec = SwarmServiceSpecMapper.BuildForCreate(options);
            string responseBody;
            try
            {
                responseBody = await MakeRawDockerApiRequestAsync(
                    HttpMethod.Post,
                    "services/create",
                    serviceSpec,
                    cancellationToken);
            }
            catch (DockerApiException ex)
            {
                throw TranslateSwarmMutationError("create", ex);
            }

            SwarmServiceCreateApiResponse response = SwarmServiceMutationResponseParser.ParseCreate(responseBody);
            var warnings = response.Warnings.ToList();
            ulong version = await TryReadServiceVersionAfterMutationAsync(
                response.ServiceId,
                warnings,
                cancellationToken);
            return SwarmServiceMutationResult.Create(response.ServiceId, version, warnings);
        }

        public async Task<SwarmServiceMutationResult> UpdateSwarmServiceAsync(
            SwarmServiceUpdateOptions options,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(options);
            options.Validate();
            cancellationToken.ThrowIfCancellationRequested();
            await EnsureSwarmManagerForMutationAsync(cancellationToken);

            string serviceId = options.ServiceId.Trim();
            ulong version = options.Version!.Value;
            JObject currentSpec = await ReadSwarmServiceSpecForUpdateAsync(
                serviceId, version, "inspect", cancellationToken);
            JObject desiredSpec = SwarmServiceSpecMapper.MergeForUpdate(currentSpec, options.Spec);
            return await SubmitSwarmServiceUpdateAsync(
                serviceId, version, desiredSpec, "update", cancellationToken);
        }

        public async Task<SwarmServicePlacementSnapshot> LoadSwarmServicePlacementAsync(
            string serviceId,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(serviceId))
                throw new ArgumentException("Swarm service ID가 비어 있습니다.", nameof(serviceId));
            await EnsureSwarmManagerForMutationAsync(cancellationToken);

            string trimmedId = serviceId.Trim();
            JObject service = await InspectSwarmServiceForMutationAsync(
                trimmedId, "inspect placement", cancellationToken);
            return ReadPlacementSnapshot(service, trimmedId);
        }

        public async Task<SwarmServiceMutationResult> UpdateSwarmServicePlacementAsync(
            SwarmServicePlacementUpdateOptions options,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(options);
            options.Validate();
            await EnsureSwarmManagerForMutationAsync(cancellationToken);

            string serviceId = options.ServiceId.Trim();
            JObject currentSpec = await ReadSwarmServiceSpecForUpdateAsync(
                serviceId, options.Version, "inspect placement", cancellationToken);
            JObject desiredSpec = (JObject)currentSpec.DeepClone();
            JObject taskTemplate = SwarmServiceSpecMapper.GetOrCreateObject(desiredSpec, "TaskTemplate");
            JObject placement = SwarmServiceSpecMapper.GetOrCreateObject(taskTemplate, "Placement");
            placement["Constraints"] = new JArray(options.Constraints.Select(value => value.Trim()));

            return await SubmitSwarmServiceUpdateAsync(
                serviceId, options.Version, desiredSpec, "update placement", cancellationToken,
                readResponseWarnings: false);
        }

        private static SwarmServicePlacementSnapshot ReadPlacementSnapshot(JObject service, string serviceId)
        {
            JArray? constraints = service["Spec"]?["TaskTemplate"]?["Placement"]?["Constraints"] as JArray;
            return new SwarmServicePlacementSnapshot
            {
                ServiceId = service["ID"]?.Value<string>() ?? serviceId,
                ServiceName = service["Spec"]?["Name"]?.Value<string>() ?? serviceId,
                Version = ReadServiceVersion(service, serviceId),
                Constraints = constraints?.Values<string>()
                    .Where(value => !string.IsNullOrWhiteSpace(value))
                    .Select(value => value!.Trim())
                    .ToArray()
                    ?? Array.Empty<string>()
            };
        }

        private async Task<JObject> InspectSwarmServiceForMutationAsync(
            string serviceId,
            string operation,
            CancellationToken cancellationToken)
        {
            try
            {
                return await MakeRawDockerRequestAsync<JObject>(
                    HttpMethod.Get,
                    $"services/{Uri.EscapeDataString(serviceId)}",
                    cancellationToken: cancellationToken);
            }
            catch (DockerApiException ex)
            {
                throw TranslateSwarmMutationError(operation, ex);
            }
        }

        private async Task<JObject> ReadSwarmServiceSpecForUpdateAsync(
            string serviceId,
            ulong expectedVersion,
            string inspectOperation,
            CancellationToken cancellationToken)
        {
            JObject current = await InspectSwarmServiceForMutationAsync(
                serviceId, inspectOperation, cancellationToken);
            ulong actualVersion = ReadServiceVersion(current, serviceId);
            if (actualVersion != expectedVersion)
                throw new SwarmServiceVersionConflictException(serviceId, expectedVersion, actualVersion);

            return current["Spec"] as JObject
                ?? throw new InvalidOperationException("현재 Swarm service spec 정보를 찾을 수 없습니다.");
        }

        private async Task<SwarmServiceMutationResult> SubmitSwarmServiceUpdateAsync(
            string serviceId,
            ulong version,
            JObject desiredSpec,
            string operation,
            CancellationToken cancellationToken,
            bool readResponseWarnings = true)
        {
            string responseBody;
            try
            {
                responseBody = await MakeRawDockerApiRequestAsync(
                    HttpMethod.Post,
                    $"services/{Uri.EscapeDataString(serviceId)}/update?version={version}",
                    desiredSpec,
                    cancellationToken);
            }
            catch (DockerApiException ex)
            {
                throw TranslateSwarmMutationError(operation, ex);
            }

            List<string> warnings = readResponseWarnings
                ? SwarmServiceMutationResponseParser.ParseUpdateWarnings(responseBody).ToList()
                : [];
            ulong updatedVersion = await TryReadServiceVersionAfterMutationAsync(
                serviceId, warnings, cancellationToken);
            return SwarmServiceMutationResult.Create(serviceId, updatedVersion, warnings);
        }

        private async Task EnsureSwarmManagerForMutationAsync(CancellationToken cancellationToken)
        {
            SwarmClusterState state = await GetSwarmStateCoreAsync(cancellationToken);
            if (state.IsManager) return;

            string detail = state.Membership == SwarmMembershipState.Worker
                ? "현재 연결은 Worker입니다. service 변경은 Manager에서만 수행할 수 있습니다."
                : $"현재 Docker Engine은 활성 Swarm Manager가 아닙니다. 상태: {state.Membership}.";
            throw new InvalidOperationException(detail);
        }

        private async Task<ulong> TryReadServiceVersionAfterMutationAsync(
            string serviceId,
            List<string> warnings,
            CancellationToken cancellationToken)
        {
            try
            {
                JObject current = await MakeRawDockerRequestAsync<JObject>(
                    HttpMethod.Get,
                    $"services/{Uri.EscapeDataString(serviceId)}",
                    cancellationToken: cancellationToken);
                return ReadServiceVersion(current, serviceId);
            }
            catch (Exception ex)
            {
                warnings.Add(
                    "Service 변경은 Docker Engine에 접수되었지만 최신 version 확인에 실패했습니다. " +
                    $"리소스를 새로고침해 주세요. ({ex.GetBaseException().Message})");
                return 0;
            }
        }

        private static ulong ReadServiceVersion(JObject service, string serviceId) =>
            service["Version"]?["Index"]?.Value<ulong>()
            ?? throw new InvalidOperationException($"Swarm service '{serviceId}'의 version 정보를 찾을 수 없습니다.");

        private static SwarmServiceMutationException TranslateSwarmMutationError(
            string operation,
            DockerApiException exception)
        {
            int statusCode = (int)exception.StatusCode;
            string engineMessage = ReadDockerErrorMessage(exception.ResponseBody, exception.Message);
            bool versionConflict = DockerErrorClassifier.IsSwarmVersionConflict(exception, engineMessage);

            string summary = versionConflict
                ? "Service가 다른 작업에서 변경되었거나 이름이 충돌합니다. 최신 상태를 새로고침한 뒤 다시 시도해 주세요."
                : exception.StatusCode switch
                {
                    HttpStatusCode.BadRequest => "Docker Engine이 ServiceSpec을 거부했습니다.",
                    HttpStatusCode.NotFound => "대상 Swarm service를 찾을 수 없습니다.",
                    HttpStatusCode.ServiceUnavailable => "현재 Docker Engine에서 Swarm Manager API를 사용할 수 없습니다.",
                    _ => "Docker Engine의 Swarm service 작업이 실패했습니다."
                };

            string message = string.IsNullOrWhiteSpace(engineMessage)
                ? summary
                : $"{summary}\nDocker: {engineMessage}";
            return new SwarmServiceMutationException(operation, statusCode, message, exception);
        }

        private static string ReadDockerErrorMessage(string? responseBody, string fallback)
        {
            if (!string.IsNullOrWhiteSpace(responseBody))
            {
                try
                {
                    string? message = JObject.Parse(responseBody)["message"]?.Value<string>();
                    if (!string.IsNullOrWhiteSpace(message)) return message.Trim();
                }
                catch
                {
                    return responseBody.Trim();
                }
            }

            return fallback?.Trim() ?? string.Empty;
        }
    }
}
