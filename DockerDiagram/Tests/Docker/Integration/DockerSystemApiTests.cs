using DockerDiagram.Infrastructure;
using DockerDiagram.Models;

namespace DockerDiagram.Tests;

public sealed class DockerSystemApiTests
{
    [Fact]
    public async Task SystemPruneUsesDockerResourceEndpointsAndAggregatesResults()
    {
        await using var server = new ScriptedDockerApiServer(
            ScriptedDockerApiServer.Json("""
                {
                  "ContainersDeleted": ["old-container"],
                  "SpaceReclaimed": 1024
                }
                """),
            ScriptedDockerApiServer.Json("""
                {
                  "NetworksDeleted": ["old-network"],
                  "SpaceReclaimed": 0
                }
                """),
            ScriptedDockerApiServer.Json("""
                {
                  "ImagesDeleted": [{"Untagged":"example/api:old"}],
                  "SpaceReclaimed": 2048
                }
                """),
            ScriptedDockerApiServer.Json("""
                {
                  "CachesDeleted": ["build-cache-1"],
                  "SpaceReclaimed": 512
                }
                """),
            ScriptedDockerApiServer.Json("""
                {
                  "VolumesDeleted": ["old-volume"],
                  "SpaceReclaimed": 4096
                }
                """));
        using var service = server.CreateService(RuntimeKind.DockerEngine);

        DockerPruneResult result = await service.PruneAsync(new DockerPruneOptions
        {
            Target = DockerPruneTarget.System,
            AllImages = true,
            IncludeVolumes = true
        });

        Assert.Collection(
            server.Requests,
            request => Assert.Equal(("POST", "/containers/prune"), request.MethodAndTarget),
            request => Assert.Equal(("POST", "/networks/prune"), request.MethodAndTarget),
            request =>
            {
                Assert.Equal("POST", request.Method);
                Assert.StartsWith("/images/prune?", request.Target, StringComparison.Ordinal);
                Assert.Contains("dangling", Uri.UnescapeDataString(request.Target), StringComparison.Ordinal);
                Assert.Contains("false", Uri.UnescapeDataString(request.Target), StringComparison.Ordinal);
            },
            request => Assert.Equal(("POST", "/build/prune?all=1"), request.MethodAndTarget),
            request => Assert.Equal(("POST", "/volumes/prune"), request.MethodAndTarget));
        Assert.Equal(7680, result.SpaceReclaimed);
        Assert.Equal("old-container", Assert.Single(result.ContainersDeleted));
        Assert.Equal("old-network", Assert.Single(result.NetworksDeleted));
        Assert.Equal("example/api:old", Assert.Single(result.ImagesDeleted).Untagged);
        Assert.Equal("build-cache-1", Assert.Single(result.BuildCacheDeleted));
        Assert.Equal("old-volume", Assert.Single(result.VolumesDeleted));
    }

