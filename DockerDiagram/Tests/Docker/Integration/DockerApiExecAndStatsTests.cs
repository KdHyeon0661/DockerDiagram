using DockerDiagram.Infrastructure;
using DockerDiagram.Models;
using Newtonsoft.Json.Linq;

namespace DockerDiagram.Tests;

public sealed class DockerApiExecAndStatsTests
{
    [Fact]
    public async Task ContainerExecUsesPlatformShellAndStopsIfCreationFails()
    {
        {
            await using var server = new ScriptedDockerApiServer(
                ScriptedDockerApiServer.Json("""{"Id":"container-1","Platform":"linux"}"""),
                ScriptedDockerApiServer.Json("""{"Id":"exec-1"}""", 201),
                ScriptedDockerApiServer.Json("""{"message":"hijacked stream requires a Docker transport"}""", 500));
            using var service = server.CreateService(RuntimeKind.DockerEngine);

            await Assert.ThrowsAsync<Docker.DotNet.DockerApiException>(() =>
                service.ExecuteCommandWithOutputAsync("container-1", "echo hello"));

            Assert.Equal(("GET", "/containers/container-1/json"), server.Requests[0].MethodAndTarget);
            Assert.Equal(("POST", "/containers/container-1/exec"), server.Requests[1].MethodAndTarget);
            JObject create = JObject.Parse(server.Requests[1].Body);
            Assert.Equal(ExpectedShellCommand, create["Cmd"]!.Values<string>());
            Assert.Equal(("POST", "/exec/exec-1/start"), server.Requests[2].MethodAndTarget);
        }

        {
            await using var server = new ScriptedDockerApiServer(
                ScriptedDockerApiServer.Json("""{"Id":"container-1","Platform":"linux"}"""),
                ScriptedDockerApiServer.Json("""{"message":"exec create failed"}""", 500));
            using var service = server.CreateService(RuntimeKind.DockerEngine);

            await Assert.ThrowsAsync<Docker.DotNet.DockerApiException>(() =>
                service.ExecuteCommandWithOutputAsync("container-1", "echo hello"));

            Assert.Equal(2, server.Requests.Count);
            Assert.Equal(("GET", "/containers/container-1/json"), server.Requests[0].MethodAndTarget);
            Assert.Equal(("POST", "/containers/container-1/exec"), server.Requests[1].MethodAndTarget);
        }
    }

    private static readonly string[] ExpectedShellCommand = new[] { "/bin/sh", "-c", "echo hello" };

    [Fact]
    public async Task ContainerStatsMapsCpuDeltaAndMemoryBytes()
    {
        await using var server = new ScriptedDockerApiServer(
            ScriptedDockerApiServer.Json("""
                {
                  "cpu_stats":{
                    "cpu_usage":{"total_usage":300},
                    "system_cpu_usage":2000,
                    "online_cpus":4
                  },
                  "precpu_stats":{
                    "cpu_usage":{"total_usage":100},
                    "system_cpu_usage":1000,
                    "online_cpus":4
                  },
                  "memory_stats":{"usage":134217728,"limit":536870912}
                }
                """));
        using var service = server.CreateService(RuntimeKind.DockerEngine);

        ContainerStats stats = await service.GetContainerStatsAsync("container-1");

        Assert.Equal(80.0, stats.CpuPercentage, precision: 5);
        Assert.Equal(128.0, stats.MemoryUsedMB, precision: 5);
        Assert.Equal(512.0, stats.MemoryLimitMB, precision: 5);
        Assert.StartsWith("/containers/container-1/stats", server.Requests[0].Target, StringComparison.Ordinal);
        Assert.Contains("stream=0", server.Requests[0].Target, StringComparison.OrdinalIgnoreCase);
    }
}
