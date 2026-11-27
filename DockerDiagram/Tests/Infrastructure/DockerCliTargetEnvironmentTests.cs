using DockerDiagram.Infrastructure;
using DockerDiagram.Models;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace DockerDiagram.Tests;

public sealed class DockerCliTargetEnvironmentTests
{
    [Fact]
    public void ApplyUsesOnlyTheSelectedDockerConnectionTarget()
    {
        {
            var local = new ProcessStartInfo();
            local.Environment["DOCKER_CONTEXT"] = "production";
            local.Environment["DOCKER_HOST"] = "tcp://wrong-cluster:2375";
            DockerCliTargetEnvironment.Apply(
                local,
                new ConnectionProfile { Type = EndpointType.Local });

            Assert.False(local.Environment.ContainsKey("DOCKER_CONTEXT"));
            Assert.Equal(
                RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
                    ? "npipe:////./pipe/docker_engine"
                    : "unix:///var/run/docker.sock",
                local.Environment["DOCKER_HOST"]);

            var tunnel = new ProcessStartInfo();
            tunnel.Environment["DOCKER_CONTEXT"] = "production";
            DockerCliTargetEnvironment.Apply(
                tunnel,
                new ConnectionProfile
                {
                    Type = EndpointType.SshRemote,
                    LocalTunnelPort = 42376
                });
            Assert.False(tunnel.Environment.ContainsKey("DOCKER_CONTEXT"));
            Assert.Equal("tcp://127.0.0.1:42376", tunnel.Environment["DOCKER_HOST"]);

            var endpoint = new ProcessStartInfo();
            endpoint.Environment["DOCKER_CONTEXT"] = "stale";
            DockerCliTargetEnvironment.Apply(
                endpoint,
                new ConnectionProfile
                {
                    Type = EndpointType.DockerContext,
                    DockerEndpoint = "tcp://manager.example:2376"
                });
            Assert.False(endpoint.Environment.ContainsKey("DOCKER_CONTEXT"));
            Assert.Equal("tcp://manager.example:2376", endpoint.Environment["DOCKER_HOST"]);
        }

        {
            var startInfo = new ProcessStartInfo();
            startInfo.Environment["DOCKER_HOST"] = "tcp://wrong-cluster:2375";
            startInfo.Environment["DOCKER_TLS_VERIFY"] = "1";

            DockerCliTargetEnvironment.Apply(
                startInfo,
                new ConnectionProfile
                {
                    Type = EndpointType.DockerContext,
                    DockerContextName = "production",
                    DockerEndpoint = "tcp://manager.example:2376",
                    DockerTlsEnabled = true
                });

            Assert.Equal("production", startInfo.Environment["DOCKER_CONTEXT"]);
            Assert.False(startInfo.Environment.ContainsKey("DOCKER_HOST"));
            Assert.False(startInfo.Environment.ContainsKey("DOCKER_TLS_VERIFY"));
        }
    }

}
