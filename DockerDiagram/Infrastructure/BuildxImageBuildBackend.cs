using System.Text.Json;
using System.IO;
using DockerDiagram.ApplicationServices;
using DockerDiagram.Common;
using DockerDiagram.Contracts;
using DockerDiagram.Models;

namespace DockerDiagram.Infrastructure
{
    public sealed class BuildxImageBuildBackend : IImageBuildBackend
    {
        private readonly IBuildxCommandRunner _runner;
        private readonly IBuildxBuilderProvider _builderProvider;
        private readonly IBuildxHostCapabilityProvider _hostCapabilityProvider;

        public BuildxImageBuildBackend(
            IBuildxCommandRunner runner,
            IBuildxBuilderProvider? builderProvider = null,
            IBuildxHostCapabilityProvider? hostCapabilityProvider = null)
        {
            _runner = runner ?? throw new ArgumentNullException(nameof(runner));
            _builderProvider = builderProvider ?? new DockerBuildxBuilderProvider(_runner);
            _hostCapabilityProvider = hostCapabilityProvider ?? UnknownBuildxHostCapabilityProvider.Instance;
        }

        public ImageBuildBackend Backend => ImageBuildBackend.Buildx;

        public async Task<ImageBuildResult> BuildAsync(
            ImageBuildRequest request,
            IProgress<ImageBuildProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            ImageBuildRequestValidator.Validate(request);
            if (request.Backend != Backend)
                throw new ArgumentException("Buildx backend에는 Buildx 빌드 요청만 전달할 수 있습니다.", nameof(request));

            BuildxImageBuildOptions options = request.BuildxOptions!;
            string metadataFilePath = Path.Combine(
                Path.GetTempPath(),
                $"dockerdiagram-buildx-{Guid.NewGuid():N}.json");

            progress?.Report(new ImageBuildProgress(
                ImageBuildProgressPhase.Preparing,
                "Buildx 빌드 준비 중",
                CreatePreparationDetail(options)));

            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                IReadOnlyList<BuildxBuilderInfo> builders = await _builderProvider.GetBuildersAsync(cancellationToken);
                BuildxHostCapabilities hostCapabilities = await GetHostCapabilitiesAsync(cancellationToken);
                BuildxBuildPreflightResult preflight = BuildxBuildPreflightAnalyzer.Analyze(
                    request,
                    builders,
                    hostCapabilities);
                if (!preflight.CanBuild)
                {
                    throw new InvalidOperationException(
                        $"Buildx 사전 점검에 실패했습니다.{Environment.NewLine}{preflight.ErrorMessage}");
                }

                if (preflight.Warnings.Count > 0)
                {
                    progress?.Report(new ImageBuildProgress(
                        ImageBuildProgressPhase.Preparing,
                        "Buildx 사전 점검 주의사항",
                        string.Join(Environment.NewLine, preflight.Warnings)));
                }

                IReadOnlyList<string> arguments = BuildxCommandBuilder.CreateBuildArguments(
                    request,
                    metadataFilePath);
                var lineProgress = progress == null
                    ? null
                    : new DelegatingProgress<BuildxOutputLine>(line => ReportOutputLine(line, progress));
                BuildxCommandResult commandResult = await _runner.RunAsync(
                    arguments,
                    lineProgress,
                    cancellationToken);

                if (commandResult.ExitCode != 0)
                {
                    string error = ExtractFailure(commandResult);
                    throw new InvalidOperationException($"Buildx 이미지 빌드에 실패했습니다.{Environment.NewLine}{error}");
                }

                string digest = TryReadDigest(metadataFilePath);
                string outputLocation = ResolveOutputLocation(request.ImageReference, options);
                progress?.Report(new ImageBuildProgress(
                    ImageBuildProgressPhase.Completed,
                    "Buildx 빌드 완료",
                    string.IsNullOrWhiteSpace(digest) ? outputLocation : digest,
                    100));
                return new ImageBuildResult(
                    Backend,
                    request.ImageReference,
                    options.OutputType,
                    outputLocation,
                    digest);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                progress?.Report(new ImageBuildProgress(
                    ImageBuildProgressPhase.Canceled,
                    "Buildx 빌드 취소됨",
                    "사용자 또는 애플리케이션 종료 요청으로 빌드를 중단했습니다."));
                throw;
            }
            catch (Exception ex)
            {
                string error = ex.GetBaseException().Message;
                progress?.Report(new ImageBuildProgress(
                    ImageBuildProgressPhase.Failed,
                    "Buildx 빌드 실패",
                    error,
                    Error: error));
                if (ex is InvalidOperationException) throw;
                throw new InvalidOperationException($"Buildx 이미지 빌드를 실행하지 못했습니다. {error}", ex);
            }
            finally
            {
                TryDeleteMetadataFile(metadataFilePath);
            }
        }

