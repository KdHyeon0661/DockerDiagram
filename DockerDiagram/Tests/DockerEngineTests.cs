using Docker.DotNet.Models;
using DockerDiagram.ApplicationServices;
using DockerDiagram.Common;
using DockerDiagram.Infrastructure;
using DockerDiagram.Models;
using Newtonsoft.Json.Linq;
using static DockerDiagram.Tests.ScriptedDockerApiServer;

namespace DockerDiagram.Tests;

public sealed class DockerEngineTests
{
    [Fact]
    public async Task CreateWithoutStartOnlySendsCreateAsync()
    {
        await using var api = new ScriptedDockerApiServer(["POST /containers/create?name=staged"], Json("""{"Id":"cid-prepared"}""", 201));
        using var engine = api.CreateService(RuntimeKind.DockerEngine);
        string id = await engine.CreateContainerAsync("staged", "library/alpine", "3", [], [], [], "no", 0, 0);
        Assert.Equal("cid-prepared", id);
        Assert.Equal("library/alpine:3", JObject.Parse(Assert.Single(api.Requests).Body)["Image"]?.ToString());
    }

    [Fact]
    public async Task LifecycleCommandsUseTheActualContainerIdAsync()
    {
        await using var api = new ScriptedDockerApiServer(
            ["POST /containers/abc123/pause", "POST /containers/abc123/unpause", "POST /containers/abc123/restart"],
            Empty(204), Empty(204), Empty(204));
        using var engine = api.CreateService(RuntimeKind.DockerEngine);
        await engine.PauseContainerAsync("abc123");
        await engine.UnpauseContainerAsync("abc123");
        await engine.RestartContainerAsync("abc123");
        Assert.Equal(3, api.Requests.Count);
    }

    [Fact]
    public async Task FailedStartDeletesTheContainerThatWasJustCreatedAsync()
    {
        await using var api = new ScriptedDockerApiServer(
            ["POST /containers/create?name=ephemeral", "POST /containers/created/start", "DELETE /containers/created?*"],
            Json("""{"Id":"created"}""", 201), Json("""{"message":"fixture failed to start"}""", 500), Empty(204));
        using var engine = api.CreateService(RuntimeKind.DockerEngine);

        var failure = await Record.ExceptionAsync(() =>
            engine.CreateAndStartContainerAsync("ephemeral", "library/alpine", "3", [], [], new List<ContainerMountSpec>(), "no", 0, 0));
        Assert.NotNull(failure);
        Assert.Contains("fixture failed to start", failure.Message);
        Assert.Equal("DELETE", api.Requests[^1].Method);
    }

    [Fact]
    public void RestartPolicyValidatesRetryLimitAndName()
    {
        var retry = DockerApiService.ParseContainerRestartPolicy("on-failure:4");
        Assert.Equal(4L, retry.MaximumRetryCount);
        Assert.Throws<ArgumentException>(() => DockerApiService.ParseContainerRestartPolicy("on-failure:-1"));
        Assert.Throws<ArgumentException>(() => DockerApiService.ParseContainerRestartPolicy("invented"));
    }

    [Fact]
    public void QuotedCommandPreservesSpacesAndEmptyArguments()
    {
        var arguments = DockerApiService.ParseCommandArguments("worker --label \"one two\" \"\"");
        Assert.Equal(new[] { "worker", "--label", "one two", "" }, arguments);
    }

    [Fact]
    public void RecreationUsesTheNetworkIdInsteadOfItsName()
    {
        var inspect = new ContainerInspectResponse
        {
            HostConfig = new HostConfig { NetworkMode = "project_backend" },
            NetworkSettings = new NetworkSettings
            {
                Networks = new Dictionary<string, EndpointSettings>
                {
                    ["project_backend"] = new() { NetworkID = "stable-id" }
                }
            }
        };
        Assert.Equal("stable-id", DockerNetworkSafety.ResolveRecreationMode(inspect));
        inspect.NetworkSettings.Networks["project_backend"].NetworkID = null;
        Assert.Throws<InvalidOperationException>(() => DockerNetworkSafety.ResolveRecreationMode(inspect));
    }

    [Fact]
    public void EnvironmentValuesRetainEqualsSigns()
    {
        var result = ContainerCreateFormValidator.ParseEnvironmentVariables("NORMAL=abc\nTOKEN=one=two", key => key.All(c => char.IsLetter(c)));
        Assert.NotNull(result.Value);
        Assert.Contains("TOKEN=one=two", result.Value);
    }

