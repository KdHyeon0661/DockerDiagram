using DockerDiagram.Models;

namespace DockerDiagram.Infrastructure
{
    public static class BuildxCommandBuilder
    {
        public static IReadOnlyList<string> CreateBuildArguments(
            ImageBuildRequest request,
            string metadataFilePath)
        {
            ArgumentNullException.ThrowIfNull(request);
            ArgumentException.ThrowIfNullOrWhiteSpace(metadataFilePath);

            BuildxImageBuildOptions options = request.BuildxOptions
                ?? throw new ArgumentException("Buildx 빌드 옵션이 필요합니다.", nameof(request));

            var arguments = new List<string>
            {
                "buildx",
                "build",
                "--progress",
                "plain",
                "--metadata-file",
                metadataFilePath,
                "--file",
                request.DockerfilePath,
                "--tag",
                request.ImageReference
            };

            if (!string.IsNullOrWhiteSpace(options.BuilderName))
            {
                arguments.Add("--builder");
                arguments.Add(options.BuilderName.Trim());
            }

            if (options.Platforms.Count > 0)
            {
                arguments.Add("--platform");
                arguments.Add(string.Join(',', options.Platforms.Select(platform => platform.Trim())));
            }

            foreach ((string key, string value) in options.BuildArguments.OrderBy(pair => pair.Key, StringComparer.Ordinal))
            {
                arguments.Add("--build-arg");
                arguments.Add($"{key}={value}");
            }

            foreach (BuildxBuildSecret secret in (options.Secrets ?? []).OrderBy(item => item.Id, StringComparer.Ordinal))
            {
                string type = secret.SourceType == BuildxSecretSourceType.Environment ? "env" : "file";
                arguments.Add("--secret");
                arguments.Add(
                    $"type={type},id={FormatCsvValue(secret.Id.Trim())},src={FormatCsvValue(secret.Source.Trim())}");
            }

            if (!string.IsNullOrWhiteSpace(options.TargetStage))
            {
                arguments.Add("--target");
                arguments.Add(options.TargetStage.Trim());
            }

            if (options.Pull) arguments.Add("--pull");
            if (options.NoCache) arguments.Add("--no-cache");

            AddOutputArguments(arguments, options);
            arguments.Add(request.BuildContextPath);
            return arguments;
        }

        public static IReadOnlyList<string> CreateBuilderListArguments() =>
            ["buildx", "ls", "--format", "{{json .}}"];

        private static void AddOutputArguments(List<string> arguments, BuildxImageBuildOptions options)
        {
            switch (options.OutputType)
            {
                case ImageBuildOutputType.DockerImageStore:
                    arguments.Add("--load");
                    break;
                case ImageBuildOutputType.Registry:
                    arguments.Add("--push");
                    break;
                case ImageBuildOutputType.OciArchive:
                    AddOutput(arguments, $"type=oci,dest={FormatCsvValue(options.OutputLocation)}");
                    break;
                case ImageBuildOutputType.DockerArchive:
                    AddOutput(arguments, $"type=docker,dest={FormatCsvValue(options.OutputLocation)}");
                    break;
                case ImageBuildOutputType.LocalDirectory:
                    AddOutput(arguments, $"type=local,dest={FormatCsvValue(options.OutputLocation)}");
                    break;
                case ImageBuildOutputType.CacheOnly:
                    AddOutput(arguments, "type=cacheonly");
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(options), options.OutputType, "알 수 없는 Buildx 출력 방식입니다.");
            }
        }

        private static void AddOutput(List<string> arguments, string value)
        {
            arguments.Add("--output");
            arguments.Add(value);
        }

        private static string FormatCsvValue(string value)
        {
            if (!value.Contains(',') && !value.Contains('"')) return value;
            return $"\"{value.Replace("\"", "\"\"")}\"";
        }
    }
}
