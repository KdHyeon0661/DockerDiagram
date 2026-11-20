using Docker.DotNet.Models;
using DockerDiagram.Infrastructure;
using DockerDiagram.Models;

namespace DockerDiagram.Tests;

public sealed class DockerApiExtendedOperationsTests
{
    [Fact]
    public async Task PullWithProgressForwardsProgressObjectAndDefaultsBlankTag()
    {
        await using var server = new ScriptedDockerApiServer(
            new ScriptedDockerApiServer.Response(
                200,
                "{\"status\":\"Pull complete\",\"id\":\"layer-1\",\"progressDetail\":{\"current\":10,\"total\":10}}\n",
                "application/json"));
        using var service = CreateService(server);
        var messages = new List<JSONMessage>();

        await service.PullImageWithProgressAsync(
            "example/api", " ", new SynchronousProgress<JSONMessage>(messages.Add));

        JSONMessage message = Assert.Single(messages);
        Assert.Equal("Pull complete", message.Status);
        Assert.Equal("layer-1", message.ID);
        Assert.StartsWith("/images/create", server.Requests[0].Target, StringComparison.Ordinal);
        Assert.Contains("fromImage=example%2Fapi", server.Requests[0].Target, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("tag=latest", server.Requests[0].Target, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class SynchronousProgress<T>(Action<T> callback) : IProgress<T>
    {
        public void Report(T value) => callback(value);
    }


    private static readonly string[] ExpectedEnvironment = new[] { "MODE=production" };
    private static readonly string[] ExpectedExposedPorts = new[] { "8080/tcp" };
    private static readonly string[] ExpectedVolumes = new[] { "/data" };
    private static readonly string[] ExpectedEntrypoint = new[] { "dotnet" };
    private static readonly string[] ExpectedCommand = new[] { "Api.dll" };

    [Fact]
    public async Task PullAndPushImageForwardTagAndRegistryAuthentication()
    {
        const string progress = "{\"status\":\"done\"}\n";
        await using var server = new ScriptedDockerApiServer(
            new ScriptedDockerApiServer.Response(200, progress, "application/json"),
            new ScriptedDockerApiServer.Response(200, progress, "application/json"));
        using var service = CreateService(server);

        await service.PullImageAsync("private/api", "2", "user", "password", "registry.example");
        await service.PushImageAsync("private/api", "2", "user", "password", "registry.example");

        ScriptedDockerApiServer.Request pull = server.Requests[0];
        Assert.Equal("POST", pull.Method);
        Assert.StartsWith("/images/create", pull.Target, StringComparison.Ordinal);
        Assert.Contains("fromImage=private%2Fapi", pull.Target, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("tag=2", pull.Target, StringComparison.OrdinalIgnoreCase);
        Assert.True(pull.Headers.ContainsKey("X-Registry-Auth"));
        Assert.DoesNotContain("password", pull.Headers["X-Registry-Auth"], StringComparison.Ordinal);

        ScriptedDockerApiServer.Request push = server.Requests[1];
        Assert.Equal("POST", push.Method);
        Assert.Contains("/images/private/api/push", Uri.UnescapeDataString(push.Target), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("tag=2", push.Target, StringComparison.OrdinalIgnoreCase);
        Assert.True(push.Headers.ContainsKey("X-Registry-Auth"));
    }

    [Fact]
    public async Task EngineMetadataMapsRuntimeConfigurationWithoutRegistryFallback()
    {
        await using var server = new ScriptedDockerApiServer(
            ScriptedDockerApiServer.Json("""
                {
                  "Id":"sha256:image-1",
                  "Config":{
                    "Env":["MODE=production"],
                    "ExposedPorts":{"8080/tcp":{}},
                    "Volumes":{"/data":{}},
                    "Entrypoint":["dotnet"],
                    "Cmd":["Api.dll"]
                  }
                }
                """));
        using var service = CreateService(server);

        ContainerImageMetadata metadata = Assert.IsType<ContainerImageMetadata>(
            await service.GetImageMetadataAsync("example/api:2"));

        Assert.Equal("Docker Engine", metadata.Source);
        Assert.Equal(ExpectedEnvironment, metadata.Environment);
        Assert.Equal(ExpectedExposedPorts, metadata.ExposedPorts);
        Assert.Equal(ExpectedVolumes, metadata.Volumes);
        Assert.Equal(ExpectedEntrypoint, metadata.Entrypoint);
        Assert.Equal(ExpectedCommand, metadata.Command);
    }

    private static DockerApiService CreateService(ScriptedDockerApiServer server) =>
        new(new ConnectionProfile
        {
            Type = EndpointType.DockerContext,
            RuntimeKind = RuntimeKind.DockerEngine,
            DockerEndpoint = server.DockerEndpoint.ToString()
        });

    private static (string Method, string Target) RequestIdentity(ScriptedDockerApiServer.Request request) =>
        (request.Method, request.Target);
}
