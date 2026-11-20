using DockerDiagram.Infrastructure;
using DockerDiagram.Models;
using Newtonsoft.Json.Linq;

namespace DockerDiagram.Tests;

public sealed class DockerApiResourceMutationTests
{

    private static readonly string[] ExpectedNetworkAliases = new[] { "api" };

    [Fact]
    public async Task VolumeCreateAndRemoveForwardIdentityDriverLabelsAndForce()
    {
        await using var server = new ScriptedDockerApiServer(
            ScriptedDockerApiServer.Json("{\"Name\":\"physical-data\",\"Driver\":\"local\"}", 201),
            ScriptedDockerApiServer.Empty(204));
        using var service = CreateService(server);

        await service.CreateVolumeAsync(new VolumeCreateOptions
        {
            Name = "diagram-data",
            DockerVolumeName = "physical-data",
            Driver = "local",
            Labels = new Dictionary<string, string> { ["owner"] = "diagram" },
            DriverOptions = new Dictionary<string, string> { ["type"] = "none" }
        });
        await service.RemoveVolumeAsync("physical-data", force: true);

        Assert.Equal(("POST", "/volumes/create"), RequestIdentity(server.Requests[0]));
        JObject create = JObject.Parse(server.Requests[0].Body);
        Assert.Equal("physical-data", create.Value<string>("Name"));
        Assert.Equal("local", create.Value<string>("Driver"));
        Assert.Equal("diagram", create["Labels"]!.Value<string>("owner"));
        Assert.Equal("none", create["DriverOpts"]!.Value<string>("type"));
        Assert.Equal("DELETE", server.Requests[1].Method);
        Assert.StartsWith("/volumes/physical-data", server.Requests[1].Target, StringComparison.Ordinal);
        Assert.Contains("force=true", server.Requests[1].Target, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task NetworkLifecyclePreservesIpamAndEndpointOptions()
    {
        await using var server = new ScriptedDockerApiServer(
            ScriptedDockerApiServer.Json("{\"Id\":\"network-1\",\"Warning\":\"\"}", 201),
            ScriptedDockerApiServer.Empty(),
            ScriptedDockerApiServer.Empty(),
            ScriptedDockerApiServer.Json("{\"Id\":\"network-1\",\"Name\":\"backend\",\"Ingress\":false}"),
            ScriptedDockerApiServer.Empty(204));
        using var service = CreateService(server);

        string networkId = await service.CreateNetworkAsync(new NetworkCreateOptions
        {
            Name = "backend",
            Driver = "bridge",
            Internal = true,
            Attachable = true,
            Subnet = "10.20.0.0/16",
            Gateway = "10.20.0.1",
            Labels = new Dictionary<string, string> { ["owner"] = "diagram" }
        });
        await service.ConnectNetworkAsync(networkId, "container-1", new ContainerNetworkOptions
        {
            StaticIPv4 = "10.20.0.10",
            Aliases = new List<string> { " api ", string.Empty }
        });
        await service.DisconnectNetworkAsync(networkId, "container-1");
        await service.RemoveNetworkAsync(networkId);

        Assert.Equal("network-1", networkId);
        JObject create = JObject.Parse(server.Requests[0].Body);
        Assert.Equal("backend", create.Value<string>("Name"));
        Assert.True(create.Value<bool>("Internal"));
        Assert.Equal("10.20.0.0/16", create["IPAM"]!["Config"]![0]!.Value<string>("Subnet"));

        JObject connect = JObject.Parse(server.Requests[1].Body);
        Assert.Equal("container-1", connect.Value<string>("Container"));
        Assert.Equal("10.20.0.10", connect["EndpointConfig"]!["IPAMConfig"]!.Value<string>("IPv4Address"));
        Assert.Equal(ExpectedNetworkAliases, connect["EndpointConfig"]!["Aliases"]!.Values<string>());

        JObject disconnect = JObject.Parse(server.Requests[2].Body);
        Assert.True(disconnect.Value<bool>("Force"));
        Assert.Equal("GET", server.Requests[3].Method);
        Assert.Equal("/networks/network-1", server.Requests[3].Target);
        Assert.Equal("DELETE", server.Requests[4].Method);
        Assert.Equal("/networks/network-1", server.Requests[4].Target);
    }

    [Fact]
    public async Task ImageTagAndDeleteForwardRepositoryTagAndForce()
    {
        await using var server = new ScriptedDockerApiServer(
            ScriptedDockerApiServer.Empty(201),
            ScriptedDockerApiServer.Json("[]"));
        using var service = CreateService(server);

        await service.TagImageAsync("sha256:source", "example/api", "2", force: true);
        await service.DeleteImageAsync("sha256:source", force: true);

        Assert.Equal("POST", server.Requests[0].Method);
        Assert.StartsWith("/images/sha256:source/tag", server.Requests[0].Target, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("repo=example%2Fapi", server.Requests[0].Target, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("tag=2", server.Requests[0].Target, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("DELETE", server.Requests[1].Method);
        Assert.StartsWith("/images/sha256:source", server.Requests[1].Target, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("force=1", server.Requests[1].Target, StringComparison.OrdinalIgnoreCase);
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
