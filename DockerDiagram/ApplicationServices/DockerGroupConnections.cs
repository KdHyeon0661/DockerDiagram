using DockerDiagram.Models;
using DockerDiagram.ViewModels;

namespace DockerDiagram.ApplicationServices;

internal static class DockerGroupConnections
{
    internal static RelationType Classify(IConnectableItem source, IConnectableItem target) =>
        (source, target) switch
        {
            (NodeViewModel { Type: NodeType.Container }, NodeViewModel { Type: NodeType.Container }) =>
                RelationType.Dependency,
            (NodeViewModel { Type: NodeType.Container }, GroupViewModel) =>
                RelationType.ContainerToGroup,
            (GroupViewModel, NodeViewModel { Type: NodeType.Volume }) =>
                RelationType.GroupVolumeMount,
            (NodeViewModel { Type: NodeType.Container }, NodeViewModel { Type: NodeType.Volume or NodeType.HostPath }) or
            (NodeViewModel { Type: NodeType.Volume or NodeType.HostPath }, NodeViewModel { Type: NodeType.Container }) =>
                RelationType.VolumeMount,
            (NodeViewModel { Type: NodeType.Internet }, _) or (_, NodeViewModel { Type: NodeType.Internet }) =>
                RelationType.NetworkAttach,
            _ => RelationType.DiagramFlow
        };

    internal static IEnumerable<NodeViewModel> DependencyTargets(
        SheetViewModel sheet, NodeViewModel container)
    {
        var seen = new HashSet<NodeViewModel> { container };
        foreach (ConnectorViewModel connector in sheet.ConnectorsFor(container))
        {
            if (!ReferenceEquals(connector.Source, container))
                continue;

            if (connector.RelationType == RelationType.Dependency &&
                connector.Target is NodeViewModel { Type: NodeType.Container } target && seen.Add(target))
            {
                yield return target;
            }
            else if (sheet.RuntimeKind == RuntimeKind.DockerEngine &&
                     connector.RelationType == RelationType.ContainerToGroup &&
                     connector.Target is GroupViewModel group && sheet.Groups.Contains(group))
            {
                foreach (NodeViewModel member in group.ContainedNodes)
                    if (member.Type == NodeType.Container && sheet.Nodes.Contains(member) && seen.Add(member))
                        yield return member;
            }
        }
    }

    internal static IEnumerable<ContainerMountSpec> GroupMounts(
        SheetViewModel sheet, NodeViewModel container, bool useComposeVolumeNames = false)
    {
        if (sheet.RuntimeKind != RuntimeKind.DockerEngine || container.Type != NodeType.Container)
            yield break;

        foreach (ConnectorViewModel connector in sheet.ConnectorsFor(container))
        {
            if (connector.RelationType == RelationType.ContainerToGroup &&
                ReferenceEquals(connector.Source, container) && connector.Target is GroupViewModel targetGroup &&
                sheet.Groups.Contains(targetGroup))
            {
                foreach (NodeViewModel volume in targetGroup.ContainedNodes.Where(node =>
                             node.Type == NodeType.Volume && sheet.Nodes.Contains(node)))
                    yield return CreateVolumeMount(volume, connector, appendVolumeName: true, useComposeVolumeNames);
            }
        }

        foreach (GroupViewModel sourceGroup in sheet.Groups.Where(group => group.ContainedNodes.Contains(container)))
        {
            foreach (ConnectorViewModel connector in sheet.ConnectorsFor(sourceGroup))
            {
                if (connector.RelationType == RelationType.GroupVolumeMount &&
                    ReferenceEquals(connector.Source, sourceGroup) &&
                    connector.Target is NodeViewModel { Type: NodeType.Volume } volume && sheet.Nodes.Contains(volume))
                    yield return CreateVolumeMount(volume, connector, appendVolumeName: false, useComposeVolumeNames);
            }
        }
    }