    [Fact]
    public async Task RuntimeContainerInspectUsesTheUnambiguousIdAsync()
    {
        await using var api = new ScriptedDockerApiServer(["GET /containers/a01b02/json"],
            Json("""{"Id":"a01b02","Name":"/database","Config":{"Image":"postgres:16"}}"""));
        using var engine = api.CreateService(RuntimeKind.DockerEngine);
        var inspect = await engine.InspectContainerAsync("a01b02");
        Assert.Equal("a01b02", inspect.ID);
        Assert.Equal("postgres:16", inspect.Config.Image);
    }

    [Fact]
    public async Task VolumeCreationUsesEngineNameAndCarriesOwnershipAsync()
    {
        await using var api = new ScriptedDockerApiServer(["POST /volumes/create"], Json("""{"Name":"physical-cache"}""", 201));
        using var engine = api.CreateService(RuntimeKind.DockerEngine);
        await engine.CreateVolumeAsync(new VolumeCreateOptions
        {
            Name = "display-cache", DockerVolumeName = "physical-cache", Driver = "local", Labels = new() { ["test-owner"] = "sheet-A" }
        });
        var body = JObject.Parse(Assert.Single(api.Requests).Body);
        Assert.Equal("physical-cache", body["Name"]?.ToString());
        Assert.Equal("sheet-A", body["Labels"]?["test-owner"]?.ToString());
    }

    [Fact]
    public async Task VolumeDeletionTargetsTheExactNameWithoutForceByDefaultAsync()
    {
        await using var api = new ScriptedDockerApiServer(["DELETE /volumes/cache-archive?force=false"], Empty(204));
        using var engine = api.CreateService(RuntimeKind.DockerEngine);
        await engine.RemoveVolumeAsync("cache-archive");
        Assert.DoesNotContain("force=true", Assert.Single(api.Requests).Target);
    }

    [Fact]
    public void MountParserPreservesKindsPathsAndOptions()
    {
        Assert.Equal(MountKind.Volume, ContainerMountParser.ParseLegacy("named:/target").Kind);
        var bind = ContainerMountParser.ParseLegacy(@"D:\data\foo:/target:ro");
        Assert.Equal(MountKind.Bind, bind.Kind);
        Assert.Equal(@"D:\data\foo", bind.Source);
        Assert.True(bind.ReadOnly);
        Assert.Empty(ContainerMountParser.ParseLegacy("/target").Source);
        var mount = ContainerMountParser.ParseLongMount("type=volume,source=state,target=/var/lib/svc,readonly,volume-nocopy");
        Assert.Equal("state", mount.Source);
        Assert.Equal("/var/lib/svc", mount.Target);
        Assert.True(mount.ReadOnly);
        Assert.True(mount.VolumeNoCopy);
        var tmpfs = ContainerMountParser.ParseTmpfs("/run/service:size=16m,mode=0700");
        Assert.Equal(MountKind.Tmpfs, tmpfs.Kind);
        Assert.Equal("/run/service", tmpfs.Target);
        Assert.Equal(16777216L, tmpfs.TmpfsSizeBytes);
        Assert.Equal(448U, tmpfs.TmpfsMode);
    }

