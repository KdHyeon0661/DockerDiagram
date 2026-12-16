using DockerDiagram.ApplicationServices;
using Docker.DotNet.Models;
using DockerDiagram.Models;

namespace DockerDiagram.Infrastructure
{
    public partial class DockerApiService
    {
        // =========================================================
        // 3. IImageService 구현
        // =========================================================

        /// <summary>
        /// 다운로드되어 있는 로컬 도커 이미지 목록을 가져오며, 하나의 이미지가 여러 태그를 가졌을 경우 분리하여 반환합니다.
        /// </summary>
        public async Task<List<DockerImage>> GetImagesAsync()
        {
            var images = await _client.Images.ListImagesAsync(new ImagesListParameters { All = false });
            var result = new List<DockerImage>();

            foreach (var img in images)
            {
                // 이미지의 각 repository:tag 조합을 별도 항목으로 표시합니다.
                if (img.RepoTags != null && img.RepoTags.Count > 0)
                {
                    foreach (var repoTag in img.RepoTags)
                    {
                        int lastColonIndex = repoTag.LastIndexOf(':');
                        string repository = lastColonIndex > 0 ? repoTag[..lastColonIndex] : repoTag;
                        string tag = lastColonIndex > 0 ? repoTag[(lastColonIndex + 1)..] : "<none>";

                        result.Add(new DockerImage
                        {
                            Id = repoTag,
                            Repository = repository,
                            Tag = tag,
                            Digest = img.ID,
                            Size = img.Size
                        });
                    }
                }
                else
                {
                    // 태그가 벗겨진 진짜 좀비 이미지 (<none>:<none>)
                    result.Add(new DockerImage
                    {
                        Id = img.ID, // 태그가 없으므로 도커 고유의 해시 ID(sha256)를 발급
                        Repository = "<none>",
                        Tag = "<none>",
                        Digest = img.ID,
                        Size = img.Size
                    });
                }
            }
            return result;
        }

        // =========================================================
        // 4. IVolumeService 구현
        // =========================================================

        /// <summary>
        /// 도커 엔진에 생성된 물리적 볼륨(Volume) 목록을 조회합니다.
        /// </summary>
        public async Task<List<DockerVolume>> GetVolumesAsync(
            CancellationToken cancellationToken = default)
        {
            var volumes = await _client.Volumes.ListAsync(cancellationToken);
            return volumes.Volumes.Select(v =>
            {
                var labels = CopyLabels(v.Labels);
                return new DockerVolume
                {
                    Name = v.Name,
                    Id = v.Name,
                    RuntimeVersion = DiagramSynchronizationOwnership.CreateVolumeVersion(v.CreatedAt, labels),
                    Driver = string.IsNullOrWhiteSpace(v.Driver) ? "local" : v.Driver,
                    Labels = labels,
                    ComposeProjectName = FirstNonEmpty(
                        GetLabel(labels, "com.docker.compose.project"),
                        GetLabel(labels, "com.dockerdiagram.project")),
                    ComposeResourceName = FirstNonEmpty(
                        GetLabel(labels, "com.docker.compose.volume"),
                        GetLabel(labels, "com.dockerdiagram.resource"),
                        v.Name),
                    ProjectSource = string.IsNullOrWhiteSpace(GetLabel(labels, "com.docker.compose.project"))
                        ? (string.IsNullOrWhiteSpace(GetLabel(labels, "com.dockerdiagram.project")) ? string.Empty : "Template")
                        : "Compose"
                };
            }).ToList();
        }

        // =========================================================
        // 5. INetworkService 구현
        // =========================================================

        /// <summary>
        /// 도커 엔진에 생성된 가상 네트워크 그룹 목록을 조회합니다.
        /// </summary>
        public async Task<List<DockerNetworkGroup>> GetNetworksAsync(
            CancellationToken cancellationToken = default) // 반환 타입 변경!
        {
            var networks = await _client.Networks.ListNetworksAsync(
                new NetworksListParameters(),
                cancellationToken);
            return networks.Select(n =>
            {
                var labels = CopyLabels(n.Labels);
                return new DockerNetworkGroup
                {
                    Name = n.Name,
                    Id = n.ID,
                    Driver = n.Driver,
                    Scope = n.Scope,
                    Ingress = n.Ingress == true,
                    Labels = labels,
                    ComposeProjectName = FirstNonEmpty(
                        GetLabel(labels, "com.docker.compose.project"),
                        GetLabel(labels, "com.dockerdiagram.project")),
                    ComposeResourceName = FirstNonEmpty(
                        GetLabel(labels, "com.docker.compose.network"),
                        GetLabel(labels, "com.dockerdiagram.resource"),
                        n.Name),
                    ProjectSource = string.IsNullOrWhiteSpace(GetLabel(labels, "com.docker.compose.project"))
                        ? (string.IsNullOrWhiteSpace(GetLabel(labels, "com.dockerdiagram.project")) ? string.Empty : "Template")
                        : "Compose"
                };
            }).ToList();
        }

        private static Dictionary<string, string> CopyLabels(IDictionary<string, string>? labels)
        {
            return labels == null
                ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, string>(labels, StringComparer.OrdinalIgnoreCase);
        }

        private static string GetLabel(Dictionary<string, string> labels, string key)
        {
            return labels.TryGetValue(key, out string? value) ? value ?? string.Empty : string.Empty;
        }

        private static string FirstNonEmpty(params string[] values)
        {
            foreach (string value in values)
            {
                if (!string.IsNullOrWhiteSpace(value))
                    return value;
            }

            return string.Empty;
        }

        private static int ParseComposeContainerNumber(string value)
        {
            return int.TryParse(value, out int number) && number > 0 ? number : 0;
        }
    }
}