    private static ContainerMountSpec CreateVolumeMount(
        NodeViewModel volume, ConnectorViewModel connector, bool appendVolumeName, bool useComposeVolumeName)
    {
        string source = volume.EffectiveVolumeName;
        string path = connector.MountPath?.Trim() ?? string.Empty;
        string target = appendVolumeName || path.Length == 0
            ? (path.Length == 0 ? "/volumes" : path.TrimEnd('/')) + "/" + source
            : path;
        return new ContainerMountSpec
        {
            Kind = MountKind.Volume,
            Source = useComposeVolumeName ? volume.Name : source,
            Target = target,
            ReadOnly = connector.MountReadOnly,
            VolumeNoCopy = connector.MountAdditionalOptions
                .Split(['·', ',', ';'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .Contains("nocopy", StringComparer.OrdinalIgnoreCase)
        };
    }

    internal readonly record struct DirectMount(NodeViewModel Container, NodeViewModel Storage, ContainerMountSpec Spec);

    internal static bool TryGetDirectMount(ConnectorViewModel connector, out DirectMount direct)
    {
        direct = default;
        if (connector.RelationType != RelationType.VolumeMount ||
            connector.Source is not NodeViewModel source || connector.Target is not NodeViewModel target)
            return false;

        NodeViewModel container = source.Type == NodeType.Container ? source : target;
        NodeViewModel storage = ReferenceEquals(container, source) ? target : source;
        if (container.Type != NodeType.Container || storage.Type is not (NodeType.Volume or NodeType.HostPath))
            return false;

        string path = string.IsNullOrWhiteSpace(connector.MountPath) ? "/data" : connector.MountPath.Trim();
        var spec = new ContainerMountSpec
        {
            Kind = storage.Type == NodeType.HostPath ? MountKind.Bind : MountKind.Volume,
            Source = storage.Type == NodeType.HostPath ? storage.HostPath : storage.EffectiveVolumeName,
            Target = path,
            ReadOnly = connector.MountReadOnly
        };
        direct = new DirectMount(container, storage, spec);
        return true;
    }

    internal static bool SameMountLocation(ContainerMountSpec left, ContainerMountSpec right) =>
        left.Kind == right.Kind && ContainerMountParser.MountTargetsEqual(left.Target, right.Target) &&
        (left.Kind == MountKind.Bind
            ? ContainerMountParser.HostPathsEqual(left.Source, right.Source)
            : string.Equals(left.Source, right.Source, StringComparison.Ordinal));

    internal static bool MatchesSavedMount(DirectMount direct, ContainerMountSpec saved) =>
        SameMountLocation(direct.Spec, saved) ||
        (direct.Spec.Kind == MountKind.Volume && saved.Kind == MountKind.Volume &&
         !string.IsNullOrWhiteSpace(direct.Storage.ParentSheet?.ComposeRawYaml) &&
         string.Equals(saved.Source, direct.Storage.Name, StringComparison.Ordinal) &&
         ContainerMountParser.MountTargetsEqual(direct.Spec.Target, saved.Target));

    internal static string NextMountPath(SheetViewModel sheet, NodeViewModel container,
        ConnectorViewModel? ignored = null)
    {
        var used = container.MountSpecifications.Concat(GroupMounts(sheet, container))
            .Select(mount => ContainerMountParser.MountTargetKey(mount.Target)).ToHashSet(StringComparer.Ordinal);
        foreach (ConnectorViewModel connector in sheet.ConnectorsFor(container))
        {
            if (!ReferenceEquals(connector, ignored) && TryGetDirectMount(connector, out DirectMount direct))
                used.Add(ContainerMountParser.MountTargetKey(direct.Spec.Target));
        }

        if (!used.Contains("/data"))
            return "/data";
        for (int suffix = 2; ; suffix++)
        {
            string path = $"/data-{suffix}";
            if (!used.Contains(path))
                return path;
        }
    }

    internal static List<ContainerMountSpec> ResolveRuntimeMounts(
        SheetViewModel sheet, NodeViewModel container, out List<ContainerMountSpec> groupMounts) =>
        ResolveMounts(sheet, container, useComposeVolumeNames: false, out groupMounts);

    internal static List<ContainerMountSpec> ResolveComposeMounts(SheetViewModel sheet, NodeViewModel container,
        Func<string, string> unlinkedVolumeName) =>
        ResolveMounts(sheet, container, useComposeVolumeNames: true, out _, unlinkedVolumeName);

    private static List<ContainerMountSpec> ResolveMounts(
        SheetViewModel sheet, NodeViewModel container, bool useComposeVolumeNames, out List<ContainerMountSpec> groupMounts,
        Func<string, string>? unlinkedVolumeName = null)
    {
        bool useDirectLinks = sheet.RuntimeKind == RuntimeKind.DockerEngine || useComposeVolumeNames;
        var directMounts = new List<ContainerMountSpec>();
        var represented = new List<DirectMount>();
        if (useDirectLinks)
        {
            foreach (ConnectorViewModel connector in sheet.ConnectorsFor(container))
            {
                if (!TryGetDirectMount(connector, out DirectMount direct) || !ReferenceEquals(direct.Container, container) ||
                    !sheet.Nodes.Contains(direct.Storage))
                    continue;

                ContainerMountSpec spec = direct.Spec;
                if (string.IsNullOrWhiteSpace(spec.Source))
                    throw new FormatException($"'{container.Name}'의 마운트 원본이 비어 있습니다: {spec.Target}");

                ContainerMountSpec? existing = container.MountSpecifications
                    .FirstOrDefault(mount => MatchesSavedMount(direct, mount));
                spec.VolumeNoCopy = existing?.VolumeNoCopy ?? false;
                spec.BindPropagation = existing?.BindPropagation ?? "rprivate";
                ApplyMountOptions(spec, connector.MountOptions);
                represented.Add(direct);
                if (useComposeVolumeNames && spec.Kind == MountKind.Volume)
                {
                    spec = spec.Clone();
                    spec.Source = direct.Storage.Name;
                }
                directMounts.Add(spec);
            }
        }

        var result = new List<ContainerMountSpec>();
        var byTarget = new Dictionary<string, ContainerMountSpec>(StringComparer.Ordinal);
        foreach (ContainerMountSpec ordinary in container.MountSpecifications)
        {
            if (represented.Any(direct => MatchesSavedMount(direct, ordinary))) continue;
            ContainerMountSpec mount = ordinary.Clone();
            if (unlinkedVolumeName != null && mount.Kind == MountKind.Volume && !string.IsNullOrWhiteSpace(mount.Source))
                mount.Source = unlinkedVolumeName(mount.Source);
            Add(mount);
        }

        foreach (ContainerMountSpec mount in directMounts)
            Add(mount);

        groupMounts = [];
        foreach (ContainerMountSpec mount in GroupMounts(sheet, container, useComposeVolumeNames))
        {
            if (string.IsNullOrWhiteSpace(mount.Source))
                throw new FormatException($"'{container.Name}'의 그룹 마운트 원본이 비어 있습니다: {mount.Target}");
            if (Add(mount))
                groupMounts.Add(mount);
        }
        return result;

        bool Add(ContainerMountSpec mount)
        {
            if (!ContainerMountParser.IsAbsoluteContainerPath(mount.Target) ||
                (mount.Kind == MountKind.Bind && string.IsNullOrWhiteSpace(mount.Source)))
                throw new FormatException($"'{container.Name}'의 마운트 경로가 올바르지 않습니다: {mount.Target}");

            mount.Target = ContainerMountParser.NormalizeMountTarget(mount.Target);
            string key = ContainerMountParser.MountTargetKey(mount.Target);
            if (byTarget.TryAdd(key, mount))
            {
                result.Add(mount);
                return true;
            }

            ContainerMountSpec previous = byTarget[key];
            if (!SameMountSettings(previous, mount))
            {
                throw new InvalidOperationException(
                    $"'{container.Name}'의 마운트 경로 '{mount.Target}'에 서로 다른 설정이 있습니다.");
            }
            return false;
        }
    }

    internal static bool SameMountSettings(ContainerMountSpec left, ContainerMountSpec right) =>
        SameMountLocation(left, right) && left.ReadOnly == right.ReadOnly &&
        left.VolumeNoCopy == right.VolumeNoCopy && left.BindPropagation == right.BindPropagation &&
        left.TmpfsSizeBytes == right.TmpfsSizeBytes && left.TmpfsMode == right.TmpfsMode;

    internal sealed record ExternalGroupMountChange(
        List<ContainerMountSpec> Added, List<ContainerMountSpec> Removed, List<ContainerMountSpec> Applied)
    {
        internal bool HasChanges => Added.Count > 0 || Removed.Count > 0;
    }

    internal static ExternalGroupMountChange CompareExternalGroupMounts(
        SheetViewModel sheet, NodeViewModel container, IReadOnlyList<ContainerMountSpec> actual,
        IReadOnlyList<ContainerMountSpec>? previous)
    {
        List<ContainerMountSpec> desired = ResolveRuntimeMounts(sheet, container, out var groupMounts);
        var added = new List<ContainerMountSpec>();
        var removed = new List<ContainerMountSpec>();
        var applied = new List<ContainerMountSpec>();
        foreach (ContainerMountSpec old in previous ?? [])
        {
            if (!actual.Any(mount => SameMountSettings(mount, old))) continue;
            if (groupMounts.Any(mount => SameMountSettings(mount, old))) applied.Add(old);
            else if (!desired.Any(mount => SameMountSettings(mount, old))) removed.Add(old);
        }

        foreach (ContainerMountSpec mount in groupMounts)
        {
            ContainerMountSpec? occupying = actual.FirstOrDefault(candidate =>
                ContainerMountParser.MountTargetsEqual(candidate.Target, mount.Target));
            if (occupying != null && SameMountSettings(occupying, mount)) continue;
            if (occupying != null && !removed.Any(old => SameMountSettings(occupying, old)))
                throw new InvalidOperationException($"'{container.Name}'의 '{mount.Target}'에 기존 Docker 마운트가 있습니다.");
            added.Add(mount);
            applied.Add(mount);
        }
        return new ExternalGroupMountChange(added, removed, applied);
    }

    private static void ApplyMountOptions(ContainerMountSpec mount, string optionsText)
    {
        if (string.IsNullOrWhiteSpace(optionsText)) return;

        string[] options = optionsText.Split(['·', ',', ';'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (mount.Kind == MountKind.Volume)
            mount.VolumeNoCopy = options.Contains("nocopy", StringComparer.OrdinalIgnoreCase);
        if (mount.Kind == MountKind.Bind)
        {
            string[] modes = ["private", "rprivate", "shared", "rshared", "slave", "rslave"];
            mount.BindPropagation = options.FirstOrDefault(option => modes.Contains(option, StringComparer.OrdinalIgnoreCase))
                ?.ToLowerInvariant() ?? "rprivate";
        }
    }

    internal static IEnumerable<ContainerMountSpec> OrdinaryObservedMounts(
        SheetViewModel sheet, NodeViewModel container, IEnumerable<ContainerMountSpec> observed)
    {
        List<ContainerMountSpec>? applied = sheet.ResourceBindings
            .FirstOrDefault(binding => binding.BindingId == container.SyncBindingId)?.AppliedGroupMounts;
        // The Docker container list can omit mount options that are only present on inspect.
        return applied is { Count: > 0 }
            ? observed.Where(mount => !applied.Any(groupMount =>
                SameMountLocation(mount, groupMount) && mount.ReadOnly == groupMount.ReadOnly))
            : observed;
    }
}