    [Fact]
    public void HostPathEqualityUsesTheHostsPathSemantics()
    {
        Assert.True(ContainerMountParser.HostPathsEqual(@"C:\Work\Cache", @"c:\work\cache\"));
        Assert.False(ContainerMountParser.HostPathsEqual("/srv/Cache", "/srv/cache"));
        Assert.False(ContainerMountParser.IsAbsoluteHostPath("relative/folder"));
    }

    [Fact]
    public void NamedNetworkSelectionRequiresAnIdIfNameIsAmbiguous()
    {
        var blue = new DockerNetworkGroup { Name = "shared", Id = "net-blue" };
        var green = new DockerNetworkGroup { Name = "shared", Id = "net-green" };
        Assert.Same(green, DockerNetworkSafety.ResolveSelection([blue, green], "net-green"));
        Assert.Throws<InvalidOperationException>(() => DockerNetworkSafety.ResolveSelection([blue, green], "shared"));
    }

    [Fact]
    public async Task ConnectingNetworkCarriesEndpointAddressAndAliasesAsync()
    {
        await using var api = new ScriptedDockerApiServer(["POST /networks/net-id/connect"], Empty(200));
        using var engine = api.CreateService(RuntimeKind.DockerEngine);
        await engine.ConnectNetworkAsync("net-id", "cid", new ContainerNetworkOptions
            { StaticIPv4 = "10.29.0.10", Aliases = ["service"] });
        var body = JObject.Parse(Assert.Single(api.Requests).Body);
        Assert.Equal("cid", body["Container"]?.ToString());
        Assert.Equal("10.29.0.10", body["EndpointConfig"]?["IPAMConfig"]?["IPv4Address"]?.ToString());
        Assert.Equal("service", body["EndpointConfig"]?["Aliases"]?[0]?.ToString());
    }

    [Fact]
    public void SystemDataplaneNetworksAreProtectedButCustomBridgeIsAllowed()
    {
        Assert.All(new[] { "bridge", "host", "none", "ingress", "docker_gwbridge" },
            network => Assert.True(DockerNetworkSafety.IsProtected(network)));
        Assert.False(DockerNetworkSafety.IsProtected("team_backend"));
        Assert.True(DockerNetworkSafety.ShouldCreateDiagramGroup("team_backend"));
    }

    [Fact]
    public async Task DiskSummaryPreservesUnitsAndContainerCountsAsync()
    {
        await using var api = new ScriptedDockerApiServer(["GET /system/df"], Json("""
            {"LayersSize":2048,"Images":[],"Containers":[{"Id":"c-disk","State":"exited","SizeRw":42}],"Volumes":[],"BuildCache":[]}
            """));
        using var engine = api.CreateService(RuntimeKind.DockerEngine);
        var first = await engine.GetSystemDiskUsageAsync();
        var second = await engine.GetSystemDiskUsageAsync();
        Assert.Equal(2048L, first.LayersSize);
        Assert.Equal("c-disk", Assert.Single(first.Containers).Id);
        Assert.Equal(42L, first.ContainersSize);
        Assert.Same(first, second);
        Assert.Single(api.Requests);
    }

    [Fact]
    public async Task SelectedNetworkAndImagePrunesPreserveDeletedIdsAndTotalBytesAsync()
    {
        await using var api = new ScriptedDockerApiServer(
            ["POST /networks/prune", "POST /images/prune"],
            Json("""{"NetworksDeleted":["my-bridge"],"SpaceReclaimed":17}"""),
            Json("""{"ImagesDeleted":[{"Deleted":"image-1"}],"SpaceReclaimed":31}"""));
        using var engine = api.CreateService(RuntimeKind.DockerEngine);
        var summary = await engine.PruneAsync(new DockerPruneOptions
        {
            Resources = DockerPruneResource.Networks | DockerPruneResource.Images
        });
        Assert.Equal(new[] { "my-bridge" }, summary.NetworksDeleted);
        Assert.Equal("image-1", Assert.Single(summary.ImagesDeleted).Deleted);
        Assert.Equal(48L, summary.SpaceReclaimed);
        Assert.Empty(summary.ContainersDeleted);
        Assert.Empty(summary.Failures);
    }

    [Fact]
    public async Task SwarmAndKubernetesContainersAreProtectedFromGeneralPruneAsync()
    {
        await using var api = new ScriptedDockerApiServer(
            ["GET /containers/json?all=1", "DELETE /containers/compose-container?*"],
            Json("""
                [{"Id":"swarm-task","Names":["/swarm-task"],"State":"exited","Labels":{"com.docker.swarm.service.id":"svc"}},
                 {"Id":"kube-pod","Names":["/kube-pod"],"State":"exited","Labels":{"io.kubernetes.pod.name":"api-55"}},
                 {"Id":"compose-container","Names":["/compose-container"],"State":"exited","Labels":{"com.docker.compose.service":"api"}}]
                """), Empty(204));
        using var engine = api.CreateService(RuntimeKind.DockerEngine);
        var result = await engine.PruneAsync(new DockerPruneOptions { Resources = DockerPruneResource.Containers });
        Assert.Equal("compose-container", Assert.Single(result.ContainersDeleted));
        Assert.Empty(result.Failures);
    }

    [Fact]
    public void PublishedPortConflictRespectsHostAddressProtocolAndAutomaticAssignment()
    {
        var wildcard = Assert.IsType<DockerPortBinding>(DockerPortBinding.GetFixedHostBinding("0.0.0.0:8123:81/tcp"));
        Assert.True(wildcard.ConflictsWith(DockerPortBinding.GetFixedHostBinding("127.0.0.1:8123:99/tcp")!.Value));
        Assert.False(wildcard.ConflictsWith(DockerPortBinding.GetFixedHostBinding("127.0.0.1:8123:99/udp")!.Value));
        Assert.False(wildcard.ConflictsWith(DockerPortBinding.GetFixedHostBinding("127.0.0.1:8124:81/tcp")!.Value));
        Assert.All(new[] { "8080/tcp", "0:8080/tcp", "[::1]::80/udp" },
            mapping => Assert.Null(DockerPortBinding.GetFixedHostBinding(mapping)));
    }

    [Fact]
    public async Task NetworkInspectReturnsThePhysicalNetworkIdAsync()
    {
        await using var api = new ScriptedDockerApiServer(["GET /networks/net-a"], Json("""
            {"Id":"net-a","Name":"customer-default","Driver":"bridge","IPAM":{"Config":[{"Subnet":"10.41.0.0/24"}]}}
            """));
        using var engine = api.CreateService(RuntimeKind.DockerEngine);
        var network = await engine.InspectNetworkAsync("net-a");
        Assert.Equal("net-a", network.ID);
        Assert.Equal("10.41.0.0/24", Assert.Single(network.IPAM.Config).Subnet);
    }

    [Fact]
    public async Task VolumeInspectMapsDriverAndScopeAsync()
    {
        await using var api = new ScriptedDockerApiServer(["GET /volumes/cache-exports"], Json("""
            {"Name":"cache-exports","Driver":"fixture-storage","Scope":"global","Mountpoint":"/volumes/cache-exports"}
            """));
        using var engine = api.CreateService(RuntimeKind.DockerEngine);
        var volume = await engine.InspectVolumeAsync("cache-exports");
        Assert.Equal("cache-exports", volume.Name);
        Assert.Equal("fixture-storage", volume.Driver);
        Assert.Equal("global", volume.Scope);
    }

    [Fact]
    public async Task NetworkCreationSendsExplicitSubnetAndGatewayAsync()
    {
        await using var api = new ScriptedDockerApiServer(
            ["POST /networks/create", "POST /networks/create"],
            Json("""{"Id":"fixture-plain"}""", 201), Json("""{"Id":"fixture-ipam"}""", 201));
        using var engine = api.CreateService(RuntimeKind.DockerEngine);
        var settings = NetworkCreateOptions.Basic("test-net", "bridge");
        Assert.Equal("fixture-plain", await engine.CreateNetworkAsync(settings));
        Assert.Null(JObject.Parse(api.Requests[0].Body)["IPAM"]);
        settings.Subnet = "10.242.0.0/24";
        settings.Gateway = "10.242.0.1";
        Assert.Equal("fixture-ipam", await engine.CreateNetworkAsync(settings));
        var payload = JObject.Parse(api.Requests[1].Body);
        Assert.Equal("test-net", payload["Name"]?.ToString());
        Assert.Equal("10.242.0.0/24", payload["IPAM"]?["Config"]?[0]?["Subnet"]?.ToString());
        Assert.Equal("10.242.0.1", payload["IPAM"]?["Config"]?[0]?["Gateway"]?.ToString());
    }

    [Fact]
    public void RestoringMountsDistinguishesAdvancedInspectOptions()
    {
        var mount = Assert.Single(ContainerMountMapper.FromInspect(
            [new MountPoint { Type = "volume", Name = "warehouse", Destination = "/data", RW = false }],
            [new Docker.DotNet.Models.Mount
            {
                Type = "volume", Source = "warehouse", Target = "/data",
                VolumeOptions = new VolumeOptions { NoCopy = true }
            }]));
        Assert.Equal("warehouse", mount.Source);
        Assert.Equal("/data", mount.Target);
        Assert.True(mount.ReadOnly);
        Assert.True(mount.VolumeNoCopy);
    }

    [Fact]
    public async Task DisconnectWithWrongIdentityIsNotSilentlySuccessfulAsync()
    {
        await using var api = new ScriptedDockerApiServer(["POST /networks/net-old/disconnect"],
            Json("""{"message":"network missing"}""", 404));
        using var engine = api.CreateService(RuntimeKind.DockerEngine);
        var outcome = await Record.ExceptionAsync(() => engine.DisconnectNetworkAsync("net-old", "container-live"));
        Assert.NotNull(outcome);
        Assert.Contains("network missing", outcome.Message);
    }

    [Fact]
    public async Task OrchestratorNetworkNeverReceivesOrdinaryDeleteAsync()
    {
        await using var api = new ScriptedDockerApiServer(["GET /networks/net-protected"],
            Json("""{"Id":"net-protected","Name":"ingress","Driver":"overlay","Ingress":true}"""));
        using var engine = api.CreateService(RuntimeKind.DockerEngine);
        await Assert.ThrowsAsync<InvalidOperationException>(() => engine.RemoveNetworkAsync("net-protected"));
        Assert.Equal("GET", Assert.Single(api.Requests).Method);
    }
}
