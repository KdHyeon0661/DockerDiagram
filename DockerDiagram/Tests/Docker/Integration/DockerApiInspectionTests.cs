using DockerDiagram.Infrastructure;
using DockerDiagram.Models;

namespace DockerDiagram.Tests;

public sealed class DockerApiInspectionTests
{

    [Fact]
    public async Task ResourceInspectUsesIdentityAndMapsDockerResponses()
    {
        await using var server = new ScriptedDockerApiServer(
            ScriptedDockerApiServer.Json("""
                {
                  "Id":"container-1",
                  "Name":"/web",
                  "Config":{"Image":"nginx:1.27"}
                }
                """),
            ScriptedDockerApiServer.Json("""
                {
                  "Name":"data",
                  "Driver":"local",
                  "Mountpoint":"/var/lib/docker/volumes/data/_data",
                  "Labels":{"owner":"diagram"}
                }
                """),
            ScriptedDockerApiServer.Json("""
                {
                  "Id":"network-1",
                  "Name":"backend",
                  "Driver":"bridge",
                  "Scope":"local",
                  "IPAM":{"Driver":"default","Config":[]}
                }
                """));
        using var service = CreateService(server);

        var container = await service.InspectContainerAsync("container-1");
        var volume = await service.InspectVolumeAsync("data");
        var network = await service.InspectNetworkAsync("network-1");

        Assert.Equal("container-1", container.ID);
        Assert.Equal("/web", container.Name);
        Assert.Equal("data", volume.Name);
        Assert.Equal("local", volume.Driver);
        Assert.Equal("network-1", network.ID);
        Assert.Equal("backend", network.Name);
        Assert.Equal(
            new[]
            {
                ("GET", "/containers/container-1/json"),
                ("GET", "/volumes/data"),
                ("GET", "/networks/network-1")
            },
            server.Requests.Select(RequestIdentity));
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
