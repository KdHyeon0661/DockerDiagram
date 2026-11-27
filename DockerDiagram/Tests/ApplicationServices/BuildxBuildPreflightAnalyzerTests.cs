using DockerDiagram.ApplicationServices;
using DockerDiagram.Models;

namespace DockerDiagram.Tests;

public sealed class BuildxBuildPreflightAnalyzerTests
{
    [Fact]
    public void AnalyzeSelectsBuildersAndDistinguishesErrorsFromBootstrapWarnings()
    {
        {
            BuildxBuilderInfo[] builders =
            [
                CreateBuilder("default", "docker", ["linux/amd64"]),
                CreateBuilder("multi", "docker-container", ["linux/amd64", "linux/arm64/v8"], isCurrent: true)
            ];

            BuildxBuildPreflightResult current = BuildxBuildPreflightAnalyzer.Analyze(
                CreateRequest(string.Empty, ["linux/arm64"]),
                builders);
            BuildxBuildPreflightResult explicitSelection = BuildxBuildPreflightAnalyzer.Analyze(
                CreateRequest("default", ["linux/amd64"]),
                builders);
            BuildxBuildPreflightResult missing = BuildxBuildPreflightAnalyzer.Analyze(
                CreateRequest("missing", ["linux/amd64"]),
                builders);

            Assert.True(current.CanBuild, current.ErrorMessage);
            Assert.Equal("multi", current.Builder?.Name);
            Assert.True(explicitSelection.CanBuild, explicitSelection.ErrorMessage);
            Assert.Equal("default", explicitSelection.Builder?.Name);
            Assert.False(missing.CanBuild);
            Assert.Contains("missing", missing.ErrorMessage, StringComparison.Ordinal);
        }

        {
            BuildxBuildPreflightResult failed = BuildxBuildPreflightAnalyzer.Analyze(
                CreateRequest("desktop-linux", ["linux/amd64"]),
                [CreateBuilder(
                    "desktop-linux",
                    string.Empty,
                    [],
                    isCurrent: true,
                    error: "Docker engine stopped")]);
            BuildxBuildPreflightResult stopped = BuildxBuildPreflightAnalyzer.Analyze(
                CreateRequest("container", ["linux/amd64"]),
                [CreateBuilder(
                    "container",
                    "docker-container",
                    ["linux/amd64"],
                    isCurrent: true,
                    status: "stopped")]);
            BuildxBuildPreflightResult partiallyStopped = BuildxBuildPreflightAnalyzer.Analyze(
                CreateRequest("cluster", ["linux/amd64"]),
                [CreateBuilder(
                    "cluster",
                    "docker-container",
                    ["linux/amd64"],
                    isCurrent: true,
                    status: "running, stopped")]);

            Assert.False(failed.CanBuild);
            Assert.Contains("Docker engine stopped", failed.ErrorMessage, StringComparison.Ordinal);
            Assert.True(stopped.CanBuild, stopped.ErrorMessage);
            Assert.Contains(stopped.Warnings, warning => warning.Contains("자동으로 기동", StringComparison.Ordinal));
            Assert.True(partiallyStopped.CanBuild, partiallyStopped.ErrorMessage);
            Assert.Contains(partiallyStopped.Warnings, warning => warning.Contains("running, stopped", StringComparison.Ordinal));
        }
    }

    [Fact]
    public void AnalyzeMatchesRequestedPlatformsToRelevantHealthyNodes()
    {
        BuildxBuilderInfo builder = CreateBuilder(
            "cluster",
            "docker-container",
            ["linux/amd64", "linux/arm64"],
            isCurrent: true,
            nodes:
            [
                CreateNode("healthy", "default", ["linux/amd64"]),
                CreateNode("offline", "ssh://arm.example", ["linux/arm64"], "node unavailable")
            ]);

        BuildxBuildPreflightResult supported = BuildxBuildPreflightAnalyzer.Analyze(
            CreateRequest("cluster", ["linux/amd64"]),
            [builder]);
        BuildxBuildPreflightResult unsupported = BuildxBuildPreflightAnalyzer.Analyze(
            CreateRequest("cluster", ["linux/s390x"]),
            [builder]);
        BuildxBuildPreflightResult operatingSystemOnly = BuildxBuildPreflightAnalyzer.Analyze(
            CreateRequest("cluster", ["linux"]),
            [builder]);

        Assert.True(supported.CanBuild, supported.ErrorMessage);
        Assert.DoesNotContain(supported.Warnings, warning => warning.Contains("offline", StringComparison.Ordinal));
        Assert.False(unsupported.CanBuild);
        Assert.Contains("linux/s390x", unsupported.ErrorMessage, StringComparison.Ordinal);
        Assert.True(operatingSystemOnly.CanBuild, operatingSystemOnly.ErrorMessage);
    }

