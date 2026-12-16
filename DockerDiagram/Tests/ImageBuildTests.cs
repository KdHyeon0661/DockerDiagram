using System.Formats.Tar;
using Docker.DotNet.Models;
using DockerDiagram.ApplicationServices;
using DockerDiagram.Contracts;
using DockerDiagram.Infrastructure;
using DockerDiagram.Models;
using static DockerDiagram.Tests.ScriptedDockerApiServer;

namespace DockerDiagram.Tests;

public sealed class ImageBuildTests
{
    [Fact]
    public void RegistryPortIsPreservedWhenSplittingAnImageReference()
    {
        Assert.Equal(("registry.local:5050/tools/worker", "release"),
            DockerImageReferenceParser.Split("registry.local:5050/tools/worker:release"));
        Assert.Equal(("registry.local:5050/tools/worker", "latest"),
            DockerImageReferenceParser.Split("registry.local:5050/tools/worker"));
    }

    [Fact]
    public async Task ImageInspectKeepsIdAndEntrypointAsync()
    {
        await using var api = new ScriptedDockerApiServer(["GET /images/worker:ci/json"], Json("""
            {"Id":"sha256:fixture","Config":{"Entrypoint":["/entry.sh"],"WorkingDir":"/work"}}
            """));
        using var engine = api.CreateService(RuntimeKind.DockerEngine);
        var image = await engine.InspectImageAsync("worker:ci");
        Assert.Equal("sha256:fixture", image.ID);
        Assert.Equal("/entry.sh", Assert.Single(image.Config.Entrypoint));
    }

    [Fact]
    public void DockerfileGenerationKeepsNewWorkdirAndEntrypoint()
    {
        var source = new ContainerInspectResponse
        {
            Config = new Config { Image = "base/worker:stable", WorkingDir = "/project", Entrypoint = ["/bin/launch"] }
        };
        string text = DockerfileGenerator.Build(source, new Config { WorkingDir = "/old" });
        Assert.Contains("FROM base/worker:stable", text);
        Assert.Contains("WORKDIR /project", text);
        Assert.Contains("ENTRYPOINT", text);
        Assert.Contains("/bin/launch", text);
        Assert.DoesNotContain("WORKDIR /old", text);
    }

    [Fact]
    public void ArchiveOmitsIgnoredBuildFilesButKeepsDockerfile()
    {
        using var context = new ScenarioDirectory();
        using var output = new ScenarioDirectory();
        context.Write("Dockerfile", "FROM scratch");
        context.Write(".dockerignore", "*.secret\nDockerfile\n");
        context.Write("stage.secret", "test-only");
        context.Write("code.txt", "hello");
        string archive = output.PathFor("build.tar");
        DockerBuildContextArchive.Create(context.Root, "Dockerfile", archive, default);
        using var source = File.OpenRead(archive);
        using var tar = new TarReader(source);
        var paths = new List<string>();
        while (tar.GetNextEntry() is { } entry) paths.Add(entry.Name);
        Assert.Contains("Dockerfile", paths);
        Assert.Contains("code.txt", paths);
        Assert.DoesNotContain("stage.secret", paths);
    }

    [Fact]
    public void DockerfileSpecificIgnoreRulesTakePrecedence()
    {
        using var context = new ScenarioDirectory();
        using var output = new ScenarioDirectory();
        context.Write(".dockerignore", "root-only.txt");
        context.Write("Containerfile.dockerignore", "private.txt");
        context.Write("Containerfile", "FROM scratch");
        context.Write("root-only.txt", "include");
        context.Write("private.txt", "omit");
        string name = output.PathFor("build.tar");
        DockerBuildContextArchive.Create(context.Root, "Containerfile", name, CancellationToken.None);
        using var stream = File.OpenRead(name);
        using var reader = new TarReader(stream);
        var paths = new List<string>();
        while (reader.GetNextEntry() is { } entry) paths.Add(entry.Name);
        Assert.Contains("root-only.txt", paths);
        Assert.DoesNotContain("private.txt", paths);
    }

    [Fact]
    public void CliProgressAccumulatesInterleavedLayersWithoutCountingThemTwice()
    {
        var progress = new DockerCliPullProgressTracker();
        Assert.Null(progress.Update("aacceeff0011: Pulling fs layer").Percent);
        var received = progress.Update("aacceeff0011: Downloading [==> ] 512kB/1MB");
        Assert.Equal(512000, received.CurrentBytes);
        Assert.Equal(1000000, received.TotalBytes);
        Assert.Equal(51.2, received.DisplayPercent!.Value, 5);

        var combined = progress.Update("bbddeeff0011: Downloading 1MB/4MB");
        Assert.Equal(1512000, combined.CurrentBytes);
        Assert.Equal(5000000, combined.TotalBytes);
        Assert.Equal(25.0, combined.DisplayPercent!.Value, 5);

        var firstComplete = progress.Update("aacceeff0011: Pull complete");
        Assert.Equal(2000000, firstComplete.CurrentBytes);
        Assert.Equal(5000000, firstComplete.TotalBytes);
        Assert.Equal(25.0, firstComplete.DisplayPercent!.Value, 5);
    }

    [Fact]
    public async Task TagOperationSendsTagAndRepositorySeparatelyAsync()
    {
        await using var api = new ScriptedDockerApiServer(
            ["POST /images/sha256:source/tag?repo=team%2Fworker&tag=candidate&force=1"], Empty(201));
        using var engine = api.CreateService(RuntimeKind.DockerEngine);
        await engine.TagImageAsync("sha256:source", "team/worker", "candidate", force: true);
        Assert.Equal("POST", Assert.Single(api.Requests).Method);
    }

