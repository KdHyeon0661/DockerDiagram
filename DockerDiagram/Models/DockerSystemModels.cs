using System.Collections.Generic;
using System.Linq;
using System;
using DockerDiagram.Common;
using Newtonsoft.Json;

namespace DockerDiagram.Models
{
    public class SystemDiskUsage
    {
        public long LayersSize { get; set; }
        public bool HasLayersSize { get; set; } = true;
        public bool HasBuildCacheData { get; set; } = true;
        public List<SystemDiskUsageImage> Images { get; set; } = [];
        public List<SystemDiskUsageContainer> Containers { get; set; } = [];
        public List<SystemDiskUsageVolume> Volumes { get; set; } = [];
        public List<SystemDiskUsageBuildCache> BuildCache { get; set; } = [];

        public long ImagesSize => Images.Sum(i => i.Size);
        public long ContainersSize => Containers.Sum(c => c.SizeRw);
        public long VolumesSize => Volumes.Sum(v => v.UsageData?.Size ?? 0);
        public long BuildCacheSize => BuildCache.Sum(c => c.Size);
        public bool HasCompleteVolumeSizeData => Volumes.All(volume => volume.HasSizeData);
        public string FormattedLayersSize => HasLayersSize ? DiskUsageFormat.FormatBytes(LayersSize) : "N/A";
        public string FormattedImagesSize => DiskUsageFormat.FormatBytes(ImagesSize);
        public string FormattedContainersSize => DiskUsageFormat.FormatBytes(ContainersSize);
        public string FormattedVolumesSize => HasCompleteVolumeSizeData
            ? DiskUsageFormat.FormatBytes(VolumesSize)
            : "N/A";
        public string FormattedBuildCacheSize => HasBuildCacheData ? DiskUsageFormat.FormatBytes(BuildCacheSize) : "N/A";
    }

    public class SystemDiskUsageImage
    {
        public string? Id { get; set; }
        public string? ParentId { get; set; }
        public List<string>? RepoTags { get; set; }
        public List<string>? RepoDigests { get; set; }
        public long Created { get; set; }
        public long Size { get; set; }
        public long SharedSize { get; set; }
        public long VirtualSize { get; set; }
        public int Containers { get; set; }

        public string Repository => RepoTags == null || RepoTags.Count == 0 ? "<none>" : string.Join(", ", RepoTags);
        public string ShortId => DockerIdFormatter.Shorten(Id);
        public string FormattedSize => DiskUsageFormat.FormatBytes(Size);
        public string FormattedSharedSize => DiskUsageFormat.FormatBytes(SharedSize);
        public string CreatedText => DiskUsageFormat.FormatUnixTime(Created);
    }

    public class SystemDiskUsageContainer
    {
        public string? Id { get; set; }
        public List<string>? Names { get; set; }
        public string? Image { get; set; }
        public string? State { get; set; }
        public long SizeRw { get; set; }
        public long SizeRootFs { get; set; }

        public string Name => Names == null || Names.Count == 0 ? "<unnamed>" : string.Join(", ", Names.Select(n => n.TrimStart('/')));
        public string ShortId => DockerIdFormatter.Shorten(Id);
        public string FormattedSizeRw => DiskUsageFormat.FormatBytes(SizeRw);
        public string FormattedSizeRootFs => DiskUsageFormat.FormatBytes(SizeRootFs);
    }

    public class SystemDiskUsageVolume
    {
        public string? Name { get; set; }
        public string? Driver { get; set; }
        public string? Mountpoint { get; set; }
        public SystemDiskUsageUsageData? UsageData { get; set; }

        public bool HasSizeData => UsageData != null && UsageData.Size >= 0;
        public long Size => UsageData?.Size ?? 0;
        public long RefCount => UsageData?.RefCount ?? 0;
        public string FormattedSize => HasSizeData ? DiskUsageFormat.FormatBytes(Size) : "Unknown";
    }

    public class SystemDiskUsageUsageData
    {
        public long Size { get; set; }
        public long RefCount { get; set; }
    }

    public class SystemDiskUsageBuildCache
    {
        public string? ID { get; set; }
        public string? Parent { get; set; }
        public string? Type { get; set; }
        public string? Description { get; set; }
        public bool InUse { get; set; }
        public bool Shared { get; set; }
        public long Size { get; set; }
        public DateTime? CreatedAt { get; set; }
        public DateTime? LastUsedAt { get; set; }
        public int UsageCount { get; set; }

        public string ShortId => DockerIdFormatter.Shorten(ID);
        public string FormattedSize => DiskUsageFormat.FormatBytes(Size);
        public string CreatedText => DiskUsageFormat.FormatDateTime(CreatedAt);
        public string LastUsedText => DiskUsageFormat.FormatDateTime(LastUsedAt);
    }

    public static class DiskUsageFormat
    {
        public static string FormatBytes(long bytes)
        {
            if (bytes < 0) return "-";
            return ByteSizeFormatter.FormatMetric(bytes);
        }

        public static string FormatUnixTime(long value)
        {
            if (value <= 0) return "";

            try
            {
                return DateTimeOffset.FromUnixTimeSeconds(value).LocalDateTime.ToString(
                    "yyyy-MM-dd HH:mm",
                    System.Globalization.CultureInfo.InvariantCulture);
            }
            catch
            {
                return "";
            }
        }

