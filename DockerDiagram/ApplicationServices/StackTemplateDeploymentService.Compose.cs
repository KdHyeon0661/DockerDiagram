using System.IO;
using DockerDiagram.Common;
using DockerDiagram.Contracts;
using DockerDiagram.Infrastructure;
using DockerDiagram.Models;
using DockerDiagram.ViewModels;
using YamlDotNet.Serialization;

namespace DockerDiagram.ApplicationServices
{
    public sealed partial class StackTemplateDeploymentService
    {
        private async Task DeployComposeProjectAsync(
            StackTemplateDefinition template,
            SheetViewModel sheet,
            StackTemplateApplication application,
            IReadOnlyDictionary<string, string> values,
            ISet<string> sensitiveVariableKeys,
            IReadOnlyList<StackTemplateContainerDefinition> containers,
            IReadOnlyDictionary<string, GroupViewModel> groupsByKey,
            IReadOnlyDictionary<string, NodeViewModel> volumesByKey,
            Dictionary<string, NodeViewModel> containersByKey,
            CancellationToken cancellationToken)
        {
            string projectDirectory = Path.Combine(_composeProjectsDirectory, application.OperationId);
            string composeFile = Path.Combine(projectDirectory, "compose.yaml");
            var bindings = new List<(StackTemplateResourceCreationIntent Intent, ConnectableItemViewModel Item)>();
            var environment = new Dictionary<string, string>(StringComparer.Ordinal);
            var sensitiveValues = sensitiveVariableKeys.Select(key => values.GetValueOrDefault(key))
                .OfType<string>().Where(value => value.Length != 0).ToArray();

            string ComposeValue(string value, bool isSensitive = false)
            {
                if (isSensitive || sensitiveValues.Any(secret => value.Contains(secret, StringComparison.Ordinal)))
                {
                    string variable = $"DOCKERDIAGRAM_TEMPLATE_VALUE_{environment.Count + 1}";
                    environment.Add(variable, value);
                    return "$" + "{" + variable + "?Supply the template credential}";
                }

                return value.Replace("$", "$$", StringComparison.Ordinal);
            }

            Dictionary<string, string> AddBinding(
                StackTemplateDeploymentResourceKind kind,
                string key,
                string name,
                ConnectableItemViewModel item)
            {
                bindings.Add((BeginCreationIntent(application, kind, key, name), item));
                return CreateTemplateLabels(template, application.ProjectName, key, GetCreationResourceType(kind),
                        application.OperationId, sheet.SheetId, item.SyncBindingId)
                    .ToDictionary(pair => pair.Key, pair => ComposeValue(pair.Value), StringComparer.Ordinal);
            }

            var networkKeys = groupsByKey.Keys.ToDictionary(key => key, StringComparer.OrdinalIgnoreCase);
            var volumeKeys = volumesByKey.Keys.ToDictionary(key => key, StringComparer.OrdinalIgnoreCase);
            var serviceKeys = containers.ToDictionary(container => container.Key, container => container.Key,
                StringComparer.OrdinalIgnoreCase);
            var services = new Dictionary<string, object>(StringComparer.Ordinal);
            var networks = new Dictionary<string, object>(StringComparer.Ordinal);
            var volumes = new Dictionary<string, object>(StringComparer.Ordinal);

            foreach ((string key, GroupViewModel group) in groupsByKey)
            {
                networks.Add(key, new Dictionary<string, object>
                {
                    ["name"] = ComposeValue(group.DockerNetworkName),
                    ["driver"] = ComposeValue(group.Driver),
                    ["labels"] = AddBinding(StackTemplateDeploymentResourceKind.Network, key, group.DockerNetworkName, group)
                });
            }

            foreach ((string key, NodeViewModel volume) in volumesByKey)
            {
                volumes.Add(key, new Dictionary<string, object>
                {
                    ["name"] = ComposeValue(volume.EffectiveVolumeName),
                    ["driver"] = ComposeValue(volume.Driver),
                    ["labels"] = AddBinding(StackTemplateDeploymentResourceKind.Volume, key, volume.EffectiveVolumeName, volume)
                });
            }

            foreach (StackTemplateContainerDefinition container in containers)
            {
                NodeViewModel node = containersByKey[container.Key];
                string name = Resolve(container.Name, values);
                var service = new Dictionary<string, object>
                {
                    ["image"] = ComposeValue(Resolve(container.Image, values)),
                    ["container_name"] = ComposeValue(name),
                    ["labels"] = AddBinding(StackTemplateDeploymentResourceKind.Container, container.Key, name, node)
                };

                if (!string.IsNullOrWhiteSpace(container.RestartPolicy))
                    service["restart"] = ComposeValue(container.RestartPolicy);

                if (node.PortBindings.Count > 0)
                    service["ports"] = node.PortBindings.Select(port => ComposeValue(port)).ToArray();

                if (container.Environment.Count > 0)
                {
                    service["environment"] = container.Environment.ToDictionary(
                        entry => entry.Key,
                        entry => ComposeValue(Resolve(entry.Value, values),
                            LooksSensitiveEnvironmentName(entry.Key) ||
                            ContainsSensitivePlaceholder(entry.Value, sensitiveVariableKeys)));
                }

                string command = Resolve(container.Command, values);
                if (!string.IsNullOrWhiteSpace(command))
                    service["command"] = DockerApiService.ParseCommandArguments(command)
                        .Select(argument => ComposeValue(argument)).ToArray();

                string[] attachedNetworks = container.Networks.Where(networkKeys.ContainsKey)
                    .Select(key => networkKeys[key]).Distinct(StringComparer.Ordinal).ToArray();
                if (attachedNetworks.Length > 0)
                    service["networks"] = attachedNetworks;
                else
                    service["network_mode"] = "bridge";

                var mounts = container.VolumeMounts.Where(mount => volumeKeys.ContainsKey(mount.Volume))
                    .Select(mount => new Dictionary<string, object>
                    {
                        ["type"] = "volume",
                        ["source"] = volumeKeys[mount.Volume],
                        ["target"] = ComposeValue(Resolve(mount.Target, values)),
                        ["read_only"] = mount.ReadOnly
                    }).ToList();
                if (mounts.Count > 0)
                    service["volumes"] = mounts;

                string[] dependencies = template.Dependencies
                    .Where(dependency => string.Equals(dependency.Source, container.Key, StringComparison.OrdinalIgnoreCase) &&
                                         serviceKeys.ContainsKey(dependency.Target))
                    .Select(dependency => serviceKeys[dependency.Target]).Distinct(StringComparer.Ordinal).ToArray();
                if (dependencies.Length > 0)
                    service["depends_on"] = dependencies;

                services.Add(container.Key, service);
            }

            var model = new Dictionary<string, object>
            {
                ["name"] = application.ProjectName,
                ["services"] = services
            };
            if (networks.Count > 0) model["networks"] = networks;
            if (volumes.Count > 0) model["volumes"] = volumes;

            string yaml = new SerializerBuilder().WithQuotingNecessaryStrings()
                .Build().Serialize(model);
            cancellationToken.ThrowIfCancellationRequested();
            Directory.CreateDirectory(projectDirectory);
            await File.WriteAllTextAsync(composeFile, yaml, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                ComposeCommandResult result = await _composeService.UpTemplateAsync(
                    composeFile, application.ProjectName, sheet.Profile, environment, cancellationToken);
                if (!result.Success)
                {
                    string detail = environment.Count == 0 ? result.CombinedOutput.Trim() : string.Empty;
                    throw new InvalidOperationException($"docker compose up 실패 (종료 코드 {result.ExitCode})." +
                        (detail.Length == 0 ? string.Empty : Environment.NewLine + detail));
                }

                List<DockerContainer> actualContainers = await _dockerService.GetContainersAsync(cancellationToken);
                List<DockerVolume> actualVolumes = await _dockerService.GetVolumesAsync(cancellationToken);
                List<DockerNetworkGroup> actualNetworks = await _dockerService.GetNetworksAsync(cancellationToken);
                var matches = new List<(ConnectableItemViewModel Item, DockerResource Resource)>();

                foreach (var (intent, item) in bindings)
                {
                    IEnumerable<DockerResource> resources = intent.ResourceKind switch
                    {
                        StackTemplateDeploymentResourceKind.Container => actualContainers,
                        StackTemplateDeploymentResourceKind.Volume => actualVolumes,
                        StackTemplateDeploymentResourceKind.Network => actualNetworks,
                        _ => []
                    };
                    DockerResource? resource = resources.SingleOrDefault(candidate =>
                        !string.IsNullOrWhiteSpace(candidate.Id) &&
                        string.Equals(candidate.Name.TrimStart('/'), intent.ResourceName, StringComparison.OrdinalIgnoreCase) &&
                        candidate.Labels.TryGetValue("com.docker.compose.project", out string? projectName) &&
                        string.Equals(projectName, application.ProjectName, StringComparison.Ordinal) &&
                        HasCreationOwnership(candidate.Labels, application.OperationId, intent) &&
                        candidate.Labels.TryGetValue("com.dockerdiagram.binding", out string? bindingId) &&
                        string.Equals(bindingId, item.SyncBindingId, StringComparison.Ordinal));
                    if (resource == null)
                        throw new InvalidOperationException(
                            $"Compose 프로젝트에서 '{intent.ResourceName}' 리소스의 배포 소유권을 확인하지 못했습니다.");

                    string runtimeId = resource is DockerVolume ? resource.Name : resource.Id;
                    ConfirmCreationIntent(intent, runtimeId);
                    AddRecoveredResource(application, intent);
                    matches.Add((item, resource));
                }

                DockerContainer projectContainer = matches.Select(match => match.Resource).OfType<DockerContainer>()
                    .FirstOrDefault(container => !string.IsNullOrWhiteSpace(container.ComposeWorkingDirectory))
                    ?? matches.Select(match => match.Resource).OfType<DockerContainer>().First();
                string projectIdentity = DockerComposeProject.CreateIdentityKey(
                    "Compose", application.ProjectName, projectContainer.ComposeWorkingDirectory,
                    projectContainer.ComposeConfigFiles);

                using IDisposable trackingSuppression = sheet.SuppressSynchronizationTracking();
                foreach ((ConnectableItemViewModel item, DockerResource resource) in matches)
                {
                    item.RuntimeResourceId = resource is DockerVolume ? resource.Name : resource.Id;
                    item.OwnershipLabel = item.SyncBindingId;
                    item.ResourceOwnership = DiagramResourceOwnership.Managed;
                    item.HasEverApplied = true;
                    item.LastSyncVerifiedAtUtc = DateTime.UtcNow;
                    item.BindingState = RuntimeBindingState.Bound;
                    item.ResourceSyncState = DiagramResourceSyncState.Synchronized;

                    switch (item)
                    {
                        case GroupViewModel group:
                            group.Id = resource.Id;
                            group.Labels = new Dictionary<string, string>(resource.Labels, StringComparer.OrdinalIgnoreCase);
                            group.ComposeProjectIdentity = projectIdentity;
                            group.IsDockerConnected = true;
                            break;
                        case NodeViewModel node:
                            node.ComposeProjectIdentity = projectIdentity;
                            node.Name = resource.Name.TrimStart('/');
                            if (resource is DockerContainer container)
                            {
                                node.ContainerId = container.Id;
                                node.ComposeContainerNumber = container.ComposeContainerNumber;
                                node.ImageDigest = container.ImageDigest;
                                node.PortInfo = container.Ports;
                                node.SetCreationProgress(NodeOperationPhase.Completed, "Compose 배포 완료", 100);
                                node.ApplyObservedContainerState(connected: true, dockerState: container.State);
                            }
                            else
                            {
                                node.SetDockerConnection(true);
                                node.DetailStatus = "Compose 배포 완료";
                            }
                            break;
                    }
                }
                sheet.RecordDeployedRuntimeResources(matches.Select(match => match.Item));
                application.ComposeDeployment = new StackTemplateComposeDeployment(
                    composeFile, yaml, application.ProjectName,
                    ResidualCleanupConnectionIdentity.Create(sheet.Profile), environment);
            }
            catch (Exception ex)
            {
                foreach (var (intent, _) in bindings.Where(binding =>
                             binding.Intent.State == StackTemplateResourceCreationState.Pending))
                    MarkCreationIntentUncertain(intent, ex);
                throw;
            }
        }

