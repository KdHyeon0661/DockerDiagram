using DockerDiagram.ApplicationServices;
using DockerDiagram.Common;
using DockerDiagram.Models;

namespace DockerDiagram.ViewModels
{
    public sealed record ImageBuildOutputChoice(
        ImageBuildOutputType Type,
        string DisplayName,
        string Description);

    public sealed class AdvancedImageBuildSettingsViewModel : ViewModelBase
    {
        private static readonly char[] PlatformSeparators = [',', ';', '\r', '\n'];

        private string _imageReference = string.Empty;
        private string _buildContextPath = string.Empty;
        private string _dockerfilePath = string.Empty;
        private string _builderName = string.Empty;
        private string _platformsText = string.Empty;
        private string _buildArgumentsText = string.Empty;
        private string _secretsText = string.Empty;
        private string _targetStage = string.Empty;
        private bool _pull;
        private bool _noCache;
        private string _outputLocation = string.Empty;
        private ImageBuildOutputChoice _selectedOutput;
        private string _preflightWarning = string.Empty;

        public AdvancedImageBuildSettingsViewModel(
            IEnumerable<BuildxBuilderInfo>? builders = null,
            BuildxHostCapabilities? hostCapabilities = null)
        {
            HostCapabilities = hostCapabilities ?? BuildxHostCapabilities.Unknown;
            Builders = (builders ?? [])
                .Where(builder => !string.IsNullOrWhiteSpace(builder.Name))
                .GroupBy(builder => builder.Name, StringComparer.OrdinalIgnoreCase)
                .Select(group => group.First())
                .OrderByDescending(builder => builder.IsCurrent)
                .ThenBy(builder => builder.Name, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            BuilderNames = Builders.Select(builder => builder.Name).ToArray();

            OutputChoices =
            [
                new(ImageBuildOutputType.DockerImageStore, "로컬 이미지 저장소", "빌드 결과를 현재 Docker Engine에서 바로 사용합니다."),
                new(ImageBuildOutputType.Registry, "Registry로 Push", "이미지 이름에 지정한 registry로 결과를 바로 전송합니다."),
                new(ImageBuildOutputType.OciArchive, "OCI archive", "OCI 표준 tar archive 파일로 저장합니다."),
                new(ImageBuildOutputType.DockerArchive, "Docker archive", "docker load로 불러올 수 있는 tar 파일로 저장합니다."),
                new(ImageBuildOutputType.LocalDirectory, "로컬 디렉터리", "빌드 결과 파일을 선택한 폴더로 내보냅니다."),
                new(ImageBuildOutputType.CacheOnly, "Cache only", "일반 이미지 출력 없이 BuildKit cache만 생성합니다.")
            ];
            _selectedOutput = OutputChoices[0];
        }

        public IReadOnlyList<BuildxBuilderInfo> Builders { get; }
        public IReadOnlyList<string> BuilderNames { get; }
        public IReadOnlyList<ImageBuildOutputChoice> OutputChoices { get; }
        public BuildxHostCapabilities HostCapabilities { get; }

        public string ImageReference
        {
            get => _imageReference;
            set => SetProperty(ref _imageReference, value);
        }

        public string BuildContextPath
        {
            get => _buildContextPath;
            set => SetProperty(ref _buildContextPath, value);
        }

        public string DockerfilePath
        {
            get => _dockerfilePath;
            set => SetProperty(ref _dockerfilePath, value);
        }

        public string BuilderName
        {
            get => _builderName;
            set
            {
                if (!SetProperty(ref _builderName, value)) return;
                OnPropertyChanged(nameof(SelectedBuilder));
                OnPropertyChanged(nameof(BuilderStatusSummary));
                OnPropertyChanged(nameof(BuilderPlatformsSummary));
                OnPropertyChanged(nameof(BuilderEndpointSummary));
                OnPropertyChanged(nameof(BuilderError));
            }
        }

        public BuildxBuilderInfo? SelectedBuilder =>
            BuildxBuildPreflightAnalyzer.ResolveBuilder(BuilderName, Builders);

        public string BuilderStatusSummary
        {
            get
            {
                BuildxBuilderInfo? builder = SelectedBuilder;
                if (builder == null) return "builder 정보를 찾을 수 없습니다.";
                string driver = string.IsNullOrWhiteSpace(builder.Driver) ? "driver 확인 불가" : builder.Driver;
                string status = string.IsNullOrWhiteSpace(builder.Status) ? "상태 확인 불가" : builder.Status;
                string buildKit = string.IsNullOrWhiteSpace(builder.BuildKitVersion)
                    ? string.Empty
                    : $" · BuildKit {builder.BuildKitVersion}";
                return $"{builder.DisplayName} · {driver} · {status}{buildKit}";
            }
        }

        public string BuilderPlatformsSummary => SelectedBuilder is { Platforms.Count: > 0 } builder
            ? $"지원 플랫폼: {string.Join(", ", builder.Platforms)}"
            : "지원 플랫폼 정보를 확인할 수 없습니다.";

        public string BuilderEndpointSummary => string.IsNullOrWhiteSpace(SelectedBuilder?.EndpointSummary)
            ? "endpoint 정보를 확인할 수 없습니다."
            : $"endpoint: {SelectedBuilder.EndpointSummary}";

        public string BuilderError => SelectedBuilder?.AllErrors ?? string.Empty;

        public string PreflightWarning
        {
            get => _preflightWarning;
            private set => SetProperty(ref _preflightWarning, value);
        }

        public string PlatformsText
        {
            get => _platformsText;
            set => SetProperty(ref _platformsText, value);
        }

        public string BuildArgumentsText
        {
            get => _buildArgumentsText;
            set => SetProperty(ref _buildArgumentsText, value);
        }

        public string SecretsText
        {
            get => _secretsText;
            set => SetProperty(ref _secretsText, value);
        }

        public string TargetStage
        {
            get => _targetStage;
            set => SetProperty(ref _targetStage, value);
        }

        public bool Pull
        {
            get => _pull;
            set => SetProperty(ref _pull, value);
        }

        public bool NoCache
        {
            get => _noCache;
            set => SetProperty(ref _noCache, value);
        }

        public ImageBuildOutputChoice SelectedOutput
        {
            get => _selectedOutput;
            set
            {
                ArgumentNullException.ThrowIfNull(value);
                if (!SetProperty(ref _selectedOutput, value)) return;
                OnPropertyChanged(nameof(IsOutputLocationRequired));
                OnPropertyChanged(nameof(OutputLocationLabel));
                OnPropertyChanged(nameof(OutputLocationHint));
            }
        }

        public string OutputLocation
        {
            get => _outputLocation;
            set => SetProperty(ref _outputLocation, value);
        }

        public bool IsOutputLocationRequired =>
            ImageBuildRequestValidator.RequiresOutputLocation(SelectedOutput.Type);

        public string OutputLocationLabel => SelectedOutput.Type == ImageBuildOutputType.LocalDirectory
            ? "출력 폴더"
            : "출력 파일";

        public string OutputLocationHint => SelectedOutput.Type switch
        {
            ImageBuildOutputType.OciArchive => "예: C:\\exports\\app.oci.tar",
            ImageBuildOutputType.DockerArchive => "예: C:\\exports\\app.docker.tar",
            ImageBuildOutputType.LocalDirectory => "빌드 결과를 저장할 폴더를 선택합니다.",
            _ => string.Empty
        };

        public void AddPlatformPreset(string platform)
        {
            if (string.IsNullOrWhiteSpace(platform)) return;

            List<string> platforms = ParsePlatforms(PlatformsText);
            if (platforms.Contains(platform, StringComparer.OrdinalIgnoreCase)) return;
            platforms.Add(platform);
            PlatformsText = string.Join(", ", platforms);
        }

        public bool TryCreateRequest(out ImageBuildRequest? request, out string error)
        {
            request = null;
            error = string.Empty;
            PreflightWarning = string.Empty;

            try
            {
                var options = new BuildxImageBuildOptions(
                    BuilderName.Trim(),
                    ParsePlatforms(PlatformsText),
                    ParseBuildArguments(BuildArgumentsText),
                    TargetStage.Trim(),
                    Pull,
                    NoCache,
                    SelectedOutput.Type,
                    OutputLocation.Trim(),
                    ParseSecrets(SecretsText));

                var candidate = new ImageBuildRequest(
                    ImageReference.Trim(),
                    BuildContextPath.Trim(),
                    DockerfilePath.Trim(),
                    ImageBuildBackend.Buildx)
                {
                    BuildxOptions = options
                };
                ImageBuildRequestValidator.Validate(candidate);
                if (Builders.Count > 0)
                {
                    BuildxBuildPreflightResult preflight = BuildxBuildPreflightAnalyzer.Analyze(
                        candidate,
                        Builders,
                        HostCapabilities);
                    if (!preflight.CanBuild)
                    {
                        error = preflight.ErrorMessage;
                        return false;
                    }

                    PreflightWarning = string.Join(Environment.NewLine, preflight.Warnings);
                }
                request = candidate;
                return true;
            }
            catch (ArgumentException ex)
            {
                error = ex.Message;
                return false;
            }
        }

        internal static List<string> ParsePlatforms(string value) => value
            .Split(PlatformSeparators, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .ToList();

        internal static IReadOnlyDictionary<string, string> ParseBuildArguments(string value)
        {
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            string[] lines = value.Split(['\r', '\n'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            foreach (string line in lines)
            {
                if (line.StartsWith('#')) continue;

                int separator = line.IndexOf('=');
                if (separator <= 0)
                    throw new ArgumentException($"build argument는 KEY=value 형식이어야 합니다: {line}");

                string key = line[..separator].Trim();
                string argumentValue = line[(separator + 1)..];
                if (!result.TryAdd(key, argumentValue))
                    throw new ArgumentException($"build argument가 중복되었습니다: {key}");
            }

            return result;
        }

        internal static IReadOnlyList<BuildxBuildSecret> ParseSecrets(string value)
        {
            var result = new List<BuildxBuildSecret>();
            string[] lines = value.Split(['\r', '\n'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            foreach (string line in lines)
            {
                if (line.StartsWith('#')) continue;

                int separator = line.IndexOf('=');
                if (separator <= 0)
                    throw new ArgumentException($"secret은 ID=file:경로 또는 ID=env:환경변수 형식이어야 합니다: {line}");

                string id = line[..separator].Trim();
                string sourceSpec = line[(separator + 1)..].Trim();
                BuildxSecretSourceType sourceType;
                string source;
                if (sourceSpec.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
                {
                    sourceType = BuildxSecretSourceType.File;
                    source = sourceSpec[5..].Trim();
                }
                else if (sourceSpec.StartsWith("env:", StringComparison.OrdinalIgnoreCase))
                {
                    sourceType = BuildxSecretSourceType.Environment;
                    source = sourceSpec[4..].Trim();
                }
                else
                {
                    throw new ArgumentException($"secret source 형식이 올바르지 않습니다: {line}");
                }

                result.Add(new BuildxBuildSecret(id, sourceType, source));
            }

            return result;
        }
    }
}