        private static void ReportOutputLine(
            BuildxOutputLine output,
            IProgress<ImageBuildProgress> progress)
        {
            if (string.IsNullOrWhiteSpace(output.Text)) return;

            bool exporting = IsExportingLine(output.Text);
            progress.Report(new ImageBuildProgress(
                exporting ? ImageBuildProgressPhase.Exporting : ImageBuildProgressPhase.Building,
                exporting ? "빌드 결과 내보내는 중" : "BuildKit 빌드 진행 중",
                output.Text));
        }

        private async Task<BuildxHostCapabilities> GetHostCapabilitiesAsync(CancellationToken cancellationToken)
        {
            try
            {
                return await _hostCapabilityProvider.GetCapabilitiesAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                AppLog.Warning("Docker 이미지 저장소 capability 확인 실패", ex);
                return BuildxHostCapabilities.Unknown;
            }
        }

        private static bool IsExportingLine(string line) =>
            line.Contains("exporting", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("pushing", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("loading", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("sending tarball", StringComparison.OrdinalIgnoreCase);

        private static string CreatePreparationDetail(BuildxImageBuildOptions options)
        {
            string builder = string.IsNullOrWhiteSpace(options.BuilderName)
                ? "현재 builder"
                : options.BuilderName;
            string platforms = options.Platforms.Count == 0
                ? "builder 기본 플랫폼"
                : string.Join(", ", options.Platforms);
            return $"{builder} · {platforms}";
        }

        private static string ExtractFailure(BuildxCommandResult result)
        {
            string standardError = TakeRecentLines(result.StandardError);
            string standardOutput = TakeRecentLines(result.StandardOutput);
            if (standardError.Length == 0 && standardOutput.Length == 0)
                return $"Docker CLI가 종료 코드 {result.ExitCode}을(를) 반환했습니다.";

            var sections = new List<string>();
            if (standardError.Length > 0) sections.Add($"stderr:{Environment.NewLine}{standardError}");
            if (standardOutput.Length > 0) sections.Add($"stdout:{Environment.NewLine}{standardOutput}");
            return string.Join(Environment.NewLine, sections);
        }

        private static string TakeRecentLines(string source)
        {
            if (string.IsNullOrWhiteSpace(source)) return string.Empty;
            string[] lines = source.Split(
                ['\r', '\n'],
                StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            return string.Join(Environment.NewLine, lines.TakeLast(12));
        }

        private static string ResolveOutputLocation(
            string imageReference,
            BuildxImageBuildOptions options) => options.OutputType switch
            {
                ImageBuildOutputType.DockerImageStore or ImageBuildOutputType.Registry => imageReference,
                ImageBuildOutputType.OciArchive or
                ImageBuildOutputType.DockerArchive or
                ImageBuildOutputType.LocalDirectory => options.OutputLocation,
                _ => string.Empty
            };

        private static string TryReadDigest(string metadataFilePath)
        {
            if (!File.Exists(metadataFilePath)) return string.Empty;

            try
            {
                using JsonDocument document = JsonDocument.Parse(File.ReadAllText(metadataFilePath));
                JsonElement root = document.RootElement;
                if (TryGetNestedString(root, "containerimage.descriptor", "digest", out string digest))
                    return digest;
                if (TryGetString(root, "containerimage.digest", out digest)) return digest;
                if (TryGetString(root, "containerimage.config.digest", out digest)) return digest;
            }
            catch (Exception ex)
            {
                AppLog.Warning("Buildx metadata digest 읽기 실패", ex);
            }

            return string.Empty;
        }

        private static bool TryGetNestedString(
            JsonElement root,
            string objectName,
            string propertyName,
            out string value)
        {
            value = string.Empty;
            return root.TryGetProperty(objectName, out JsonElement nested) &&
                   nested.ValueKind == JsonValueKind.Object &&
                   TryGetString(nested, propertyName, out value);
        }

        private static bool TryGetString(JsonElement element, string propertyName, out string value)
        {
            value = string.Empty;
            if (!element.TryGetProperty(propertyName, out JsonElement property) ||
                property.ValueKind != JsonValueKind.String)
            {
                return false;
            }

            value = property.GetString() ?? string.Empty;
            return value.Length > 0;
        }

        private static void TryDeleteMetadataFile(string metadataFilePath)
        {
            try
            {
                if (File.Exists(metadataFilePath)) File.Delete(metadataFilePath);
            }
            catch (Exception ex)
            {
                AppLog.Warning($"임시 Buildx metadata 파일 정리 실패: {metadataFilePath}", ex);
            }
        }

        private sealed class DelegatingProgress<T>(Action<T> report) : IProgress<T>
        {
            public void Report(T value) => report(value);
        }


        private sealed class UnknownBuildxHostCapabilityProvider : IBuildxHostCapabilityProvider
        {
            public static UnknownBuildxHostCapabilityProvider Instance { get; } = new();

            public Task<BuildxHostCapabilities> GetCapabilitiesAsync(
                CancellationToken cancellationToken = default)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return Task.FromResult(BuildxHostCapabilities.Unknown);
            }
        }
    }
}
