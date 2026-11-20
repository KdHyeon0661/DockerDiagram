using DockerDiagram.Infrastructure;
using DockerDiagram.Models;

namespace DockerDiagram.Tests;

public sealed class LiveBuildxRuntimeTests
{
    [LiveDockerFact]
    public async Task BuildxCacheOnlyBuildCompletesWithoutLoadingOrPushingAnImage()
    {
        string contextPath = Directory.CreateTempSubdirectory("dockerdiagram-buildx-live-").FullName;
        string dockerfilePath = Path.Combine(contextPath, "Dockerfile");
        await File.WriteAllTextAsync(
            dockerfilePath,
            "FROM scratch\nLABEL org.opencontainers.image.title=\"DockerDiagram live test\"\n");
        var profile = new ConnectionProfile
        {
            Name = "Live local Docker",
            Type = EndpointType.Local,
            RuntimeKind = RuntimeKind.DockerEngine
        };
        var runner = new DockerBuildxCommandRunner(profile);
        var backend = new BuildxImageBuildBackend(
            runner,
            new DockerBuildxBuilderProvider(runner, profile));
        var request = new ImageBuildRequest(
            $"dockerdiagram-live-buildx:{Guid.NewGuid():N}",
            contextPath,
            dockerfilePath,
            ImageBuildBackend.Buildx)
        {
            BuildxOptions = new BuildxImageBuildOptions(
                string.Empty,
                [],
                new Dictionary<string, string>(),
                string.Empty,
                Pull: false,
                NoCache: true,
                ImageBuildOutputType.CacheOnly,
                string.Empty)
        };

        try
        {
            ImageBuildResult result = await backend.BuildAsync(request);

            Assert.Equal(ImageBuildOutputType.CacheOnly, result.OutputType);
            Assert.False(result.UpdatesLocalImageStore);
            Assert.Equal(string.Empty, result.OutputLocation);
        }
        finally
        {
            Directory.Delete(contextPath, recursive: true);
        }
    }
}