    [Fact]
    public void AnalyzeChecksDriverExporterAndHostCapabilitiesTogether()
    {
        {
            BuildxBuilderInfo docker = CreateBuilder(
                "default",
                "docker",
                ["linux/amd64", "linux/arm64"],
                isCurrent: true);
            BuildxBuilderInfo container = CreateBuilder(
                "cluster",
                "docker-container",
                ["linux/amd64", "linux/arm64"]);

            BuildxBuildPreflightResult archive = BuildxBuildPreflightAnalyzer.Analyze(
                CreateRequest("default", ["linux/amd64"], ImageBuildOutputType.OciArchive),
                [docker]);
            BuildxBuildPreflightResult registry = BuildxBuildPreflightAnalyzer.Analyze(
                CreateRequest("default", ["linux/amd64", "linux/arm64"], ImageBuildOutputType.Registry),
                [docker]);
            BuildxBuildPreflightResult load = BuildxBuildPreflightAnalyzer.Analyze(
                CreateRequest("cluster", ["linux/amd64", "linux/arm64"], ImageBuildOutputType.DockerImageStore),
                [docker, container]);

            Assert.False(archive.CanBuild);
            Assert.Contains("docker driver", archive.ErrorMessage, StringComparison.OrdinalIgnoreCase);
            Assert.True(registry.CanBuild, registry.ErrorMessage);
            Assert.DoesNotContain(registry.Warnings, warning => warning.Contains("이미지 저장소", StringComparison.Ordinal));
            Assert.False(load.CanBuild);
            Assert.Contains("--load", load.ErrorMessage, StringComparison.Ordinal);
        }

        {
            ImageBuildRequest request = CreateRequest(
                "default",
                ["linux/amd64", "linux/arm64"],
                ImageBuildOutputType.DockerImageStore);
            BuildxBuilderInfo builder = CreateBuilder(
                "default",
                "docker",
                ["linux/amd64", "linux/arm64"],
                isCurrent: true);

            BuildxBuildPreflightResult unknown = BuildxBuildPreflightAnalyzer.Analyze(request, [builder]);
            BuildxBuildPreflightResult supported = BuildxBuildPreflightAnalyzer.Analyze(
                request,
                [builder],
                new BuildxHostCapabilities(true, "io.containerd.snapshotter.v1"));
            BuildxBuildPreflightResult unsupported = BuildxBuildPreflightAnalyzer.Analyze(
                request,
                [builder],
                new BuildxHostCapabilities(false, "overlay2"));

            Assert.True(unknown.CanBuild, unknown.ErrorMessage);
            Assert.Contains(unknown.Warnings, warning => warning.Contains("다중 플랫폼", StringComparison.Ordinal));
            Assert.True(supported.CanBuild, supported.ErrorMessage);
            Assert.False(unsupported.CanBuild);
            Assert.Contains("containerd", unsupported.ErrorMessage, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("overlay2", unsupported.ErrorMessage, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void AnalyzeHandlesUnknownPlatformsAndEndpointWarningsWithoutBlockingBuild()
    {
        BuildxBuilderInfo unknownPlatforms = CreateBuilder(
            "default",
            "docker-container",
            [],
            isCurrent: true);
        BuildxBuilderInfo remote = CreateBuilder(
            "remote",
            "docker-container",
            ["linux/amd64"],
            nodes:
            [
                CreateNode(
                    "remote0",
                    "ssh://different.example",
                    ["linux/amd64"],
                    endpointMatch: BuildxEndpointMatch.DifferentConnection)
            ]);

        BuildxBuildPreflightResult local = BuildxBuildPreflightAnalyzer.Analyze(
            CreateRequest("default", ["local"]),
            [unknownPlatforms]);
        BuildxBuildPreflightResult explicitPlatform = BuildxBuildPreflightAnalyzer.Analyze(
            CreateRequest("default", ["linux/amd64"]),
            [unknownPlatforms]);
        BuildxBuildPreflightResult differentEndpoint = BuildxBuildPreflightAnalyzer.Analyze(
            CreateRequest("remote", ["linux/amd64"]),
            [unknownPlatforms, remote]);

        Assert.True(local.CanBuild, local.ErrorMessage);
        Assert.DoesNotContain(local.Warnings, warning => warning.Contains("플랫폼 정보", StringComparison.Ordinal));
        Assert.True(explicitPlatform.CanBuild, explicitPlatform.ErrorMessage);
        Assert.Contains(explicitPlatform.Warnings, warning => warning.Contains("플랫폼 정보", StringComparison.Ordinal));
        Assert.True(differentEndpoint.CanBuild, differentEndpoint.ErrorMessage);
        Assert.Contains(
            differentEndpoint.Warnings,
            warning => warning.Contains("다른 endpoint", StringComparison.Ordinal) &&
                       warning.Contains("ssh://different.example", StringComparison.Ordinal));
    }

    private static ImageBuildRequest CreateRequest(
        string builderName,
        IReadOnlyList<string> platforms,
        ImageBuildOutputType outputType = ImageBuildOutputType.Registry) =>
        new("registry.example.com/team/app:1", "C:\\source", "C:\\source\\Dockerfile", ImageBuildBackend.Buildx)
        {
            BuildxOptions = new BuildxImageBuildOptions(
                builderName,
                platforms,
                new Dictionary<string, string>(),
                string.Empty,
                Pull: false,
                NoCache: false,
                outputType,
                outputType is ImageBuildOutputType.OciArchive or ImageBuildOutputType.DockerArchive
                    ? "C:\\output\\app.tar"
                    : string.Empty)
        };

    private static BuildxBuilderInfo CreateBuilder(
        string name,
        string driver,
        IReadOnlyList<string> platforms,
        bool isCurrent = false,
        string status = "running",
        string error = "",
        IReadOnlyList<BuildxBuilderNodeInfo>? nodes = null) =>
        new(name, isCurrent, driver, status, "v0.13.2", platforms, error, nodes);

    private static BuildxBuilderNodeInfo CreateNode(
        string name,
        string endpoint,
        IReadOnlyList<string> platforms,
        string error = "",
        BuildxEndpointMatch endpointMatch = BuildxEndpointMatch.MatchesActiveConnection) =>
        new(name, endpoint, "running", "v0.13.2", platforms, error, endpointMatch);
}
