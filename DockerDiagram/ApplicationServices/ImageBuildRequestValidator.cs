using System.Text.RegularExpressions;
using DockerDiagram.Models;

namespace DockerDiagram.ApplicationServices
{
    public static partial class ImageBuildRequestValidator
    {
        public static void Validate(ImageBuildRequest request)
        {
            ArgumentNullException.ThrowIfNull(request);

            if (string.IsNullOrWhiteSpace(request.ImageReference))
                throw new ArgumentException("이미지 이름과 태그가 필요합니다.", nameof(request));
            if (string.IsNullOrWhiteSpace(request.BuildContextPath))
                throw new ArgumentException("빌드 컨텍스트 경로가 필요합니다.", nameof(request));
            if (string.IsNullOrWhiteSpace(request.DockerfilePath))
                throw new ArgumentException("Dockerfile 경로가 필요합니다.", nameof(request));
            if (!Enum.IsDefined(request.Backend))
                throw new ArgumentOutOfRangeException(nameof(request), request.Backend, "알 수 없는 이미지 빌드 backend입니다.");

            if (request.Backend == ImageBuildBackend.DockerEngineApi)
            {
                if (request.BuildxOptions != null)
                    throw new ArgumentException("Docker Engine API 빌드에는 Buildx 옵션을 지정할 수 없습니다.", nameof(request));
                return;
            }

            ValidateBuildxOptions(request.BuildxOptions, nameof(request));
        }

        private static void ValidateBuildxOptions(BuildxImageBuildOptions? options, string parameterName)
        {
            if (options == null)
                throw new ArgumentException("Buildx 빌드 옵션이 필요합니다.", parameterName);
            if (!Enum.IsDefined(options.OutputType))
                throw new ArgumentOutOfRangeException(parameterName, options.OutputType, "알 수 없는 Buildx 출력 방식입니다.");

            string builderName = options.BuilderName?.Trim() ?? string.Empty;
            if (builderName.Length > 0 && !BuilderNamePattern().IsMatch(builderName))
            {
                throw new ArgumentException(
                    "builder 이름에는 영문자, 숫자, 점(.), 밑줄(_), 하이픈(-)만 사용할 수 있습니다.",
                    parameterName);
            }

            if (options.Platforms == null)
                throw new ArgumentException("대상 플랫폼 목록이 필요합니다.", parameterName);

            var seenPlatforms = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string platformValue in options.Platforms)
            {
                string platform = platformValue?.Trim() ?? string.Empty;
                if (!platform.Equals("local", StringComparison.OrdinalIgnoreCase) &&
                    !PlatformPattern().IsMatch(platform))
                    throw new ArgumentException($"플랫폼 형식이 올바르지 않습니다: {platformValue}", parameterName);
                if (!seenPlatforms.Add(platform))
                    throw new ArgumentException($"플랫폼이 중복되었습니다: {platformValue}", parameterName);
            }

            if (options.BuildArguments == null)
                throw new ArgumentException("build arguments 목록이 필요합니다.", parameterName);

            foreach ((string key, _) in options.BuildArguments)
            {
                if (!BuildArgumentNamePattern().IsMatch(key))
                    throw new ArgumentException($"build argument 이름이 올바르지 않습니다: {key}", parameterName);
            }

            var secretIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (BuildxBuildSecret secret in options.Secrets ?? [])
            {
                if (!Enum.IsDefined(secret.SourceType))
                    throw new ArgumentOutOfRangeException(parameterName, secret.SourceType, "알 수 없는 Buildx secret source입니다.");
                if (string.IsNullOrWhiteSpace(secret.Id) || !SecretIdPattern().IsMatch(secret.Id.Trim()))
                    throw new ArgumentException($"secret id 형식이 올바르지 않습니다: {secret.Id}", parameterName);
                if (!secretIds.Add(secret.Id.Trim()))
                    throw new ArgumentException($"secret id가 중복되었습니다: {secret.Id}", parameterName);
                if (string.IsNullOrWhiteSpace(secret.Source))
                    throw new ArgumentException($"secret source가 필요합니다: {secret.Id}", parameterName);
            }

            string targetStage = options.TargetStage?.Trim() ?? string.Empty;
            if (targetStage.Length > 0 && !BuilderNamePattern().IsMatch(targetStage))
                throw new ArgumentException("target stage 이름 형식이 올바르지 않습니다.", parameterName);

            if (RequiresOutputLocation(options.OutputType) && string.IsNullOrWhiteSpace(options.OutputLocation))
                throw new ArgumentException("선택한 출력 방식에는 출력 경로가 필요합니다.", parameterName);

            if (seenPlatforms.Count > 1 && options.OutputType == ImageBuildOutputType.DockerArchive)
            {
                throw new ArgumentException(
                    "여러 플랫폼을 동시에 빌드할 때는 Docker archive 출력을 사용할 수 없습니다.",
                    parameterName);
            }
        }

        public static bool RequiresOutputLocation(ImageBuildOutputType outputType) => outputType is
            ImageBuildOutputType.OciArchive or
            ImageBuildOutputType.DockerArchive or
            ImageBuildOutputType.LocalDirectory;

        [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9_.-]*$", RegexOptions.CultureInvariant)]
        private static partial Regex BuilderNamePattern();

        [GeneratedRegex("^[a-z0-9]+(?:/[a-z0-9_]+(?:/[a-z0-9_.-]+)?)?$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
        private static partial Regex PlatformPattern();

        [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.CultureInvariant)]
        private static partial Regex BuildArgumentNamePattern();

        [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9_.-]*$", RegexOptions.CultureInvariant)]
        private static partial Regex SecretIdPattern();
    }
}
