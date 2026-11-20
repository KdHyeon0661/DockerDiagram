using DockerDiagram.Infrastructure;
using DockerDiagram.Models;

namespace DockerDiagram.Tests;

public sealed class DockerSystemDiskUsageTests
{
    [Fact]
    public async Task DiskUsageUsesSystemDfAndCachesResult()
    {
        await using var server = new ScriptedDockerApiServer(
            ScriptedDockerApiServer.Json("""
                {
                  "LayersSize":12288,
                  "Images":[
                    {
                      "Id":"sha256:image",
                      "ParentId":"",
                      "RepoTags":["example/api:2"],
                      "RepoDigests":[],
                      "Created":1710000000,
                      "Size":2048,
                      "SharedSize":512,
                      "VirtualSize":2560,
                      "Containers":1
                    }
                  ],
                  "Containers":[
                    {
                      "Id":"container-1",
                      "Names":["/web"],
                      "Image":"example/api:2",
                      "State":"running",
                      "SizeRw":1024,
                      "SizeRootFs":4096
                    }
                  ],
                  "Volumes":[
                    {
                      "Name":"data",
                      "Driver":"local",
                      "Mountpoint":"/var/lib/docker/volumes/data",
                      "UsageData":{"Size":8192,"RefCount":1}
                    }
                  ],
                  "BuildCache":[]
                }
                """));
        using var service = CreateService(server);

        SystemDiskUsage first = await service.GetSystemDiskUsageAsync();
        SystemDiskUsage second = await service.GetSystemDiskUsageAsync();

        Assert.Same(first, second);
        Assert.Equal(2048, first.ImagesSize);
        Assert.Equal(1024, first.ContainersSize);
        Assert.Equal(8192, first.VolumesSize);
        Assert.Equal("web", Assert.Single(first.Containers).Name);
        Assert.Equal("example/api:2", Assert.Single(first.Images).Repository);
        Assert.Equal("data", Assert.Single(first.Volumes).Name);
        Assert.Equal(12288, first.LayersSize);
        Assert.True(first.HasLayersSize);
        Assert.True(first.HasBuildCacheData);
        Assert.Equal(("GET", "/system/df"), RequestIdentity(Assert.Single(server.Requests)));
    }

    private static (string Method, string Target) RequestIdentity(ScriptedDockerApiServer.Request request) =>
        (request.Method, request.Target);

    private static DockerApiService CreateService(ScriptedDockerApiServer server) =>
        new(new ConnectionProfile
        {
            Type = EndpointType.DockerContext,
            RuntimeKind = RuntimeKind.DockerEngine,
            DockerEndpoint = server.DockerEndpoint.ToString()
        });
}