        public static string FormatDateTime(DateTime? value)
        {
            return value.HasValue
                ? value.Value.ToLocalTime().ToString(
                    "yyyy-MM-dd HH:mm",
                    System.Globalization.CultureInfo.InvariantCulture)
                : "";
        }
    }

    public enum DockerPruneTarget
    {
        System,
        Container,
        Image,
        Volume,
        Network,
        AllResources
    }

    [Flags]
    public enum DockerPruneResource
    {
        None = 0,
        Containers = 1 << 0,
        Images = 1 << 1,
        Volumes = 1 << 2,
        Networks = 1 << 3,
        BuildCache = 1 << 4,
        All = Containers | Images | Volumes | Networks | BuildCache
    }

    public static class DockerPruneSafety
    {
        private static readonly string[] OrchestratorManagedLabelKeys =
        [
            "com.docker.swarm.service.id",
            "com.docker.swarm.task.id",
            "io.kubernetes.container.name",
            "io.kubernetes.pod.name",
            "io.kubernetes.pod.namespace"
        ];

        public static bool IsOrchestratorManaged(IReadOnlyDictionary<string, string>? labels) =>
            labels != null && OrchestratorManagedLabelKeys.Any(labels.ContainsKey);
    }

    public class DockerPruneOptions
    {
        public DockerPruneTarget Target { get; set; }
        public DockerPruneResource Resources { get; set; }
        public bool IncludeRunningContainers { get; set; }
        public bool AllImages { get; set; }
        public bool IncludeVolumes { get; set; }
        public bool IncludeAnonymousVolumes { get; set; } = true;
        public bool IncludeNamedVolumes { get; set; } = true;

        [JsonIgnore]
        public DockerPruneResource EffectiveResources => Resources != DockerPruneResource.None
            ? Resources
            : Target switch
            {
                DockerPruneTarget.Container => DockerPruneResource.Containers,
                DockerPruneTarget.Image => DockerPruneResource.Images,
                DockerPruneTarget.Volume => DockerPruneResource.Volumes,
                DockerPruneTarget.Network => DockerPruneResource.Networks,
                DockerPruneTarget.AllResources => DockerPruneResource.All,
                _ => DockerPruneResource.Containers |
                     DockerPruneResource.Images |
                     DockerPruneResource.Networks |
                     DockerPruneResource.BuildCache |
                     (IncludeVolumes ? DockerPruneResource.Volumes : DockerPruneResource.None)
            };
    }

    public class DockerPruneResult
    {
        private List<string> _containersDeleted = [];
        private List<DockerPruneImageDelete> _imagesDeleted = [];
        private List<string> _volumesDeleted = [];
        private List<string> _networksDeleted = [];
        private List<string> _buildCacheDeleted = [];
        private List<string> _failures = [];

        public List<string> ContainersDeleted
        {
            get => _containersDeleted;
            set => _containersDeleted = value ?? [];
        }

        public List<DockerPruneImageDelete> ImagesDeleted
        {
            get => _imagesDeleted;
            set => _imagesDeleted = value ?? [];
        }

        public List<string> VolumesDeleted
        {
            get => _volumesDeleted;
            set => _volumesDeleted = value ?? [];
        }

        public List<string> NetworksDeleted
        {
            get => _networksDeleted;
            set => _networksDeleted = value ?? [];
        }

        // Docker Engine의 build/prune 응답 필드명은 CachesDeleted다.
        [JsonProperty("CachesDeleted")]
        public List<string> BuildCacheDeleted
        {
            get => _buildCacheDeleted;
            set => _buildCacheDeleted = value ?? [];
        }

        [JsonIgnore]
        public List<string> Failures
        {
            get => _failures;
            set => _failures = value ?? [];
        }

        public long SpaceReclaimed { get; set; }

        public string Summary
        {
            get
            {
                var lines = new List<string>
                {
                    $"Containers: {ContainersDeleted.Count}",
                    $"Images: {ImagesDeleted.Count}",
                    $"Volumes: {VolumesDeleted.Count}",
                    $"Networks: {NetworksDeleted.Count}",
                    $"Build Cache: {BuildCacheDeleted.Count}",
                    $"Space reclaimed: {DiskUsageFormat.FormatBytes(SpaceReclaimed)}"
                };

                var deletedItems = ContainersDeleted
                    .Concat(VolumesDeleted)
                    .Concat(NetworksDeleted)
                    .Concat(BuildCacheDeleted)
                    .Concat(ImagesDeleted.Select(i => string.IsNullOrWhiteSpace(i.Deleted) ? i.Untagged : i.Deleted)
                        .Where(s => !string.IsNullOrWhiteSpace(s)))
                    .ToList();

                if (deletedItems.Count > 0)
                {
                    lines.Add("");
                    lines.AddRange(deletedItems.Select(item => $"- {item}"));
                }

                return string.Join("\n", lines);
            }
        }
    }

    public class DockerPruneImageDelete
    {
        public string Deleted { get; set; } = string.Empty;
        public string Untagged { get; set; } = string.Empty;
    }
}
