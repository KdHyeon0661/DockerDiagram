using DockerDiagram.ApplicationServices;
using DockerDiagram.Contracts;
using DockerDiagram.Models;

namespace DockerDiagram.Tests;

public sealed class ImageBuildCoordinatorTests
{
    [Fact]
    public async Task BuildAsyncRoutesRequestAndForwardsExecutionContext()
    {
        var backend = new RecordingImageBuildBackend(ImageBuildBackend.DockerEngineApi);
        var coordinator = new ImageBuildCoordinator(backend);
        var progress = new RecordingProgress();
        using var cancellation = new CancellationTokenSource();
        ImageBuildRequest request = ValidRequest();

        ImageBuildResult result = await coordinator.BuildAsync(
            request,
            progress,
            cancellation.Token);

        Assert.Same(request, backend.Request);
        Assert.Same(progress, backend.Progress);
        Assert.Equal(cancellation.Token, backend.CancellationToken);
        Assert.Equal(ImageBuildBackend.DockerEngineApi, result.Backend);
        Assert.Equal("example/api:1", result.ImageReference);
    }

    [Fact]
    public async Task BuildAsyncRejectsUnavailableBackendBeforeExecution()
    {
        var backend = new RecordingImageBuildBackend(ImageBuildBackend.DockerEngineApi);
        var coordinator = new ImageBuildCoordinator(backend);

        NotSupportedException error = await Assert.ThrowsAsync<NotSupportedException>(
            () => coordinator.BuildAsync(ValidBuildxRequest()));

        Assert.Contains("Buildx", error.Message, StringComparison.Ordinal);
        Assert.Null(backend.Request);
    }

    [Fact]
    public async Task CoordinatorRejectsInvalidConstructionAndRequestBeforeExecution()
    {
        var first = new RecordingImageBuildBackend(ImageBuildBackend.DockerEngineApi);
        var duplicate = new RecordingImageBuildBackend(ImageBuildBackend.DockerEngineApi);

        Assert.Throws<ArgumentException>(() => new ImageBuildCoordinator());
        Assert.Throws<ArgumentException>(() => new ImageBuildCoordinator(first, duplicate));

        var coordinator = new ImageBuildCoordinator(first);
        await Assert.ThrowsAsync<ArgumentException>(() =>
            coordinator.BuildAsync(ValidRequest() with { ImageReference = " " }));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            coordinator.BuildAsync(ValidRequest() with { BuildContextPath = "" }));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            coordinator.BuildAsync(ValidRequest() with { DockerfilePath = "" }));
        Assert.Null(first.Request);
    }

    [Fact]
    public async Task BuildAsyncHonorsPreCanceledTokenBeforeCallingBackend()
    {
        var backend = new RecordingImageBuildBackend(ImageBuildBackend.DockerEngineApi);
        var coordinator = new ImageBuildCoordinator(backend);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            coordinator.BuildAsync(ValidRequest(), cancellationToken: cancellation.Token));

        Assert.Null(backend.Request);
    }

    private static ImageBuildRequest ValidRequest() =>
        new("example/api:1", "C:\\source", "C:\\source\\Dockerfile");

    private static ImageBuildRequest ValidBuildxRequest() =>
        new("example/api:1", "C:\\source", "C:\\source\\Dockerfile", ImageBuildBackend.Buildx)
        {
            BuildxOptions = new BuildxImageBuildOptions(
                string.Empty,
                ["linux/amd64"],
                new Dictionary<string, string>(),
                string.Empty,
                Pull: false,
                NoCache: false,
                ImageBuildOutputType.DockerImageStore,
                string.Empty)
        };

    private sealed class RecordingImageBuildBackend(ImageBuildBackend backend) : IImageBuildBackend
    {
        public ImageBuildBackend Backend { get; } = backend;
        public ImageBuildRequest? Request { get; private set; }
        public IProgress<ImageBuildProgress>? Progress { get; private set; }
        public CancellationToken CancellationToken { get; private set; }

        public Task<ImageBuildResult> BuildAsync(
            ImageBuildRequest request,
            IProgress<ImageBuildProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            Request = request;
            Progress = progress;
            CancellationToken = cancellationToken;
            return Task.FromResult(new ImageBuildResult(
                Backend,
                request.ImageReference,
                ImageBuildOutputType.DockerImageStore,
                request.ImageReference));
        }
    }

    private sealed class RecordingProgress : IProgress<ImageBuildProgress>
    {
        public void Report(ImageBuildProgress value)
        {
        }
    }
}
