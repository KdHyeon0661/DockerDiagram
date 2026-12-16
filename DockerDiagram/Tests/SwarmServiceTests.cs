using System.Text;
using DockerDiagram.ApplicationServices;
using DockerDiagram.Diagram;
using DockerDiagram.Infrastructure;
using DockerDiagram.Models;
using Newtonsoft.Json.Linq;
using static DockerDiagram.Tests.ScriptedDockerApiServer;

namespace DockerDiagram.Tests;

public sealed class SwarmServiceTests
{
    [Fact]
    public async Task ReplicasComeFromServiceStatusFromTheEngineAsync()
    {
        await using var api = new ScriptedDockerApiServer(["GET /services?status=true"], Json("""
            [{"ID":"engine-id","Spec":{"Name":"demo_worker","Labels":{"com.docker.stack.namespace":"demo"},
              "Mode":{"Replicated":{"Replicas":4}},"TaskTemplate":{"ContainerSpec":{"Image":"alpine:3"}}},
              "ServiceStatus":{"RunningTasks":3,"DesiredTasks":4}}]
            """));
        using var swarm = api.CreateService(RuntimeKind.DockerSwarm);
        var service = Assert.Single(await swarm.GetSwarmServicesAsync());
        Assert.Equal("engine-id", service.Id);
        Assert.Equal("demo", service.ComposeProjectName);
        Assert.Equal(3UL, service.SwarmRunningReplicas);
        Assert.Equal(4UL, service.SwarmDesiredReplicas);
    }

    [Fact]
    public async Task CreateSendsOverlayAttachmentOnTheTaskTemplateAsync()
    {
        await using var api = new ScriptedDockerApiServer(["GET /info", "POST /services/create", "GET /services/created"],
            Manager(), Json("""{"ID":"created","Warnings":["test warning"]}""", 201), Json(ServiceAtVersion("created", 12)));
        using var swarm = api.CreateService(RuntimeKind.DockerSwarm);
        var value = await swarm.CreateSwarmServiceAsync(new SwarmServiceCreateOptions
        {
            Spec = new() { Name = "publisher", Image = "busybox:1", Networks = [new("overlay-123")] }
        });
        Assert.Equal("created", value.ServiceId);
        Assert.Equal(12UL, value.Version);
        var payload = JObject.Parse(api.Requests[1].Body);
        var networks = Assert.IsType<JArray>(payload["TaskTemplate"]?["Networks"]);
        Assert.Equal("overlay-123", Assert.Single(networks)["Target"]?.ToString());
        Assert.Null(payload["Networks"]);
    }

