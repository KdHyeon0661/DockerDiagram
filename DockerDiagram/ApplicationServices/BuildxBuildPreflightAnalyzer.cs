using DockerDiagram.Models;

namespace DockerDiagram.ApplicationServices
{
    public sealed record BuildxBuildPreflightResult(
        BuildxBuilderInfo? Builder,
        IReadOnlyList<string> Errors,
        IReadOnlyList<string> Warnings)
    {
        public bool CanBuild => Errors.Count == 0;
        public string ErrorMessage => string.Join(Environment.NewLine, Errors);
    }

    public static class BuildxBuildPreflightAnalyzer
    {
        public static BuildxBuildPreflightResult Analyze(
            ImageBuildRequest request,
            IReadOnlyList<BuildxBuilderInfo> builders,
            BuildxHostCapabilities? hostCapabilities = null)
        {
            ArgumentNullException.ThrowIfNull(request);
            ArgumentNullException.ThrowIfNull(builders);

            var errors = new List<string>();
            var warnings = new List<string>();
            BuildxImageBuildOptions? options = request.BuildxOptions;
            if (request.Backend != ImageBuildBackend.Buildx || options == null)
            {
                errors.Add("Buildx 빌드 요청과 옵션이 필요합니다.");
                return new BuildxBuildPreflightResult(null, errors, warnings);
            }

            BuildxBuilderInfo? builder = ResolveBuilder(options.BuilderName, builders);
            if (builder == null)
            {
                errors.Add(string.IsNullOrWhiteSpace(options.BuilderName)
                    ? "현재 선택된 Buildx builder를 찾을 수 없습니다."
                    : $"Buildx builder를 찾을 수 없습니다: {options.BuilderName}");
                return new BuildxBuildPreflightResult(null, errors, warnings);
            }

            if (!string.IsNullOrWhiteSpace(builder.Error))
            {
                errors.Add($"Buildx builder '{builder.Name}' 연결 오류:{Environment.NewLine}{builder.Error}");
            }

            string[] requestedPlatforms = options.Platforms
                .Where(platform => !platform.Equals("local", StringComparison.OrdinalIgnoreCase))
                .ToArray();
            BuildxBuilderNodeInfo[] relevantNodes = ResolveRelevantNodes(
                builder,
                requestedPlatforms,
                errors,
                warnings);

            if (builder.NodeDetails.Count == 0 && requestedPlatforms.Length > 0 && builder.Platforms.Count == 0)
            {
                warnings.Add($"builder '{builder.Name}'의 지원 플랫폼 정보를 확인할 수 없습니다.");
            }
            else if (builder.NodeDetails.Count == 0)
            {
                string[] unsupported = requestedPlatforms
                    .Where(requested => !builder.Platforms.Any(supported => PlatformsMatch(requested, supported)))
                    .ToArray();
                if (unsupported.Length > 0)
                {
                    errors.Add(
                        $"builder '{builder.Name}'이(가) 다음 플랫폼을 지원하지 않습니다: " +
                        string.Join(", ", unsupported));
                }
            }

            if (builder.Driver.Equals("docker", StringComparison.OrdinalIgnoreCase) &&
                options.OutputType is ImageBuildOutputType.OciArchive or ImageBuildOutputType.DockerArchive)
            {
                errors.Add(
                    $"'{options.OutputType}' 출력은 docker driver에서 지원되지 않습니다. " +
                    "docker-container, cloud, kubernetes 또는 remote driver builder를 선택하세요.");
            }

            if (builder.Driver.Equals("docker", StringComparison.OrdinalIgnoreCase) &&
                requestedPlatforms.Length > 1 &&
                options.OutputType == ImageBuildOutputType.DockerImageStore)
            {
                BuildxHostCapabilities capabilities = hostCapabilities ?? BuildxHostCapabilities.Unknown;
                if (capabilities.SupportsMultiPlatformLocalImages == false)
                {
                    errors.Add(
                        $"docker driver의 다중 플랫폼 빌드는 containerd 이미지 저장소가 필요합니다. " +
                        $"현재 저장소: {capabilities.ImageStoreDescription}");
                }
                else if (capabilities.SupportsMultiPlatformLocalImages == null)
                {
                    warnings.Add(
                        "Docker Engine 이미지 저장소 capability를 확인하지 못했습니다. " +
                        "다중 플랫폼 지원 여부는 Buildx 실행 시 최종 확인됩니다.");
                }
            }

            if (requestedPlatforms.Length > 1 &&
                options.OutputType == ImageBuildOutputType.DockerImageStore &&
                !builder.Driver.Equals("docker", StringComparison.OrdinalIgnoreCase))
            {
                errors.Add(
                    "custom builder의 --load 출력은 단일 플랫폼만 지원합니다. " +
                    "다중 플랫폼 결과는 Registry 또는 OCI archive로 출력하세요.");
            }

            AddNodeWarnings(builder, relevantNodes, warnings);

            return new BuildxBuildPreflightResult(builder, errors, warnings);
        }

