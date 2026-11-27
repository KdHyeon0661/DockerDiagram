using DockerDiagram.Contracts;
using DockerDiagram.Infrastructure;
using DockerDiagram.Models;

namespace DockerDiagram.Tests;

public sealed class BuildxImageBuildBackendTests
{
    [Fact]
    public async Task BuildAsyncStreamsProgressReadsMetadataAndReportsPreflightWarnings()
    {
        var runner = new StubBuildxCommandRunner();
        string? metadataPath = null;
        runner.Handler = (arguments, progress, _) =>
        {
            metadataPath = ValueAfter(arguments, "--metadata-file");
            File.WriteAllText(
                metadataPath,
                "{\"containerimage.descriptor\":{\"digest\":\"sha256:abc123\"}}");
            progress?.Report(new BuildxOutputLine(
                BuildxOutputChannel.StandardError,
                "#1 [internal] load Dockerfile"));
            progress?.Report(new BuildxOutputLine(
                BuildxOutputChannel.StandardError,
                "#9 exporting to image"));
            return Task.FromResult(new BuildxCommandResult(0, string.Empty, string.Empty));
        };
        var provider = new StubBuilderProvider(
            [CreateBuilder(status: "stopped")]);
        var backend = new BuildxImageBuildBackend(runner, provider);
        var progress = new RecordingProgress<ImageBuildProgress>();

        ImageBuildResult result = await backend.BuildAsync(CreateRequest(), progress);

        Assert.Equal(ImageBuildBackend.Buildx, result.Backend);
        Assert.Equal(ImageBuildOutputType.DockerImageStore, result.OutputType);
        Assert.Equal("example/api:3", result.OutputLocation);
        Assert.Equal("sha256:abc123", result.Digest);
        Assert.NotNull(metadataPath);
        Assert.False(File.Exists(metadataPath));
        Assert.Contains(progress.Values, item => item.Phase == ImageBuildProgressPhase.Preparing);
        Assert.Contains(progress.Values, item => item.Phase == ImageBuildProgressPhase.Building);
        Assert.Contains(progress.Values, item => item.Phase == ImageBuildProgressPhase.Exporting);
        Assert.Contains(progress.Values, item => item.Phase == ImageBuildProgressPhase.Completed);
        Assert.Contains(
            progress.Values,
            item => item.Message.Contains("사전 점검 주의사항", StringComparison.Ordinal) &&
                    item.Detail.Contains("자동으로 기동", StringComparison.Ordinal));
    }