        private async Task<bool> TryRemoveComposeProjectAsync(StackTemplateApplication application, SheetViewModel sheet)
        {
            StackTemplateComposeDeployment? deployment = application.ComposeDeployment;
            if (deployment == null ||
                deployment.ProjectName != application.ProjectName ||
                deployment.ConnectionIdentity != ResidualCleanupConnectionIdentity.Create(sheet.Profile) ||
                !ReferenceEquals(sheet.DockerService, _dockerService))
                return false;

            try
            {
                using var timeout = new CancellationTokenSource(ContainerCreationTiming.ComposeCommandTimeout);
                CancellationToken token = timeout.Token;
                string fileContents = await File.ReadAllTextAsync(deployment.FilePath, token);
                if (fileContents != deployment.FileContents)
                    return false;

                var containers = await _dockerService.GetContainersAsync(token);
                var networks = await _dockerService.GetNetworksAsync(token);
                if (!AllProjectResourcesOwned(containers, StackTemplateDeploymentResourceKind.Container, application) ||
                    !AllProjectResourcesOwned(networks, StackTemplateDeploymentResourceKind.Network, application))
                    return false;

                ComposeCommandResult result = await _composeService.DownTemplateAsync(
                    deployment.FilePath, deployment.ProjectName, sheet.Profile, deployment.Environment, token);
                if (!result.Success)
                    AppLog.Warning($"Compose 프로젝트 정리 실패: '{application.ProjectName}' (종료 코드 {result.ExitCode}).");
                return result.Success;
            }
            catch (Exception ex)
            {
                AppLog.Warning("Compose 프로젝트 단위 정리를 완료하지 못했습니다.", ex);
                return false;
            }
        }

        private static bool AllProjectResourcesOwned(
            IEnumerable<DockerResource> resources,
            StackTemplateDeploymentResourceKind kind,
            StackTemplateApplication application)
        {
            var intents = application.CreationIntents.Where(intent => intent.ResourceKind == kind &&
                intent.State == StackTemplateResourceCreationState.Confirmed).ToList();
            var resourceNames = intents.Select(intent => intent.ResourceName)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            foreach (DockerResource resource in resources)
            {
                string name = resource.Name.TrimStart('/');
                bool projectMatches = resource.Labels.TryGetValue("com.docker.compose.project", out string? project) &&
                    string.Equals(project, application.ProjectName, StringComparison.Ordinal);
                if (!projectMatches && !resourceNames.Contains(name))
                    continue;

                if (!projectMatches || !intents.Any(intent =>
                        string.Equals(intent.ResourceId, resource.Id, StringComparison.Ordinal) &&
                        string.Equals(intent.ResourceName, name, StringComparison.Ordinal) &&
                        HasCreationOwnership(resource.Labels, application.OperationId, intent)))
                    return false;
            }

            return true;
        }
    }
}
