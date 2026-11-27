using System.Reflection;
using Docker.DotNet.Models;
using DockerDiagram.Contracts;
using DockerDiagram.Infrastructure;
using DockerDiagram.Models;

namespace DockerDiagram.Tests;

public sealed class DockerEngineImageBuildBackendTests
{
    [Fact]
    public async Task BuildAsyncAdaptsProgressForwardsCancellationAndReturnsLocalImage()
    {
        IImageService imageService = DispatchProxy.Create<IImageService, RecordingImageBuildServiceProxy>();
        var recorder = (RecordingImageBuildServiceProxy)(object)imageService;
        var backend = new DockerEngineImageBuildBackend(imageService);
        var progress = new SynchronousRecordingProgress<ImageBuildProgress>();
        using var cancellation = new CancellationTokenSource();
        var request = new ImageBuildRequest(
            "example/api:1",
            "C:\\source",
            "C:\\source\\Dockerfile");

        ImageBuildResult result = await backend.BuildAsync(
            request,
            progress,
            cancellation.Token);

        Assert.Equal("example/api:1", recorder.ImageReference);
        Assert.Equal("C:\\source", recorder.BuildContextPath);
        Assert.Equal("C:\\source\\Dockerfile", recorder.DockerfilePath);
        Assert.Equal(cancellation.Token, recorder.CancellationToken);
        Assert.Collection(
            progress.Values,
            item => Assert.Equal(ImageBuildProgressPhase.Preparing, item.Phase),
            item =>
            {
                Assert.Equal(ImageBuildProgressPhase.Building, item.Phase);
                Assert.Equal(50, item.Percent);
            },
            item => Assert.Equal(ImageBuildProgressPhase.Completed, item.Phase));
        Assert.Equal(ImageBuildBackend.DockerEngineApi, result.Backend);
        Assert.Equal(ImageBuildOutputType.DockerImageStore, result.OutputType);
        Assert.True(result.UpdatesLocalImageStore);
    }

    [Fact]
    public async Task BuildAsyncDistinguishesFailureFromCancellation()
    {
        {
            IImageService imageService = DispatchProxy.Create<IImageService, RecordingImageBuildServiceProxy>();
            var recorder = (RecordingImageBuildServiceProxy)(object)imageService;
            var expected = new InvalidOperationException("engine build failed");
            recorder.Failure = expected;
            var progress = new SynchronousRecordingProgress<ImageBuildProgress>();

            InvalidOperationException actual = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                new DockerEngineImageBuildBackend(imageService).BuildAsync(
                    new ImageBuildRequest("example/api:1", "C:\\source", "C:\\source\\Dockerfile"),
                    progress));

            Assert.Same(expected, actual);
            Assert.Equal(
                "engine build failed",
                Assert.Single(
                    progress.Values,
                    item => item.Phase == ImageBuildProgressPhase.Failed).Error);
        }

        {
            IImageService imageService = DispatchProxy.Create<IImageService, RecordingImageBuildServiceProxy>();
            var recorder = (RecordingImageBuildServiceProxy)(object)imageService;
            recorder.Failure = new OperationCanceledException("canceled");
            var progress = new SynchronousRecordingProgress<ImageBuildProgress>();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                new DockerEngineImageBuildBackend(imageService).BuildAsync(
                    new ImageBuildRequest("example/api:1", "C:\\source", "C:\\source\\Dockerfile"),
                    progress));

            Assert.DoesNotContain(progress.Values, item => item.Phase == ImageBuildProgressPhase.Failed);
        }
    }

    private sealed class SynchronousRecordingProgress<T> : IProgress<T>
    {
        public List<T> Values { get; } = [];
        public void Report(T value) => Values.Add(value);
    }
}

public class RecordingImageBuildServiceProxy : DispatchProxy
{
    public string ImageReference { get; private set; } = string.Empty;
    public string BuildContextPath { get; private set; } = string.Empty;
    public string DockerfilePath { get; private set; } = string.Empty;
    public CancellationToken CancellationToken { get; private set; }
    public Exception? Failure { get; set; }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        if (targetMethod?.Name != nameof(IImageService.BuildImageAsync) || args == null)
            throw new NotSupportedException($"Unexpected image service call: {targetMethod?.Name}");

        ImageReference = Assert.IsType<string>(args[0]);
        BuildContextPath = Assert.IsType<string>(args[1]);
        DockerfilePath = Assert.IsType<string>(args[2]);
        CancellationToken = Assert.IsType<CancellationToken>(args[4]);

        if (Failure != null)
            return Task.FromException(Failure);

        if (args[3] is IProgress<JSONMessage> progress)
        {
            progress.Report(new JSONMessage
            {
                ID = "build-layer",
                Status = "Downloading",
                Progress = new JSONProgress { Current = 50, Total = 100 }
            });
        }

        return Task.CompletedTask;
    }
}
