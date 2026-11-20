using Docker.DotNet.Models;
using DockerDiagram.Contracts;
using DockerDiagram.Models;

namespace DockerDiagram.Infrastructure
{
    public sealed class DockerEngineImageBuildBackend : IImageBuildBackend
    {
        private readonly IImageService _imageService;

        public DockerEngineImageBuildBackend(IImageService imageService)
        {
            _imageService = imageService ?? throw new ArgumentNullException(nameof(imageService));
        }

        public ImageBuildBackend Backend => ImageBuildBackend.DockerEngineApi;

        public async Task<ImageBuildResult> BuildAsync(
            ImageBuildRequest request,
            IProgress<ImageBuildProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(request);
            if (request.Backend != Backend)
            {
                throw new ArgumentException(
                    $"Docker Engine backend는 {request.Backend} 요청을 처리할 수 없습니다.",
                    nameof(request));
            }

            progress?.Report(new ImageBuildProgress(
                ImageBuildProgressPhase.Preparing,
                "이미지 빌드 준비 중",
                "Docker Engine API에 빌드 컨텍스트를 전달할 준비를 하고 있습니다."));

            try
            {
                var tracker = new DockerPullProgressTracker("이미지 빌드");
                IProgress<JSONMessage>? dockerProgress = progress == null
                    ? null
                    : new DelegatingProgress<JSONMessage>(message =>
                    {
                        DockerPullProgressSnapshot snapshot = tracker.Update(message);
                        progress.Report(new ImageBuildProgress(
                            ImageBuildProgressPhase.Building,
                            snapshot.Message,
                            snapshot.DetailMessage,
                            snapshot.DisplayPercent));
                    });

                await _imageService.BuildImageAsync(
                    request.ImageReference,
                    request.BuildContextPath,
                    request.DockerfilePath,
                    dockerProgress,
                    cancellationToken);

                progress?.Report(new ImageBuildProgress(
                    ImageBuildProgressPhase.Completed,
                    "이미지 빌드 완료",
                    $"{request.ImageReference} 이미지가 Docker 이미지 저장소에 생성되었습니다.",
                    100));

                return new ImageBuildResult(
                    Backend,
                    request.ImageReference,
                    ImageBuildOutputType.DockerImageStore,
                    request.ImageReference);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                progress?.Report(new ImageBuildProgress(
                    ImageBuildProgressPhase.Failed,
                    "이미지 빌드 실패",
                    ex.Message,
                    Error: ex.Message));
                throw;
            }
        }

        private sealed class DelegatingProgress<T>(Action<T> report) : IProgress<T>
        {
            private readonly Action<T> _report = report ?? throw new ArgumentNullException(nameof(report));

            public void Report(T value) => _report(value);
        }
    }
}