    [Fact]
    public async Task BuildAsyncReportsFailureAndCancellationWithTheirOwnDetails()
    {
        {
            string errorOutput = string.Join(
                Environment.NewLine,
                Enumerable.Range(1, 20).Select(index => $"line-{index}"));
            var runner = new StubBuildxCommandRunner
            {
                Result = new BuildxCommandResult(
                    1,
                    "build step context from stdout",
                    errorOutput)
            };
            var backend = new BuildxImageBuildBackend(runner, CreateBuilderProvider());
            var progress = new RecordingProgress<ImageBuildProgress>();

            InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                backend.BuildAsync(CreateRequest(), progress));

            Assert.Contains("stderr:", error.Message, StringComparison.Ordinal);
            Assert.Contains("stdout:", error.Message, StringComparison.Ordinal);
            Assert.Contains("build step context from stdout", error.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("line-8" + Environment.NewLine, error.Message, StringComparison.Ordinal);
            Assert.Contains("line-9", error.Message, StringComparison.Ordinal);
            Assert.Contains("line-20", error.Message, StringComparison.Ordinal);
            Assert.Single(progress.Values, item => item.Phase == ImageBuildProgressPhase.Failed);
        }

        {
            var runner = new StubBuildxCommandRunner();
            using var cancellation = new CancellationTokenSource();
            cancellation.Cancel();
            runner.Handler = (_, _, token) => Task.FromCanceled<BuildxCommandResult>(token);
            var backend = new BuildxImageBuildBackend(runner, CreateBuilderProvider());
            var progress = new RecordingProgress<ImageBuildProgress>();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                backend.BuildAsync(CreateRequest(), progress, cancellation.Token));

            Assert.Contains(progress.Values, item => item.Phase == ImageBuildProgressPhase.Canceled);
        }
    }

    [Fact]
    public async Task BuildAsyncRunsFreshPreflightAndUsesHostCapabilityWhenRequired()
    {
        var blockedRunner = new StubBuildxCommandRunner();
        var blockedProvider = new StubBuilderProvider(
            [CreateBuilder(["linux/amd64"], "docker")]);
        var blockedBackend = new BuildxImageBuildBackend(blockedRunner, blockedProvider);
        ImageBuildRequest unsupported = CreateRequest() with
        {
            BuildxOptions = CreateRequest().BuildxOptions! with
            {
                Platforms = ["linux/arm64"]
            }
        };

        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            blockedBackend.BuildAsync(unsupported));

        Assert.Contains("사전 점검", error.Message, StringComparison.Ordinal);
        Assert.Null(blockedRunner.Arguments);
        Assert.Equal(1, blockedProvider.CallCount);

        var allowedRunner = new StubBuildxCommandRunner();
        var capabilities = new StubHostCapabilityProvider(
            new BuildxHostCapabilities(true, "io.containerd.snapshotter.v1"));
        var allowedBackend = new BuildxImageBuildBackend(
            allowedRunner,
            new StubBuilderProvider(
                [CreateBuilder(["linux/amd64", "linux/arm64"], "docker")]),
            capabilities);
        ImageBuildRequest multiPlatform = CreateRequest() with
        {
            BuildxOptions = CreateRequest().BuildxOptions! with
            {
                Platforms = ["linux/amd64", "linux/arm64"]
            }
        };

        ImageBuildResult result = await allowedBackend.BuildAsync(multiPlatform);

        Assert.Equal(ImageBuildOutputType.DockerImageStore, result.OutputType);
        Assert.Equal(1, capabilities.CallCount);
        Assert.NotNull(allowedRunner.Arguments);
    }

    private static ImageBuildRequest CreateRequest() =>
        new("example/api:3", "C:\\source", "C:\\source\\Dockerfile", ImageBuildBackend.Buildx)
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

    private static StubBuilderProvider CreateBuilderProvider() =>
        new([CreateBuilder()]);

    private static BuildxBuilderInfo CreateBuilder(
        IReadOnlyList<string>? platforms = null,
        string driver = "docker-container",
        string status = "running") =>
        new(
            "test-builder",
            true,
            driver,
            status,
            "v0.13.2",
            platforms ?? ["linux/amd64", "linux/arm64"],
            string.Empty);

    private static string ValueAfter(IReadOnlyList<string> arguments, string flag)
    {
        int index = arguments.ToList().IndexOf(flag);
        Assert.True(index >= 0 && index + 1 < arguments.Count);
        return arguments[index + 1];
    }

    private sealed class RecordingProgress<T> : IProgress<T>
    {
        public List<T> Values { get; } = [];
        public void Report(T value) => Values.Add(value);
    }

    private sealed class StubBuilderProvider(IReadOnlyList<BuildxBuilderInfo> builders)
        : IBuildxBuilderProvider
    {
        public int CallCount { get; private set; }

        public Task<IReadOnlyList<BuildxBuilderInfo>> GetBuildersAsync(
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            CallCount++;
            return Task.FromResult(builders);
        }
    }

    private sealed class StubHostCapabilityProvider(BuildxHostCapabilities capabilities)
        : IBuildxHostCapabilityProvider
    {
        public int CallCount { get; private set; }

        public Task<BuildxHostCapabilities> GetCapabilitiesAsync(
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            CallCount++;
            return Task.FromResult(capabilities);
        }
    }
}