    [Fact]
    public void EngineBuildRequestCannotIncludeBuildxSettings()
    {
        var request = new ImageBuildRequest("worker:verify", ".", "Dockerfile")
            { BuildxOptions = Options(ImageBuildOutputType.CacheOnly) };
        Assert.Throws<ArgumentException>(() => ImageBuildRequestValidator.Validate(request));
    }

    [Fact]
    public async Task EngineBuildPassesTheRequestedDockerfileAndReturnsLocalOutputAsync()
    {
        var images = TestDouble.Create<IImageService>((method, args) =>
        {
            Assert.Equal(nameof(IImageService.BuildImageAsync), method.Name);
            Assert.Equal("worker:ci", args[0]);
            Assert.Equal("custom/Dockerfile", args[2]);
            return Task.CompletedTask;
        });
        var result = await new DockerEngineImageBuildBackend(images).BuildAsync(
            new ImageBuildRequest("worker:ci", ".", "custom/Dockerfile"));
        Assert.True(result.UpdatesLocalImageStore);
        Assert.Equal("worker:ci", result.ImageReference);
    }

    [Fact]
    public void BuildxDiscoveryKeepsEachNodesPlatformsAndErrorState()
    {
        var builder = DockerBuildxBuilderProvider.ParseBuilder("""
            {"Name":"mixed","Driver":"docker-container","Nodes":[
              {"Name":"fast","Status":"running","Platforms":["linux/amd64"]},
              {"Name":"spare","Status":"stopped","Platforms":["linux/arm64"],"Error":"offline"}]}
            """)!;
        Assert.True(builder.IsAvailable);
        Assert.Equal(new[] { "linux/amd64" }, builder.NodeDetails[0].Platforms);
        Assert.False(builder.NodeDetails[1].IsAvailable);
        Assert.Contains("offline", builder.AllErrors);
    }

    [Fact]
    public void UnavailableSelectedBuilderCannotBeReplacedSilently()
    {
        var request = Request(ImageBuildOutputType.CacheOnly);
        var available = new BuildxBuilderInfo("other", true, "docker-container", "running", "v1", ["linux/amd64"], "");
        var preflight = BuildxBuildPreflightAnalyzer.Analyze(request, [available]);
        Assert.False(preflight.CanBuild);
        Assert.NotEmpty(preflight.Errors);
    }

    [Fact]
    public void SecretAndBuildArgValuesStayInTheirOwnArguments()
    {
        var request = Request(ImageBuildOutputType.CacheOnly);
        request = request with { BuildxOptions = request.BuildxOptions! with
        {
            BuildArguments = new Dictionary<string, string> { ["GREETING"] = "hello world" },
            Secrets = [new("registry_token", BuildxSecretSourceType.Environment, "REGISTRY_TOKEN")]
        } };
        var args = BuildxCommandBuilder.CreateBuildArguments(request, "progress file.json");
        Assert.Contains("GREETING=hello world", args);
        Assert.Contains("type=env,id=registry_token,src=REGISTRY_TOKEN", args);
        Assert.Contains("progress file.json", args);
    }

    [Fact]
    public void CacheExporterDoesNotLoadOrPushTheImage()
    {
        var args = BuildxCommandBuilder.CreateBuildArguments(Request(ImageBuildOutputType.CacheOnly), "out.json");
        Assert.Contains("type=cacheonly", args);
        Assert.DoesNotContain("--push", args);
        Assert.DoesNotContain("--load", args);
    }

    [Fact]
    public void ArchiveOutputNeedsDestinationAndCompatiblePlatformCount()
    {
        var request = Request(ImageBuildOutputType.DockerArchive);
        Assert.Throws<ArgumentException>(() => ImageBuildRequestValidator.Validate(request));
        request = request with { BuildxOptions = request.BuildxOptions! with
        {
            OutputLocation = "build-image.tar",
            Platforms = ["linux/amd64", "linux/arm64"]
        } };
        Assert.Throws<ArgumentException>(() => ImageBuildRequestValidator.Validate(request));
        ImageBuildRequestValidator.Validate(request with { BuildxOptions = request.BuildxOptions with { OutputType = ImageBuildOutputType.OciArchive } });
    }

    [Fact]
    public async Task CanceledBuildNeverCallsTheSelectedBackendAsync()
    {
        var backend = TestDouble.Create<IImageBuildBackend>((method, _) => method.Name == "get_Backend"
            ? ImageBuildBackend.DockerEngineApi
            : throw new InvalidOperationException("Canceled request reached backend"));
        var coordinator = new ImageBuildCoordinator(backend);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => coordinator.BuildAsync(
            new ImageBuildRequest("worker:ci", ".", "Dockerfile"), cancellationToken: new CancellationToken(true)));
    }

    [Fact]
    public void BuilderEndpointComparisonRejectsAnUnrelatedEngine()
    {
        var profile = new ConnectionProfile
        {
            Type = EndpointType.DockerContext, DockerContextName = "team-test",
            DockerEndpoint = "tcp://docker-a.example:2376"
        };
        Assert.Equal(BuildxEndpointMatch.MatchesActiveConnection, BuildxEndpointMatcher.Match("team-test", profile));
        Assert.Equal(BuildxEndpointMatch.DifferentConnection, BuildxEndpointMatcher.Match("tcp://docker-b.example:2376", profile));
    }


    private static BuildxImageBuildOptions Options(ImageBuildOutputType output) =>
        new("fixture-builder", ["linux/amd64"], new Dictionary<string, string>(), "", false, false, output, "");

    private static ImageBuildRequest Request(ImageBuildOutputType output) =>
        new("worker:ci", "build context", "Dockerfile", ImageBuildBackend.Buildx)
        {
            BuildxOptions = Options(output)
        };
}