        private static BuildxBuilderNodeInfo[] ResolveRelevantNodes(
            BuildxBuilderInfo builder,
            string[] requestedPlatforms,
            List<string> errors,
            List<string> warnings)
        {
            if (builder.NodeDetails.Count == 0) return [];

            BuildxBuilderNodeInfo[] available = builder.NodeDetails
                .Where(node => node.IsAvailable)
                .ToArray();
            if (available.Length == 0)
            {
                string detail = string.IsNullOrWhiteSpace(builder.AllErrors)
                    ? string.Empty
                    : $"{Environment.NewLine}{builder.AllErrors}";
                errors.Add($"Buildx builder '{builder.Name}'에 사용 가능한 노드가 없습니다.{detail}");
                return [];
            }

            if (requestedPlatforms.Length == 0) return available;

            var relevant = new HashSet<BuildxBuilderNodeInfo>();
            foreach (string platform in requestedPlatforms)
            {
                BuildxBuilderNodeInfo[] matches = available
                    .Where(node => node.Platforms.Any(supported => PlatformsMatch(platform, supported)))
                    .ToArray();
                if (matches.Length == 0)
                {
                    BuildxBuilderNodeInfo[] unknown = available
                        .Where(node => node.Platforms.Count == 0)
                        .ToArray();
                    if (unknown.Length > 0)
                    {
                        relevant.UnionWith(unknown);
                        warnings.Add(
                            $"builder '{builder.Name}'의 일부 노드에서 '{platform}' 지원 여부를 확인할 수 없습니다: " +
                            string.Join(", ", unknown.Select(NodeDisplayName)));
                    }
                    else
                    {
                        errors.Add($"builder '{builder.Name}'에 사용 가능한 '{platform}' 노드가 없습니다.");
                    }
                    continue;
                }

                relevant.UnionWith(matches);
            }

            BuildxBuilderNodeInfo[] failedButRelevant = builder.NodeDetails
                .Where(node => !node.IsAvailable &&
                               requestedPlatforms.Any(platform =>
                                   node.Platforms.Any(supported => PlatformsMatch(platform, supported))))
                .ToArray();
            if (failedButRelevant.Length > 0 && relevant.Count > 0)
            {
                warnings.Add(
                    "일부 대상 플랫폼 노드에 오류가 있지만 정상 노드로 빌드를 계속할 수 있습니다: " +
                    string.Join(", ", failedButRelevant.Select(NodeDisplayName)));
            }

            return relevant.ToArray();
        }

        private static void AddNodeWarnings(
            BuildxBuilderInfo builder,
            BuildxBuilderNodeInfo[] relevantNodes,
            List<string> warnings)
        {
            if (builder.NodeDetails.Count == 0)
            {
                string[] statuses = builder.Status.Split(
                    ',',
                    StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                if (statuses.Any(status => !status.Equals("running", StringComparison.OrdinalIgnoreCase)))
                {
                    warnings.Add(
                        $"builder 상태가 '{builder.Status}'입니다. Buildx가 빌드 시작 시 자동으로 기동을 시도합니다.");
                }
                return;
            }

            BuildxBuilderNodeInfo[] nodes = relevantNodes.Length > 0
                ? relevantNodes.ToArray()
                : builder.NodeDetails.Where(node => node.IsAvailable).ToArray();
            BuildxBuilderNodeInfo[] stopped = nodes.Where(node => !node.IsRunning).ToArray();
            if (stopped.Length > 0)
            {
                warnings.Add(
                    "다음 builder 노드는 실행 중 상태가 아닙니다. Buildx가 빌드 시작 시 자동 기동을 시도합니다: " +
                    string.Join(", ", stopped.Select(NodeDisplayName)));
            }

            string[] differentEndpoints = nodes
                .Where(node => node.EndpointMatch == BuildxEndpointMatch.DifferentConnection)
                .Select(node => string.IsNullOrWhiteSpace(node.Endpoint) ? NodeDisplayName(node) : node.Endpoint)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (differentEndpoints.Length > 0)
            {
                warnings.Add(
                    "선택한 builder는 활성 Docker 연결과 다른 endpoint에서 실행됩니다: " +
                    string.Join(", ", differentEndpoints));
            }
        }

        private static string NodeDisplayName(BuildxBuilderNodeInfo node) =>
            string.IsNullOrWhiteSpace(node.Name) ? "이름 없는 노드" : node.Name;

        public static BuildxBuilderInfo? ResolveBuilder(
            string builderName,
            IReadOnlyList<BuildxBuilderInfo> builders)
        {
            if (!string.IsNullOrWhiteSpace(builderName))
            {
                return builders.FirstOrDefault(builder =>
                    builder.Name.Equals(builderName.Trim(), StringComparison.OrdinalIgnoreCase));
            }

            return builders.FirstOrDefault(builder => builder.IsCurrent) ??
                   (builders.Count > 0 ? builders[0] : null);
        }

        private static bool PlatformsMatch(string requested, string supported)
        {
            string[] requestedParts = NormalizePlatform(requested).Split('/');
            string[] supportedParts = NormalizePlatform(supported).Split('/');
            if (requestedParts.Length == 0 || supportedParts.Length == 0) return false;
            if (!requestedParts[0].Equals(supportedParts[0], StringComparison.OrdinalIgnoreCase))
                return false;
            if (requestedParts.Length == 1 || supportedParts.Length == 1)
                return true;
            if (!requestedParts[1].Equals(supportedParts[1], StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            return requestedParts.Length < 3 ||
                   supportedParts.Length < 3 ||
                   requestedParts[2].Equals(supportedParts[2], StringComparison.OrdinalIgnoreCase);
        }

        private static string NormalizePlatform(string value) => value.Trim().TrimEnd('*');
    }
}
