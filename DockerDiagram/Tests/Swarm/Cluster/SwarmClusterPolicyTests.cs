using DockerDiagram.ApplicationServices;
using DockerDiagram.Diagram;
using DockerDiagram.Infrastructure;
using DockerDiagram.Models;

namespace DockerDiagram.Tests;

public sealed class SwarmClusterPolicyTests
{
    [Fact]
    public void ClusterStateAndJoinVerificationNormalizeDockerMembershipIdentity()
    {
        ClusterStateMapsDockerMembershipAndPreservesErrors();
        JoinVerificationPrefersNodeIdThenNormalizedAdvertiseAddress();
    }

    private static void ClusterStateMapsDockerMembershipAndPreservesErrors()
    {
        Assert.Equal(
            SwarmMembershipState.Inactive,
            SwarmClusterState.Create("inactive", false).Membership);
        Assert.Equal(
            SwarmMembershipState.Pending,
            SwarmClusterState.Create("pending", false).Membership);
        Assert.Equal(
            SwarmMembershipState.Manager,
            SwarmClusterState.Create("active", true).Membership);
        Assert.Equal(
            SwarmMembershipState.Worker,
            SwarmClusterState.Create("active", false).Membership);
        Assert.Equal(
            SwarmMembershipState.Locked,
            SwarmClusterState.Create("locked", false).Membership);
        Assert.Equal(
            SwarmMembershipState.Unknown,
            SwarmClusterState.Create("unexpected", false).Membership);

        SwarmClusterState failed = SwarmClusterState.Create(
            null,
            false,
            errorMessage: "daemon unavailable");
        Assert.Equal(SwarmMembershipState.Error, failed.Membership);
        Assert.Equal("daemon unavailable", failed.ErrorMessage);
    }

    [Fact]
    public void ConnectionPolicyAllowsServiceSpecRelationsAndRejectsVisualOnlyPairs()
    {
        SwarmConnectionDecision volume = SwarmConnectionPolicy.Resolve(
            RuntimeResourceKind.SwarmVolume,
            RuntimeResourceKind.SwarmService);
        SwarmConnectionDecision secret = SwarmConnectionPolicy.Resolve(
            RuntimeResourceKind.SwarmSecret,
            RuntimeResourceKind.SwarmService);
        SwarmConnectionDecision traffic = SwarmConnectionPolicy.Resolve(
            RuntimeResourceKind.SwarmExternalTraffic,
            RuntimeResourceKind.SwarmService);
        SwarmConnectionDecision overlay = SwarmConnectionPolicy.Resolve(
            RuntimeResourceKind.SwarmService,
            RuntimeResourceKind.SwarmOverlayNetwork);
        SwarmConnectionDecision serviceToService = SwarmConnectionPolicy.Resolve(
            RuntimeResourceKind.SwarmService,
            RuntimeResourceKind.SwarmService);

        Assert.True(volume.IsAllowed);
        Assert.True(volume.ReverseDirection);
        Assert.Equal(RelationType.VolumeMount, volume.RelationType);
        Assert.True(secret.IsAllowed);
        Assert.Equal(RelationType.SwarmSecretReference, secret.RelationType);
        Assert.True(traffic.IsAllowed);
        Assert.Equal(RelationType.SwarmPublishedPort, traffic.RelationType);
        Assert.False(overlay.IsAllowed);
        Assert.False(serviceToService.IsAllowed);
    }

    private static void JoinVerificationPrefersNodeIdThenNormalizedAdvertiseAddress()
    {
        var nodes = new[]
        {
            new DockerSwarmNode { Id = "node-1", Role = "worker", Address = "10.0.0.10" },
            new DockerSwarmNode { Id = "node-2", Role = "worker", Address = "2001:db8::10" }
        };

        Assert.Equal(
            "node-2",
            SwarmJoinVerification.FindJoinedNode(
                nodes,
                "node-2",
                "10.0.0.10:2377",
                SwarmJoinRole.Worker)?.Id);
        Assert.Equal(
            "node-1",
            SwarmJoinVerification.FindJoinedNode(
                nodes,
                string.Empty,
                "10.0.0.10:2377",
                SwarmJoinRole.Worker)?.Id);
        Assert.Equal(
            "node-2",
            SwarmJoinVerification.FindJoinedNode(
                nodes,
                string.Empty,
                "[2001:db8::10]:2377",
                SwarmJoinRole.Worker)?.Id);
    }

