using DockerDiagram.Common;
using DockerDiagram.Contracts;
using DockerDiagram.Models;
using DockerDiagram.ViewModels;

namespace DockerDiagram.ApplicationServices;

internal static class SheetDuplicationService
{
    internal static async Task<SheetViewModel> CreateDraftAsync(
        SheetViewModel source, ConnectionWorkspaceViewModel workspace, IDialogService dialogService)
    {
        SheetData draft = FileService.CaptureSheetData(source, workspace.Profile, portable: true);
        FileService.ResetSheetRuntimeState(draft);
        draft.SheetId = NewId();
        draft.SyncParticipation = SheetSyncParticipation.Included;

        var titles = workspace.Sheets.Select(sheet => sheet.Title).ToHashSet(StringComparer.OrdinalIgnoreCase);
        string baseTitle = $"{source.Title} 복사본";
        draft.Title = baseTitle;
        for (int number = 2; titles.Contains(draft.Title); number++)
            draft.Title = $"{baseTitle} {number}";

        if (SwarmStackSheetRegistry.IsStackSheet(source))
            PrepareSwarmStackDraft(draft, workspace, titles);

        var elements = new Dictionary<string, string>(StringComparer.Ordinal);
        var layoutInstances = new Dictionary<string, string>(StringComparer.Ordinal);
        var networkKeys = new Dictionary<string, string>(StringComparer.Ordinal);
        var primaryNetworkKeys = new HashSet<string>(StringComparer.Ordinal);
        var networkMembership = new HashSet<(string NodeId, string NetworkBindingId)>();
        var sourceGroups = source.Groups.ToDictionary(group => group.Id, StringComparer.Ordinal);

        foreach (NodeData node in draft.Nodes)
        {
            string previousId = node.Id;
            node.Id = NewId();
            elements.Add(previousId, node.Id);
            node.SyncBindingId = NewId();
            node.ComposeProjectIdentity = string.Empty;
            node.ComposeLayoutInstanceId = CopyLayoutIdentity(node.ComposeLayoutInstanceId, layoutInstances);
            node.ComposePlacementWarning = string.Empty;
            node.SwarmRunningReplicas = 0;
            node.KubernetesNodeName = string.Empty;
            node.KubernetesReady = string.Empty;
            node.KubernetesRestarts = 0;
            node.KubernetesReadyReplicas = 0;
            node.KubernetesPodIp = string.Empty;
            node.KubernetesPodDescribeText = string.Empty;
            node.KubernetesPodYamlText = string.Empty;
            node.KubernetesPodJsonText = string.IsNullOrWhiteSpace(node.KubernetesDesignYaml)
                ? string.Empty
                : KubernetesDesignManifest.Parse(node.KubernetesDesignYaml, node.KubernetesNamespace).Json
                    .ToString(Newtonsoft.Json.Formatting.None);
            RemoveManagementLabels(node.VolumeLabels);
        }

        foreach (GroupData group in draft.Groups)
        {
            string previousId = group.Id;
            string previousBindingId = group.SyncBindingId;
            group.Id = NewId();
            elements.Add(previousId, group.Id);
            group.SyncBindingId = NewId();
            group.ComposeProjectIdentity = string.Empty;
            group.ComposeLayoutInstanceId = CopyLayoutIdentity(group.ComposeLayoutInstanceId, layoutInstances);
            group.ContainedNodeIds = group.ContainedNodeIds.Select(id => elements[id]).ToList();
            RemoveManagementLabels(group.Labels);

            if (group.Type != GroupType.Network)
                continue;

            GroupViewModel original = sourceGroups[previousId];
            primaryNetworkKeys.Add(original.NetworkOptionsKey);
            networkKeys[original.NetworkOptionsKey] = group.SyncBindingId;
            foreach (string alias in new[] { previousId, previousBindingId, original.DockerNetworkId, original.DockerNetworkName, original.Title })
            {
                if (!string.IsNullOrWhiteSpace(alias))
                    networkKeys.TryAdd(alias, group.SyncBindingId);
            }
            foreach (string memberId in group.ContainedNodeIds)
                networkMembership.Add((memberId, group.SyncBindingId));
        }

        foreach (NodeData node in draft.Nodes)
        {
            node.NetworkStaticIps = RemapNetworkKeys(node.NetworkStaticIps, networkKeys, primaryNetworkKeys);
            node.NetworkOptions = RemapNetworkKeys(node.NetworkOptions, networkKeys, primaryNetworkKeys);
            if (!DockerNetworkSafety.IsBuiltInContainerNetwork(node.ContainerNetworkMode) &&
                networkKeys.TryGetValue(node.ContainerNetworkMode, out string? bindingId) &&
                networkMembership.Contains((node.Id, bindingId)))
                node.ContainerNetworkMode = bindingId;
        }

        foreach (ConnectionData connection in draft.Connections)
        {
            connection.Id = NewId();
            connection.SourceNodeId = elements[connection.SourceNodeId];
            connection.TargetNodeId = elements[connection.TargetNodeId];
        }

        var duplicate = new SheetViewModel(draft.Title, workspace.Profile, workspace.DockerService, dialogService, draft.RuntimeKind);
        try
        {
            await FileService.RestoreSheetDataAsync(duplicate, draft, dialogService, value => value ?? string.Empty,
                restoreLegacyRelationships: false);
            if (duplicate.SupportsDockerSynchronization)
                duplicate.PrepareCurrentDesignForSynchronization();
            return duplicate;
        }
        catch
        {
            duplicate.Dispose();
            throw;
        }
    }

