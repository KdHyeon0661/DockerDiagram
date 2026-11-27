using DockerDiagram.ApplicationServices;
using DockerDiagram.Models;

namespace DockerDiagram.Tests;

public sealed class SwarmServiceNodeProjectionTests
{

    private static readonly string[] InitialSummaryReplicatedWithPortsIncludesReplicaAndPortDataExpectedValues = new[] { "8080->80/tcp (ingress)" };

    [Fact]
    public void InitialSummaryReflectsReplicatedAndGlobalModes()
    {
        {
            var spec = new SwarmServiceSpecOptions
            {
                Name = "web",
                Image = "nginx",
                Replicas = 3,
                PublishedPorts = new[]
                {
                    new SwarmPublishedPortOptions(80, 8080, SwarmPortProtocol.Tcp, SwarmPublishMode.Ingress)
                }
            };

            Assert.Equal("0/3 · 8080->80/tcp (ingress)", SwarmServiceNodeProjection.InitialSummary(spec));
            Assert.Equal(InitialSummaryReplicatedWithPortsIncludesReplicaAndPortDataExpectedValues, SwarmServiceNodeProjection.PortBindings(spec));
        }

        {
            var spec = new SwarmServiceSpecOptions
            {
                Name = "agent",
                Image = "example/agent",
                Mode = SwarmServiceModeKind.Global,
                Replicas = null
            };

            Assert.Equal("global", SwarmServiceNodeProjection.ModeText(spec));
            Assert.Equal("global / 0 running", SwarmServiceNodeProjection.InitialSummary(spec));
        }
    }

    [Fact]
    public void RestartTextUsesDockerNames()
    {
        (SwarmRestartCondition condition, string expected)[] cases =
        [
            (SwarmRestartCondition.None, "none"),
            (SwarmRestartCondition.OnFailure, "on-failure"),
            (SwarmRestartCondition.Any, "any")
        ];

        Assert.All(cases, testCase =>
        {
            var (condition, expected) = testCase;
            Assert.Equal(expected, SwarmServiceNodeProjection.RestartText(new SwarmRestartPolicyOptions { Condition = condition }));
        });
    }
}