    [Fact]
    public void LeavePolicyAllowsWorkersForcesSingleManagerAndRejectsMultiNodeManager()
    {
        SwarmLeavePlan worker = SwarmLeavePolicy.Evaluate(
            SwarmClusterState.Create("active", false, nodeId: "worker-1"));
        SwarmClusterState manager =
            SwarmClusterState.Create("active", true, nodeId: "manager-1");
        SwarmLeavePlan singleManager = SwarmLeavePolicy.Evaluate(
            manager,
            [new DockerSwarmNode { Id = "manager-1", Role = "manager" }]);

        Assert.False(worker.Force);
        Assert.True(singleManager.Force);
        Assert.Throws<InvalidOperationException>(() =>
            SwarmLeavePolicy.Evaluate(
                manager,
                [
                    new DockerSwarmNode { Id = "manager-1", Role = "manager" },
                    new DockerSwarmNode { Id = "worker-1", Role = "worker" }
                ]));
    }

    [Fact]
    public void LifecycleOptionsValidateNormalizeAndRedactSensitiveValues()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new SwarmInitializeOptions
            {
                AdvertiseAddress = "10.0.0.10:2377",
                DataPathPort = 80
            }.Validate());

        var join = new SwarmJoinOptions
        {
            RemoteManagerAddresses =
            [
                " 10.0.0.1:2377 ",
                "10.0.0.1:2377",
                "10.0.0.2:2377"
            ],
            JoinToken = "secret"
        };
        join.Validate();

        Assert.Equal(
            ["10.0.0.1:2377", "10.0.0.2:2377"],
            join.GetNormalizedManagerAddresses());
        Assert.DoesNotContain("secret", join.ToString(), StringComparison.Ordinal);
        var tokens = new SwarmJoinTokens("worker-secret", "manager-secret");
        Assert.DoesNotContain("worker-secret", tokens.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("manager-secret", tokens.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void NodeSafetyPolicyProtectsQuorumLocalManagersAndActiveWorkers()
    {
        SwarmNodeEditSnapshot manager = Snapshot(role: "manager");
        SwarmNodeUpdateOptions demotion = Update(role: "worker");

        Assert.Throws<InvalidOperationException>(() =>
            SwarmNodeSafetyPolicy.ValidateUpdate(manager, demotion, managerCount: 1));
        Assert.Throws<InvalidOperationException>(() =>
            SwarmNodeSafetyPolicy.ValidateUpdate(
                manager,
                demotion,
                new SwarmManagerQuorumState(
                    ManagerCount: 3,
                    ReachableManagerCount: 2,
                    TargetManagerReachable: true)));
        SwarmNodeSafetyPolicy.ValidateUpdate(
            manager,
            demotion,
            new SwarmManagerQuorumState(
                ManagerCount: 3,
                ReachableManagerCount: 3,
                TargetManagerReachable: true));

        Assert.Throws<InvalidOperationException>(() =>
            SwarmNodeSafetyPolicy.ValidateRemoval(
                Snapshot(isLocal: true, status: "down"),
                force: true));
        Assert.Throws<InvalidOperationException>(() =>
            SwarmNodeSafetyPolicy.ValidateRemoval(
                Snapshot(role: "manager", status: "down"),
                force: true));
        Assert.Throws<InvalidOperationException>(() =>
            SwarmNodeSafetyPolicy.ValidateRemoval(
                Snapshot(status: "ready"),
                force: false));
        SwarmNodeSafetyPolicy.ValidateRemoval(Snapshot(status: "down"), force: false);
    }

    [Fact]
    public void NodeUpdateValidatesAvailabilityAndWarnsWhenPromotionDrainsWorker()
    {
        foreach (string availability in new[] { "active", "pause", "drain" })
            Update(availability: availability).Validate();
        Assert.Throws<ArgumentException>(Update(role: "leader").Validate);

        var requested = Update(role: "manager", availability: "drain");
        var warnings = SwarmNodeSafetyPolicy.GetUpdateWarnings(Snapshot(), requested, 1);
        Assert.Equal(2, warnings.Count);
    }

    private static SwarmNodeUpdateOptions Update(string role = "worker", string availability = "active") =>
        new()
        {
            NodeId = "node-id",
            Version = 7,
            Role = role,
            Availability = availability
        };

    private static SwarmNodeEditSnapshot Snapshot(
        string role = "worker",
        string status = "ready",
        bool isLocal = false) =>
        new()
        {
            NodeId = "node-id",
            Version = 7,
            Hostname = "worker-1",
            Role = role,
            Availability = "active",
            Status = status,
            IsLocalNode = isLocal
        };
}