    [Fact]
    public async Task WorkerCannotCreateASwarmServiceAsync()
    {
        await using var api = new ScriptedDockerApiServer(["GET /info"],
            Json("""{"Swarm":{"LocalNodeState":"active","ControlAvailable":false,"NodeID":"worker"}}"""));
        using var swarm = api.CreateService(RuntimeKind.DockerSwarm);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            swarm.CreateSwarmServiceAsync(new SwarmServiceCreateOptions { Spec = Spec() }));
        Assert.Equal("GET", Assert.Single(api.Requests).Method);
    }

    [Fact]
    public void CreationResponseRequiresAnIdAndFiltersBlankWarnings()
    {
        var result = SwarmServiceMutationResponseParser.ParseCreate("""{"ID":" created-7 ","Warnings":["  known  ",null," "]}""");
        Assert.Equal("created-7", result.ServiceId);
        Assert.Equal(new[] { "known" }, result.Warnings);
        Assert.Throws<InvalidOperationException>(() => SwarmServiceMutationResponseParser.ParseCreate("""{"Warnings":[]}"""));
    }

    [Fact]
    public void EditingServiceLeavesUnsupportedFieldsIntact()
    {
        var incoming = JObject.Parse("""
            {"Name":"publisher","TaskTemplate":{"ContainerSpec":{"Image":"alpine:2","StopGracePeriod":8000},"ForceUpdate":7},
            "Mode":{"Replicated":{"Replicas":1}}}
            """);
        var after = SwarmServiceSpecMapper.MergeForUpdate(incoming, Spec());
        Assert.Equal("alpine:3", after["TaskTemplate"]?["ContainerSpec"]?["Image"]?.ToString());
        Assert.Equal(2, after["Mode"]?["Replicated"]?["Replicas"]?.Value<int>());
        Assert.Equal("8000", after["TaskTemplate"]?["ContainerSpec"]?["StopGracePeriod"]?.ToString());
        Assert.Equal("7", after["TaskTemplate"]?["ForceUpdate"]?.ToString());
        Assert.Equal("alpine:2", incoming["TaskTemplate"]?["ContainerSpec"]?["Image"]?.ToString());
        Assert.Equal(1, incoming["Mode"]?["Replicated"]?["Replicas"]?.Value<int>());
    }

    [Fact]
    public async Task VersionMismatchStopsServiceUpdateBeforePostingAsync()
    {
        await using var api = new ScriptedDockerApiServer(["GET /info", "GET /services/stable"],
            Manager(), Json(ServiceAtVersion("stable", 12)));
        using var swarm = api.CreateService(RuntimeKind.DockerSwarm);
        await Assert.ThrowsAsync<SwarmServiceVersionConflictException>(() => swarm.UpdateSwarmServiceAsync(
            new SwarmServiceUpdateOptions { ServiceId = "stable", Version = 10, Spec = Spec() }));
        Assert.All(api.Requests, query => Assert.Equal("GET", query.Method));
    }

    [Fact]
    public async Task ScaleUsesTheEngineVersionAndChangesTheReplicasAsync()
    {
        await using var api = new ScriptedDockerApiServer(
            ["GET /services/stable", "POST /services/stable/update?version=25"],
            Json(ServiceAtVersion("stable", 25)), Empty(200));
        using var swarm = api.CreateService(RuntimeKind.DockerSwarm);
        await swarm.ScaleSwarmServiceAsync("stable", 7);
        var payload = JObject.Parse(api.Requests[^1].Body);
        Assert.Equal(7, payload["Mode"]?["Replicated"]?["Replicas"]?.Value<int>());
    }

    [Fact]
    public void GlobalModeDoesNotSerializeReplicatedSettings()
    {
        var settings = new SwarmServiceSpecOptions
            { Name = "daemon", Image = "busybox:1", Mode = SwarmServiceModeKind.Global, Replicas = null };
        var mapped = SwarmServiceSpecMapper.BuildForCreate(settings);
        Assert.NotNull(mapped["Mode"]?["Global"]);
        Assert.Null(mapped["Mode"]?["Replicated"]);
    }

    [Fact]
    public void DuplicatePublishedSocketIsRejectedBeforeCreatingService()
    {
        var spec = new SwarmServiceSpecOptions
        {
            Name = "http", Image = "alpine:3",
            PublishedPorts = [new(80, 8080), new(8081, 8080)]
        };
        Assert.Throws<ArgumentException>(spec.Validate);
    }

    [Fact]
    public void PublishedPortParserCanRequestAnEngineAssignedPort()
    {
        var port = SwarmPublishedPortInputParser.Parse("", "1700", "udp", "host");
        Assert.Null(port.PublishedPort);
        Assert.Equal(1700U, port.TargetPort);
        Assert.Equal(SwarmPortProtocol.Udp, port.Protocol);
        Assert.Equal(SwarmPublishMode.Host, port.PublishMode);
        Assert.Throws<ArgumentException>(() => SwarmPublishedPortInputParser.Parse("70000", "80", "tcp", "host"));
    }

    [Fact]
    public void TaskDiagnosticsDistinguishCurrentFailuresAndHistoricAttempts()
    {
        var old = new SwarmTaskDiagnostic
            { TaskId = "old", Slot = 2, CurrentState = "failed", ExitCode = 4, CreatedAt = DateTimeOffset.UnixEpoch };
        var current = new SwarmTaskDiagnostic
            { TaskId = "new", Slot = 2, CurrentState = "running", CreatedAt = DateTimeOffset.UnixEpoch.AddMinutes(1) };
        var report = SwarmTaskDiagnosticAnalyzer.Analyze([current, old]);
        Assert.True(old.IsHistorical);
        Assert.Equal(SwarmTaskFailureCategory.ProcessExit, old.Category);
        Assert.Equal(SwarmTaskFailureCategory.Healthy, report[0].Category);
        Assert.False(report[0].IsHistorical);
        var pending = new SwarmTaskDiagnostic { CurrentState = "pending" };
        var rejected = new SwarmTaskDiagnostic { CurrentState = "rejected", Error = "manifest unknown" };
        Assert.Equal(SwarmTaskFailureCategory.SchedulingPending, SwarmTaskDiagnosticAnalyzer.Classify(pending));
        Assert.Equal(SwarmTaskFailureCategory.ImagePullFailure, SwarmTaskDiagnosticAnalyzer.Classify(rejected));
    }

    [Fact]
    public void ServiceToSecretLinkUsesCanonicalDirection()
    {
        var decision = SwarmConnectionPolicy.Resolve(RuntimeResourceKind.SwarmSecret, RuntimeResourceKind.SwarmService);
        Assert.True(decision.IsAllowed);
        Assert.True(decision.ReverseDirection);
        Assert.Equal(RelationType.SwarmSecretReference, decision.RelationType);
        Assert.False(SwarmConnectionPolicy.Resolve(RuntimeResourceKind.SwarmService, RuntimeResourceKind.SwarmService).IsAllowed);
    }

    [Fact]
    public async Task RemovingServicePassesOneEscapedResourceIdentifierAsync()
    {
        await using var api = new ScriptedDockerApiServer(["DELETE /services/namespace%2Fservice"], Empty(204));
        using var swarm = api.CreateService(RuntimeKind.DockerSwarm);
        await swarm.RemoveSwarmServiceAsync("namespace/service");
        Assert.Equal("/services/namespace%2Fservice", Assert.Single(api.Requests).Target);
    }

    [Fact]
    public void OverlayFilterExcludesIngressAndOrdinaryBridges()
    {
        var customer = new DockerNetworkGroup { Driver = "overlay", Scope = "swarm", Name = "backend" };
        var ingress = new DockerNetworkGroup { Driver = "overlay", Scope = "swarm", Name = "ingress", Ingress = true };
        var bridge = new DockerNetworkGroup { Driver = "bridge", Scope = "local", Name = "backend" };
        Assert.True(SwarmResourceFilter.IsOverlayNetwork(customer));
        Assert.False(SwarmResourceFilter.IsOverlayNetwork(ingress));
        Assert.False(SwarmResourceFilter.IsOverlayNetwork(bridge));
    }

    [Fact]
    public void HostPublishingCanProceedWithoutTheIngressNetwork()
    {
        var ingress = new SwarmServiceSpecOptions { PublishedPorts = [new(80, 8080)] };
        var host = new SwarmServiceSpecOptions { PublishedPorts = [new(80, 8080, SwarmPortProtocol.Tcp, SwarmPublishMode.Host)] };
        Assert.True(SwarmIngressNetworkSupport.RequiresIngress(ingress));
        Assert.False(SwarmIngressNetworkSupport.RequiresIngress(host));
    }

    [Fact]
    public void ApplyingNetworkTopologyLeavesUneditedMountsAndPorts()
    {
        var before = new SwarmServiceSpecOptions
        {
            Name = "app", Image = "alpine:3", Mounts = [new(SwarmMountKind.Volume, "persist", "/data")],
            PublishedPorts = [new(80, 8010)], Networks = [new("net-before")]
        };
        var after = SwarmDiagramTopologyCompiler.Apply(before, new SwarmDiagramTopologyInput
        {
            HasDiagramNetworks = true, Networks = [new("net-after")]
        });
        Assert.Equal(before.Mounts, after.Mounts);
        Assert.Equal(before.PublishedPorts, after.PublishedPorts);
        Assert.Equal("net-after", Assert.Single(after.Networks).Target);
        Assert.Equal("net-before", Assert.Single(before.Networks).Target);
    }

    [Fact]
    public async Task SecretCreationUsesItsOwnEndpointAndEncodesUtf8PayloadAsync()
    {
        await using var api = new ScriptedDockerApiServer(["GET /info", "POST /secrets/create"],
            Manager(), Json("""{"ID":"new-secret"}""", 201));
        using var swarm = api.CreateService(RuntimeKind.DockerSwarm);
        var result = await swarm.CreateSwarmDataResourceAsync(new SwarmDataResourceCreateOptions
            { Kind = SwarmDataResourceKind.Secret, Name = "certificate-data", Data = "test=✓" });
        Assert.Equal("new-secret", result.ResourceId);
        var value = JObject.Parse(api.Requests[^1].Body)["Data"]!.ToString();
        Assert.Equal("test=✓", Encoding.UTF8.GetString(Convert.FromBase64String(value)));
    }

    [Fact]
    public async Task ConfigListingReadsVersionWithoutExposingContentInTheModelAsync()
    {
        await using var api = new ScriptedDockerApiServer(["GET /configs"], Json("""
            [{"ID":"config-one","Version":{"Index":8},"Spec":{"Name":"app-settings","Data":"fixture-payload"} }]
            """));
        using var swarm = api.CreateService(RuntimeKind.DockerSwarm);
        var config = Assert.Single(await swarm.GetSwarmDataResourcesAsync(SwarmDataResourceKind.Config));
        Assert.Equal("config-one", config.Id);
        Assert.Equal(8UL, config.Version);
        Assert.Equal("app-settings", config.Name);
        Assert.DoesNotContain("fixture-payload", config.ToString(), StringComparison.Ordinal);
        Assert.Null(JObject.FromObject(config)["Data"]);
    }

    [Fact]
    public void SecretReferencesCannotReuseAContainerFileTarget()
    {
        SwarmServiceTopologyUpdateOptions WithSecondTarget(string secondTarget) => new()
        {
            Service = new() { ServiceId = "srv", Version = 12, Spec = Spec() },
            ApplySecrets = true,
            Secrets = [new("one", "secret-a", "password"), new("two", "secret-b", secondTarget)]
        };

        WithSecondTarget("another-password").Validate();
        var error = Assert.Throws<ArgumentException>(WithSecondTarget("password").Validate);
        Assert.Equal(nameof(SwarmServiceTopologyUpdateOptions.Secrets), error.ParamName);
    }

    [Fact]
    public void PlacementValidationRejectsEquivalentDuplicateConstraints()
    {
        var valid = new SwarmServicePlacementUpdateOptions
            { ServiceId = "node-service", Constraints = ["node.labels.zone == alpha", "node.role!=manager"] };
        valid.Validate();
        var invalid = new SwarmServicePlacementUpdateOptions
            { ServiceId = "node-service", Constraints = ["node.role!=manager", " node.role!=manager "] };
        Assert.Throws<ArgumentException>(invalid.Validate);
    }


    private static SwarmServiceSpecOptions Spec() => new() { Name = "publisher", Image = "alpine:3", Replicas = 2 };

    private static Response Manager() => Json("""
        {"Swarm":{"LocalNodeState":"active","ControlAvailable":true,"NodeID":"manager-fixture"}}
        """);

    private static string ServiceAtVersion(string id, int version) => new JObject
    {
        ["ID"] = id,
        ["Version"] = new JObject { ["Index"] = version },
        ["Spec"] = new JObject
        {
            ["Name"] = "publisher",
            ["TaskTemplate"] = new JObject { ["ContainerSpec"] = new JObject { ["Image"] = "alpine:3" } },
            ["Mode"] = new JObject { ["Replicated"] = new JObject { ["Replicas"] = 2 } }
        }
    }.ToString();
}
