using System.Text.Json;
using DockerDiagram.Contracts;
using DockerDiagram.Models;

namespace DockerDiagram.Infrastructure
{
    public sealed class DockerBuildxBuilderProvider : IBuildxBuilderProvider
    {
        private readonly IBuildxCommandRunner _runner;
        private readonly ConnectionProfile? _profile;

        public DockerBuildxBuilderProvider(
            IBuildxCommandRunner runner,
            ConnectionProfile? profile = null)
        {
            _runner = runner ?? throw new ArgumentNullException(nameof(runner));
            _profile = profile;
        }

        public async Task<IReadOnlyList<BuildxBuilderInfo>> GetBuildersAsync(
            CancellationToken cancellationToken = default)
        {
            BuildxCommandResult result = await _runner.RunAsync(
                BuildxCommandBuilder.CreateBuilderListArguments(),
                cancellationToken: cancellationToken);
            if (result.ExitCode != 0)
            {
                string error = FirstNonEmpty(result.StandardError, result.StandardOutput);
                if (error.Length == 0)
                    error = "Docker CLI가 오류 세부 정보를 반환하지 않았습니다.";
                throw new InvalidOperationException(
                    $"Buildx builder 목록을 불러오지 못했습니다.{Environment.NewLine}{error}".TrimEnd());
            }

            BuildxBuilderInfo[] builders = result.StandardOutput
                .Split(['\r', '\n'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .Select(line => ParseBuilder(line, _profile))
                .Where(builder => builder != null)
                .Cast<BuildxBuilderInfo>()
                .GroupBy(builder => builder.Name, StringComparer.OrdinalIgnoreCase)
                .Select(group => group.First())
                .OrderByDescending(builder => builder.IsCurrent)
                .ThenBy(builder => builder.Name, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (builders.Length == 0)
                throw new InvalidOperationException("Docker CLI가 Buildx builder 정보를 반환하지 않았습니다.");
            return builders;
        }

        internal static BuildxBuilderInfo? ParseBuilder(
            string json,
            ConnectionProfile? profile = null)
        {
            try
            {
                using JsonDocument document = JsonDocument.Parse(json);
                JsonElement root = document.RootElement;
                string name = GetString(root, "Name");
                if (string.IsNullOrWhiteSpace(name)) return null;

                var statuses = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var versions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var platforms = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var errors = new HashSet<string>(StringComparer.Ordinal);
                var nodeDetails = new List<BuildxBuilderNodeInfo>();
                AddIfPresent(errors, GetString(root, "Err"));
                AddIfPresent(errors, GetString(root, "Error"));

                if (root.TryGetProperty("Nodes", out JsonElement nodes) && nodes.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement node in nodes.EnumerateArray())
                    {
                        string nodeStatus = GetString(node, "Status");
                        string nodeVersion = FirstNonEmpty(GetString(node, "Buildkit"), GetString(node, "BuildKit"));
                        string nodeError = FirstNonEmpty(GetString(node, "Error"), GetString(node, "Err"));
                        string endpoint = FirstNonEmpty(GetString(node, "Endpoint"), GetString(node, "DriverEndpoint"));
                        var nodePlatforms = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        AddIfPresent(statuses, nodeStatus);
                        AddIfPresent(versions, nodeVersion);
                        AddPlatforms(node, nodePlatforms);
                        platforms.UnionWith(nodePlatforms);
                        nodeDetails.Add(new BuildxBuilderNodeInfo(
                            GetString(node, "Name"),
                            endpoint,
                            nodeStatus,
                            nodeVersion,
                            nodePlatforms.Order(StringComparer.OrdinalIgnoreCase).ToArray(),
                            nodeError,
                            BuildxEndpointMatcher.Match(endpoint, profile)));
                    }
                }

                return new BuildxBuilderInfo(
                    name,
                    GetBoolean(root, "Current"),
                    GetString(root, "Driver"),
                    string.Join(", ", statuses.Order(StringComparer.OrdinalIgnoreCase)),
                    string.Join(", ", versions.Order(StringComparer.OrdinalIgnoreCase)),
                    platforms.Order(StringComparer.OrdinalIgnoreCase).ToArray(),
                    string.Join(Environment.NewLine, errors),
                    nodeDetails);
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException)
            {
                return null;
            }
        }

        private static void AddPlatforms(JsonElement node, HashSet<string> platforms)
        {
            if (!node.TryGetProperty("Platforms", out JsonElement value)) return;

            if (value.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in value.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String)
                        AddPlatform(platforms, item.GetString());
                }
                return;
            }

            if (value.ValueKind != JsonValueKind.String) return;
            foreach (string item in (value.GetString() ?? string.Empty).Split(
                         ',',
                         StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            {
                AddPlatform(platforms, item);
            }
        }

        private static void AddPlatform(HashSet<string> platforms, string? value)
        {
            string platform = (value ?? string.Empty).Trim().TrimEnd('*');
            if (platform.Length > 0) platforms.Add(platform);
        }

        private static string GetString(JsonElement element, string propertyName) =>
            element.TryGetProperty(propertyName, out JsonElement property) && property.ValueKind == JsonValueKind.String
                ? property.GetString() ?? string.Empty
                : string.Empty;

        private static bool GetBoolean(JsonElement element, string propertyName) =>
            element.TryGetProperty(propertyName, out JsonElement property) &&
            property.ValueKind is JsonValueKind.True or JsonValueKind.False &&
            property.GetBoolean();

        private static void AddIfPresent(HashSet<string> values, string value)
        {
            if (!string.IsNullOrWhiteSpace(value)) values.Add(value.Trim());
        }

        private static string FirstNonEmpty(params string[] values) =>
            values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value))?.Trim() ?? string.Empty;
    }

    internal static class BuildxEndpointMatcher
    {
        public static BuildxEndpointMatch Match(string endpoint, ConnectionProfile? profile)
        {
            if (profile == null || string.IsNullOrWhiteSpace(endpoint))
                return BuildxEndpointMatch.Unknown;

            string candidate = Normalize(endpoint);
            foreach (string expected in GetExpectedEndpoints(profile))
            {
                if (candidate.Equals(Normalize(expected), StringComparison.OrdinalIgnoreCase))
                    return BuildxEndpointMatch.MatchesActiveConnection;
            }

            return BuildxEndpointMatch.DifferentConnection;
        }

        private static IEnumerable<string> GetExpectedEndpoints(ConnectionProfile profile)
        {
            if (!string.IsNullOrWhiteSpace(profile.DockerContextName))
                yield return profile.DockerContextName;
            if (!string.IsNullOrWhiteSpace(profile.DockerEndpoint))
                yield return profile.DockerEndpoint;
            if (profile.Type == EndpointType.Local)
                yield return "default";

            string resolved;
            try
            {
                resolved = DockerCliTargetEnvironment.ResolveDockerHost(profile);
            }
            catch (InvalidOperationException)
            {
                yield break;
            }

            yield return resolved;
        }

        private static string Normalize(string value) => value
            .Trim()
            .Replace('\\', '/')
            .TrimEnd('/');
    }
}