    [Fact]
    public async Task AllResourcesPruneChecksSafetyBeforeRemovingContainersAndVolumes()
    {
        {
            await using var server = new ScriptedDockerApiServer(
                ScriptedDockerApiServer.Json("""
                    [{
                      "Id": "container-1",
                      "Names": ["/web"],
                      "Image": "nginx:latest",
                      "State": "running",
                      "Labels": {}
                    }]
                    """),
                ScriptedDockerApiServer.Empty(204),
                ScriptedDockerApiServer.Json("{\"ContainersDeleted\":[\"container-1\"],\"SpaceReclaimed\":1024}"),
                ScriptedDockerApiServer.Json("{\"NetworksDeleted\":[\"app-network\"],\"SpaceReclaimed\":0}"),
                ScriptedDockerApiServer.Json("{\"ImagesDeleted\":[{\"Deleted\":\"sha256:image-1\"}],\"SpaceReclaimed\":2048}"),
                ScriptedDockerApiServer.Json("{\"CachesDeleted\":[\"cache-1\"],\"SpaceReclaimed\":512}"),
                ScriptedDockerApiServer.Json("{\"VolumesDeleted\":[\"anonymous-volume\"],\"SpaceReclaimed\":4096}"),
                ScriptedDockerApiServer.Json("""
                    {
                      "Volumes": [{"Name":"named-data","Driver":"local","Labels":{}}],
                      "Warnings": []
                    }
                    """),
                ScriptedDockerApiServer.Empty(204));
            using var service = server.CreateService(RuntimeKind.DockerEngine);

            DockerPruneResult result = await service.PruneAsync(new DockerPruneOptions
            {
                Target = DockerPruneTarget.AllResources
            });

            Assert.Collection(
                server.Requests,
                request =>
                {
                    Assert.Equal("GET", request.Method);
                    Assert.StartsWith("/containers/json", request.Target, StringComparison.Ordinal);
                    Assert.Contains("all=1", request.Target, StringComparison.OrdinalIgnoreCase);
                },
                request =>
                {
                    Assert.Equal("POST", request.Method);
                    Assert.StartsWith("/containers/container-1/stop", request.Target, StringComparison.Ordinal);
                },
                request => Assert.Equal(("POST", "/containers/prune"), request.MethodAndTarget),
                request => Assert.Equal(("POST", "/networks/prune"), request.MethodAndTarget),
                request =>
                {
                    Assert.Equal("POST", request.Method);
                    Assert.StartsWith("/images/prune?", request.Target, StringComparison.Ordinal);
                    Assert.Contains("false", Uri.UnescapeDataString(request.Target), StringComparison.Ordinal);
                },
                request => Assert.Equal(("POST", "/build/prune?all=1"), request.MethodAndTarget),
                request => Assert.Equal(("POST", "/volumes/prune"), request.MethodAndTarget),
                request => Assert.Equal(("GET", "/volumes"), request.MethodAndTarget),
                request =>
                {
                    Assert.Equal("DELETE", request.Method);
                    Assert.StartsWith("/volumes/named-data", request.Target, StringComparison.Ordinal);
                    Assert.Contains("force=false", request.Target, StringComparison.OrdinalIgnoreCase);
                });
            Assert.Contains("container-1", result.ContainersDeleted);
            Assert.Contains("anonymous-volume", result.VolumesDeleted);
            Assert.Contains("named-data", result.VolumesDeleted);
        }

        {
            await using var server = new ScriptedDockerApiServer(
                ScriptedDockerApiServer.Json("""
                    [{
                      "Id": "task-container",
                      "Names": ["/service.1.task"],
                      "Image": "example/api:latest",
                      "State": "running",
                      "Labels": {"com.docker.swarm.task.id":"task-1"}
                    }]
                    """));
            using var service = server.CreateService(RuntimeKind.DockerEngine);

            InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                service.PruneAsync(new DockerPruneOptions { Target = DockerPruneTarget.AllResources }));

            Assert.Contains("Swarm", error.Message, StringComparison.Ordinal);
            Assert.Single(server.Requests);
            Assert.Equal("GET", server.Requests[0].Method);
        }

        {
            await using var server = new ScriptedDockerApiServer(
                ScriptedDockerApiServer.Json("""
                    [{
                      "Id": "stuck-container",
                      "Names": ["/stuck"],
                      "Image": "example/stuck:latest",
                      "State": "running",
                      "Labels": {}
                    }]
                    """),
                ScriptedDockerApiServer.Json("{\"message\":\"stop failed\"}", 500),
                ScriptedDockerApiServer.Empty(204),
                ScriptedDockerApiServer.Json("{\"ContainersDeleted\":[],\"SpaceReclaimed\":0}"),
                ScriptedDockerApiServer.Json("{\"NetworksDeleted\":[],\"SpaceReclaimed\":0}"),
                ScriptedDockerApiServer.Json("{\"ImagesDeleted\":[],\"SpaceReclaimed\":0}"),
                ScriptedDockerApiServer.Json("{\"CachesDeleted\":[],\"SpaceReclaimed\":0}"),
                ScriptedDockerApiServer.Json("{\"VolumesDeleted\":[],\"SpaceReclaimed\":0}"),
                ScriptedDockerApiServer.Json("{\"Volumes\":[],\"Warnings\":[]}"));
            using var service = server.CreateService(RuntimeKind.DockerEngine);

            DockerPruneResult result = await service.PruneAsync(new DockerPruneOptions
            {
                Target = DockerPruneTarget.AllResources
            });

            Assert.Equal("DELETE", server.Requests[2].Method);
            Assert.StartsWith("/containers/stuck-container", server.Requests[2].Target, StringComparison.Ordinal);
            Assert.Contains("force=1", server.Requests[2].Target, StringComparison.OrdinalIgnoreCase);
            Assert.Equal("stuck-container", Assert.Single(result.ContainersDeleted));
        }
    }
}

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
        using var service = server.CreateService(RuntimeKind.DockerEngine);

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
        Assert.Equal(("GET", "/system/df"), Assert.Single(server.Requests).MethodAndTarget);
    }
}
