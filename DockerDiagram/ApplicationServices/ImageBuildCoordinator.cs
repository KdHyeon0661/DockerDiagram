using DockerDiagram.Contracts;
using DockerDiagram.Models;

namespace DockerDiagram.ApplicationServices
{
    public sealed class ImageBuildCoordinator : IImageBuildCoordinator
    {
        private readonly Dictionary<ImageBuildBackend, IImageBuildBackend> _backends;

        public ImageBuildCoordinator(params IImageBuildBackend[] backends)
            : this((IEnumerable<IImageBuildBackend>)backends)
        {
        }

        public ImageBuildCoordinator(IEnumerable<IImageBuildBackend> backends)
        {
            ArgumentNullException.ThrowIfNull(backends);

            var registered = new Dictionary<ImageBuildBackend, IImageBuildBackend>();
            foreach (IImageBuildBackend backend in backends)
            {
                ArgumentNullException.ThrowIfNull(backend);
                if (!registered.TryAdd(backend.Backend, backend))
                {
                    throw new ArgumentException(
                        $"이미지 빌드 backend가 중복 등록되었습니다: {backend.Backend}",
                        nameof(backends));
                }
            }

            if (registered.Count == 0)
                throw new ArgumentException("이미지 빌드 backend가 하나 이상 필요합니다.", nameof(backends));

            _backends = registered;
        }

        public Task<ImageBuildResult> BuildAsync(
            ImageBuildRequest request,
            IProgress<ImageBuildProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            ImageBuildRequestValidator.Validate(request);
            cancellationToken.ThrowIfCancellationRequested();

            if (!_backends.TryGetValue(request.Backend, out IImageBuildBackend? backend))
            {
                throw new NotSupportedException(
                    $"현재 사용할 수 없는 이미지 빌드 backend입니다: {request.Backend}");
            }

            return backend.BuildAsync(request, progress, cancellationToken);
        }
    }
}
