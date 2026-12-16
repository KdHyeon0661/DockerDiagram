using Docker.DotNet.Models;
using DockerDiagram.Models;

namespace DockerDiagram.ApplicationServices
{
    public static class ContainerMountMapper
    {
        public static List<ContainerMountSpec> FromInspect(
            IEnumerable<MountPoint>? actualMounts,
            IEnumerable<Mount>? configuredMounts = null)
        {
            List<Mount> configured = configuredMounts?.ToList() ?? [];
            var result = new List<ContainerMountSpec>();
            foreach (MountPoint actual in actualMounts ?? [])
            {
                MountKind? kind = ParseKind(actual.Type);
                if (!kind.HasValue) continue;

                string target = actual.Destination ?? string.Empty;
                Mount? options = configured.FirstOrDefault(candidate =>
                    ParseKind(candidate.Type) == kind &&
                    candidate.Target != null && ContainerMountParser.MountTargetsEqual(candidate.Target, target));
                string source = kind == MountKind.Volume
                    ? string.IsNullOrWhiteSpace(actual.Name) ? options?.Source ?? string.Empty : actual.Name
                    : actual.Source ?? string.Empty;

                result.Add(new ContainerMountSpec
                {
                    Kind = kind.Value,
                    Source = source,
                    Target = target,
                    ReadOnly = !actual.RW,
                    BindPropagation = options?.BindOptions?.Propagation ??
                        (kind == MountKind.Bind && !string.IsNullOrWhiteSpace(actual.Propagation) ? actual.Propagation : "rprivate"),
                    VolumeNoCopy = options?.VolumeOptions?.NoCopy == true ||
                        (kind == MountKind.Volume && actual.Mode?.Split(',').Contains("nocopy", StringComparer.Ordinal) == true),
                    TmpfsSizeBytes = options?.TmpfsOptions?.SizeBytes ?? 0,
                    TmpfsMode = options?.TmpfsOptions?.Mode ?? Convert.ToUInt32("1777", 8)
                });
            }
            return result;
        }

        public static MountKind? ParseKind(string? type) => type?.ToLowerInvariant() switch
        {
            "volume" => MountKind.Volume,
            "bind" => MountKind.Bind,
            "tmpfs" => MountKind.Tmpfs,
            _ => null
        };

        internal static List<ContainerMountSpec> InspectMounts(ContainerInspectResponse inspect)
        {
            List<ContainerMountSpec> mounts = FromInspect(inspect.Mounts, inspect.HostConfig?.Mounts);
            IEnumerable<string> configuredTargets = (inspect.HostConfig?.Tmpfs?.Keys ?? [])
                .Concat((inspect.HostConfig?.Mounts ?? []).Select(mount => mount.Target))
                .Concat((inspect.Mounts ?? []).Select(mount => mount.Destination));
            foreach (string target in configuredTargets.Where(target => !string.IsNullOrWhiteSpace(target)))
            {
                if (!mounts.Any(mount => ContainerMountParser.MountTargetsEqual(mount.Target, target)))
                    mounts.Add(new ContainerMountSpec { Kind = MountKind.Tmpfs, Target = target });
            }
            return mounts;
        }
    }
}