    private static void PrepareSwarmStackDraft(
        SheetData draft, ConnectionWorkspaceViewModel workspace, IEnumerable<string> titles)
    {
        SwarmStackDocumentData document = SwarmStackDocument.Parse(draft.ComposeRawYaml);
        var reservedNames = workspace.Sheets.Where(SwarmStackSheetRegistry.IsStackSheet)
            .Select(sheet => SwarmStackSheetRegistry.GetOrCreate(sheet))
            .SelectMany(state => new[] { state.StackName, state.RuntimeStackName });
        string baseName = string.IsNullOrWhiteSpace(document.Metadata.StackName)
            ? SwarmStackNamePolicy.Suggest(draft.Title, workspace.Sheets.Count + 1)
            : $"{document.Metadata.StackName}-copy";
        string stackName = SwarmStackIdentityPolicy.SuggestUnique(baseName, reservedNames.Concat(titles));
        draft.Title = stackName;
        draft.ComposeRawYaml = SwarmStackDocument.Serialize(document.Yaml, new SwarmStackDocumentMetadata
        {
            StackName = stackName,
            SourcePath = document.Metadata.SourcePath,
            Prune = document.Metadata.Prune,
            WithRegistryAuth = document.Metadata.WithRegistryAuth
        });
    }

    private static Dictionary<string, T> RemapNetworkKeys<T>(
        Dictionary<string, T> values, Dictionary<string, string> networkKeys, HashSet<string> primaryNetworkKeys)
    {
        var result = new Dictionary<string, T>(StringComparer.Ordinal);
        // If both the saved binding key and a legacy runtime/network name exist, prefer the binding key.
        foreach (var (key, value) in values.OrderByDescending(pair => primaryNetworkKeys.Contains(pair.Key)))
            result.TryAdd(networkKeys.GetValueOrDefault(key, key), value);
        return result;
    }

    private static string CopyLayoutIdentity(string value, Dictionary<string, string> identities)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        if (!identities.TryGetValue(value, out string? copy))
            identities[value] = copy = NewId();
        return copy;
    }

    private static void RemoveManagementLabels(Dictionary<string, string> labels)
    {
        foreach (string key in labels.Keys.Where(key =>
                     string.Equals(key, "com.dockerdiagram.sheet", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(key, "com.dockerdiagram.binding", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(key, ResidualCleanupOwnership.OperationLabelKey, StringComparison.OrdinalIgnoreCase)).ToArray())
            labels.Remove(key);
    }

    private static string NewId() => Guid.NewGuid().ToString("N");
}
