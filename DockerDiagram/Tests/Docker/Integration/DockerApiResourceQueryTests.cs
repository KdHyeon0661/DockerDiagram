using DockerDiagram.Common;
using DockerDiagram.Infrastructure;
using DockerDiagram.Models;

namespace DockerDiagram.Tests;

public sealed class DockerApiResourceQueryTests
{
    [Fact]
    public async Task ContainerAndImageQueriesMapRuntimeIdentityAndTagRows()
    {
        await using var server = new ScriptedDockerApiServer(
            ScriptedDockerApiServer.Json("""
                [
                  {
                    "Id":"container-1",
                    "Names":["/web-1"],
                    "Image":"nginx:1.27",
                    "State":"running",
                    "Status":"Up 5 minutes",
                    "Ports":[{"IP":"0.0.0.0","PrivatePort":80,"PublicPort":8080,"Type":"tcp"}],
                    "Mounts":[{"Type":"volume","Name":"demo_data","Source":"/var/lib/docker/volumes/demo_data/_data","Destination":"/data","RW":false}],
                    "NetworkSettings":{"Networks":{"demo_backend":{"NetworkID":"network-1"}}},
                    "Labels":{
                      "com.docker.compose.project":"demo",
                      "com.docker.compose.service":"web",
                      "com.docker.compose.container-number":"2"
                    }
                  }
                ]
                """),
            ScriptedDockerApiServer.Json("""
                [
                  {"Id":"sha256:tagged","RepoTags":["registry.example:5000/team/api:2","team/api:latest"],"Size":2048},
                  {"Id":"sha256:dangling","RepoTags":[],"Size":1024}
                ]
                """));
        using var service = server.CreateService(RuntimeKind.DockerEngine);

        DockerContainer container = Assert.Single(await service.GetContainersAsync());
        List<DockerImage> images = await service.GetImagesAsync();

        Assert.Equal("container-1", container.Id);
        Assert.Equal("web-1", container.Name);
        Assert.Equal("0.0.0.0:8080->80/tcp", container.Ports);
        Assert.Equal(StatusColors.Running, container.StateColor);
        Assert.Equal("demo", container.ComposeProjectName);
        Assert.Equal("web", container.ComposeServiceName);
        Assert.Equal(2, container.ComposeContainerNumber);
        ContainerMountSpec mount = Assert.Single(container.ObservedMounts!);
        Assert.Equal(("demo_data", "/data", true), (mount.Source, mount.Target, mount.ReadOnly));
        Assert.Equal(new DockerNetworkAttachment("network-1", "demo_backend"), Assert.Single(container.ObservedNetworks!));
        Assert.Equal(3, images.Count);
        Assert.Contains(images, image =>
            image.Repository == "registry.example:5000/team/api" && image.Tag == "2");
        Assert.Contains(images, image =>
            image.Id == "sha256:dangling" &&
            image.Repository == "<none>" &&
            image.Tag == "<none>");
        Assert.StartsWith("/containers/json", server.Requests[0].Target, StringComparison.Ordinal);
        Assert.StartsWith("/images/json", server.Requests[1].Target, StringComparison.Ordinal);
    }

    [Fact]
    public async Task VolumeAndNetworkQueriesMapComposeAndTemplateOwnership()
    {
        await using var server = new ScriptedDockerApiServer(
            ScriptedDockerApiServer.Json("""
                {
                  "Volumes":[
                    {
                      "Name":"demo_data",
                      "Driver":"local",
                      "Labels":{
                        "com.docker.compose.project":"demo",
                        "com.docker.compose.volume":"data"
                      }
                    },
                    {
                      "Name":"template-cache",
                      "Driver":"local",
                      "Labels":{
                        "com.dockerdiagram.project":"template-one",
                        "com.dockerdiagram.resource":"cache"
                      }
                    }
                  ],
                  "Warnings":[]
                }
                """),
            ScriptedDockerApiServer.Json("""
                [
                  {
                    "Id":"network-1",
                    "Name":"demo_backend",
                    "Driver":"bridge",
                    "Scope":"local",
                    "Labels":{
                      "com.docker.compose.project":"demo",
                      "com.docker.compose.network":"backend"
                    }
                  }
                ]
                """));
        using var service = server.CreateService(RuntimeKind.DockerEngine);

        List<DockerVolume> volumes = await service.GetVolumesAsync();
        DockerNetworkGroup network = Assert.Single(await service.GetNetworksAsync());

        Assert.Contains(volumes, volume =>
            volume.Name == "demo_data" &&
            volume.ComposeProjectName == "demo" &&
            volume.ComposeResourceName == "data" &&
            volume.ProjectSource == "Compose");
        Assert.Contains(volumes, volume =>
            volume.Name == "template-cache" &&
            volume.ComposeProjectName == "template-one" &&
            volume.ComposeResourceName == "cache" &&
            volume.ProjectSource == "Template");
        Assert.Equal("network-1", network.Id);
        Assert.Equal("bridge", network.Driver);
        Assert.Equal("local", network.Scope);
        Assert.Equal("demo", network.ComposeProjectName);
        Assert.Equal("backend", network.ComposeResourceName);
        Assert.Equal(("GET", "/volumes"), server.Requests[0].MethodAndTarget);
        Assert.Equal(("GET", "/networks"), server.Requests[1].MethodAndTarget);
    }
}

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
        using var service = server.CreateService(RuntimeKind.DockerEngine);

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
            server.Requests.Select(request => request.MethodAndTarget));
    }
}
