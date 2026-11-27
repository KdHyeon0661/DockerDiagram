using DockerDiagram.ApplicationServices;
using DockerDiagram.Models;

namespace DockerDiagram.Tests;

public sealed class SwarmReadinessPolicyTests
{
    [Fact]
    public void SchedulingReadinessRequiresKnownAvailableNodes()
    {
        {
            IReadOnlyList<SwarmReadinessCheck> checks = Evaluate(
                Manager("one", "leader", "27.5.1"),
                new DockerSwarmNode
                {
                    Id = "worker",
                    Name = "worker",
                    Hostname = "worker",
                    Role = "worker",
                    Availability = "pause",
                    Status = "ready",
                    EngineVersion = "27.5.1"
                });

            Assert.Contains(checks, check =>
                check.Name == "Scheduling" && check.Severity == SwarmReadinessSeverity.Warning);
        }

        {
            IReadOnlyList<SwarmReadinessCheck> checks = SwarmReadinessPolicy.Evaluate(
                engineReachable: true,
                new DockerCliProbeResult(true, "28.0.0", string.Empty),
                SwarmClusterState.Create("active", controlAvailable: true, nodeId: "manager"),
                Array.Empty<DockerSwarmNode>(),
                serviceCount: 0);

            Assert.Equal(
                SwarmReadinessSeverity.Warning,
                checks.Single(check => check.Name == "Engine versions").Severity);
            Assert.Equal(
                SwarmReadinessSeverity.Blocked,
                checks.Single(check => check.Name == "Scheduling").Severity);
        }
    }

    [Fact]
    public void QuorumRequiresAKnownReachableManagerMajority()
    {
        {
            SwarmClusterState cluster = SwarmClusterState.Create(
                "active",
                true,
                nodeId: "manager-one",
                nodeAddress: "10.0.0.10");
            IReadOnlyList<DockerSwarmNode> nodes = new[]
            {
                Manager("one", "leader", "27.5.1"),
                Manager("two", "reachable", "27.5.1"),
                Manager("three", "reachable", "27.5.1"),
                Worker("worker-one", "27.5.1")
            };

            var report = new SwarmReadinessReport(
                DateTimeOffset.Now,
                SwarmReadinessPolicy.Evaluate(
                    true,
                    new DockerCliProbeResult(true, "29.8.0", string.Empty),
                    cluster,
                    nodes,
                    serviceCount: 4));

            Assert.Equal(SwarmReadinessSeverity.Pass, report.OverallSeverity);
            Assert.Contains(report.Checks, check =>
                check.Name == "Quorum reachability" && check.Severity == SwarmReadinessSeverity.Pass);
            Assert.Contains(report.Checks, check =>
                check.Name == "Leader" && check.Severity == SwarmReadinessSeverity.Pass);
        }

        {
            SwarmClusterState cluster = SwarmClusterState.Create("active", true, nodeId: "one");
            var nodes = new[]
            {
                Manager("one", "leader", "27.5.1"),
                Manager("two", "unreachable", "27.5.1", status: "down"),
                Manager("three", "unreachable", "27.5.1", status: "down")
            };

            IReadOnlyList<SwarmReadinessCheck> checks = SwarmReadinessPolicy.Evaluate(
                true,
                new DockerCliProbeResult(true, "29.8.0", string.Empty),
                cluster,
                nodes,
                serviceCount: null,
                serviceQueryError: "control plane unavailable");

            Assert.Contains(checks, check =>
                check.Name == "Quorum reachability" && check.Severity == SwarmReadinessSeverity.Blocked);
        }

        {
            IReadOnlyList<SwarmReadinessCheck> checks = Evaluate(
                Manager("one", "leader", "27.5.1"),
                Manager("two", "unknown", "27.5.1"),
                Manager("three", string.Empty, "27.5.1"));

            Assert.Contains(checks, check =>
                check.Name == "Quorum reachability" && check.Severity == SwarmReadinessSeverity.Blocked);
        }
    }

    private static IReadOnlyList<SwarmReadinessCheck> Evaluate(params DockerSwarmNode[] nodes) =>
        SwarmReadinessPolicy.Evaluate(
            true,
            new DockerCliProbeResult(true, "29.8.0", string.Empty),
            SwarmClusterState.Create("active", true, nodeId: "one"),
            nodes,
            serviceCount: 0);

    [Fact]
    public void UnreachableEngineIsBlockedWithoutInventingClusterState()
    {
        IReadOnlyList<SwarmReadinessCheck> checks = SwarmReadinessPolicy.Evaluate(
            false,
            new DockerCliProbeResult(true, "29.8.0", string.Empty),
            null,
            null,
            null);

        Assert.Contains(checks, check =>
            check.Name == "Docker Engine" && check.Severity == SwarmReadinessSeverity.Blocked);
        Assert.DoesNotContain(checks, check => check.Name == "Manager count");
    }

    [Fact]
    public void DegradedCliVersionAndIngressConditionsRemainVisibleWarnings()
    {
        SwarmClusterState manager = SwarmClusterState.Create("active", true, nodeId: "one");
        SwarmClusterState worker = SwarmClusterState.Create("active", false, nodeId: "worker");

        IReadOnlyList<SwarmReadinessCheck> cliChecks = SwarmReadinessPolicy.Evaluate(
            true,
            new DockerCliProbeResult(false, string.Empty, "not found"),
            worker,
            null,
            null);
        IReadOnlyList<SwarmReadinessCheck> clusterChecks = SwarmReadinessPolicy.Evaluate(
            true,
            new DockerCliProbeResult(true, "29.8.0", string.Empty),
            manager,
            new[]
            {
                Manager("one", "leader", "27.5.1"),
                Worker("worker", "26.1.4")
            },
            serviceCount: 1,
            ingressNetworkAvailable: false);

        Assert.Contains(cliChecks, check =>
            check.Name == "Docker CLI" && check.Severity == SwarmReadinessSeverity.Warning);
        Assert.Contains(cliChecks, check =>
            check.Name == "Local role" && check.Severity == SwarmReadinessSeverity.Warning);
        Assert.Contains(clusterChecks, check =>
            check.Name == "Engine versions" && check.Severity == SwarmReadinessSeverity.Warning);
        Assert.Contains(clusterChecks, check =>
            check.Name == "Routing mesh ingress" && check.Severity == SwarmReadinessSeverity.Warning);
    }

    private static DockerSwarmNode Manager(
        string id,
        string managerStatus,
        string version,
        string status = "ready") => new()
    {
        Id = id,
        Name = id,
        Hostname = id,
        Role = "manager",
        Availability = "active",
        Status = status,
        ManagerStatus = managerStatus,
        EngineVersion = version
    };

    private static DockerSwarmNode Worker(string id, string version) => new()
    {
        Id = id,
        Name = id,
        Hostname = id,
        Role = "worker",
        Availability = "active",
        Status = "ready",
        EngineVersion = version
    };
}
