using System.Windows;
using System.Windows.Controls;
using DockerDiagram.ApplicationServices;
using DockerDiagram.Contracts;
using DockerDiagram.Infrastructure;
using DockerDiagram.Models;
using DockerDiagram.ViewModels;
using DockerDiagram.Views;
using static DockerDiagram.Tests.ScriptedDockerApiServer;

namespace DockerDiagram.Tests;

public sealed class SwarmClusterTests
{
    [Fact]
    public async Task EngineInfoDifferentiatesManagerFromWorkerAsync()
    {
        await using var api = new ScriptedDockerApiServer(["GET /info", "GET /info"],
            Json("""{"Swarm":{"LocalNodeState":"active","ControlAvailable":true,"NodeID":"first"}}"""),
            Json("""{"Swarm":{"LocalNodeState":"active","ControlAvailable":false,"NodeID":"second"}}"""));
        using var engine = api.CreateService(RuntimeKind.DockerSwarm);
        var manager = await engine.GetSwarmStateAsync();
        var worker = await engine.GetSwarmStateAsync();
        Assert.True(manager.IsManager);
        Assert.Equal("first", manager.NodeId);
        Assert.True(worker.IsWorker);
    }

    [Fact]
    public void DesktopInitializationUsesDaemonAddressRatherThanWindowsAddress()
    {
        var defaults = SwarmInitializationDefaults.Create(true, "linux", "Docker Desktop",
            ["192.0.2.50"], ["172.19.0.1"]);
        Assert.True(defaults.IsDockerDesktopLocalDemo);
        Assert.Equal("172.19.0.1:2377", defaults.AdvertiseAddress);
        Assert.DoesNotContain("192.0.2.50", defaults.AdvertiseCandidates);
    }

    [Fact]
    public Task JoinDialogMasksTheTokenUntilExplicitlyRevealedAsync() => TestAccess.OnStaAsync(async () =>
    {
        const string token = "SWMTKN-fixture-worker";
        var swarm = TestDouble.Create<ISwarmService>((method, _) => method.Name switch
        {
            nameof(ISwarmService.GetSwarmStateAsync) => Task.FromResult(
                SwarmClusterState.Create("active", true, "manager", "2001:db8::10")),
            nameof(ISwarmService.GetJoinTokensAsync) => Task.FromResult(new SwarmJoinTokens(token, "SWMTKN-fixture-manager")),
            _ => throw new InvalidOperationException(method.Name)
        });
        using var factory = new DockerServiceFactory();
        using var window = new SwarmSetupDialog(swarm, TestDouble.Create<IDialogService>(), factory, suggestLocalAddresses: false);
        try
        {
            await TestAccess.Call<Task>(typeof(SwarmSetupDialog), "RefreshStateAsync", window);
            var show = Assert.IsType<Button>(window.FindName("JoinInfoButton"));
            Assert.True(show.IsEnabled);
            show.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var address = Assert.IsType<TextBox>(window.FindName("JoinManagerAddressTextBox"));
            var command = Assert.IsType<TextBox>(window.FindName("JoinCommandTextBox"));
            var reveal = Assert.IsType<CheckBox>(window.FindName("RevealJoinTokenCheckBox"));
            address.Text = "2001:db8::10";
            Assert.Equal("docker swarm join --token <hidden> [2001:db8::10]:2377", command.Text);

            reveal.IsChecked = true;
            Assert.Equal($"docker swarm join --token {token} [2001:db8::10]:2377", command.Text);
            reveal.IsChecked = false;
            Assert.DoesNotContain(token, command.Text, StringComparison.Ordinal);
            address.Text = "manager.example:0";
            Assert.Empty(command.Text);
        }
        finally { window.Close(); }
    });

    [Fact]
    public void SwarmLeaveDoesNotForceWorkersOrLeaveMultinodeManagers()
    {
        var worker = SwarmClusterState.Create("active", false, "worker-a");
        var manager = SwarmClusterState.Create("active", true, "manager-a");
        var node = new DockerSwarmNode { Id = "manager-a", Role = "manager" };
        Assert.False(SwarmLeavePolicy.Evaluate(worker).Force);
        Assert.True(SwarmLeavePolicy.Evaluate(manager, [node]).Force);
        Assert.Throws<InvalidOperationException>(() => SwarmLeavePolicy.Evaluate(manager, [node, new DockerSwarmNode { Id = "extra" }]));
    }

    [Fact]
    public async Task LeaveRechecksLocalIdentityAfterTheUsersConfirmationAsync()
    {
        var swarm = TestDouble.Create<ISwarmService>((method, _) => method.Name == nameof(ISwarmService.GetSwarmStateAsync)
            ? Task.FromResult(SwarmClusterState.Create("active", false, "other-worker"))
            : throw new InvalidOperationException($"Unexpected mutation {method.Name}"));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new SwarmLeaveWorkflow(swarm).ExecuteAsync(new("confirmed-worker", SwarmMembershipState.Worker, false)));
        Assert.Contains("노드 ID", error.Message);
    }

    [Fact]
    public void NodeDemotionRejectsInsufficientReachableQuorum()
    {
        var current = new SwarmNodeEditSnapshot { NodeId = "m1", Role = "manager" };
        var desired = new SwarmNodeUpdateOptions { NodeId = "m1", Role = "worker" };
        Assert.Throws<InvalidOperationException>(() => SwarmNodeSafetyPolicy.ValidateUpdate(current, desired, new SwarmManagerQuorumState(3, 2, true)));
        SwarmNodeSafetyPolicy.ValidateUpdate(current, desired, new SwarmManagerQuorumState(3, 3, true));
    }

    [Fact]
    public void LocalAndManagerNodesCannotBeRemovedDirectly()
    {
        Assert.Throws<InvalidOperationException>(() =>
            SwarmNodeSafetyPolicy.ValidateRemoval(new() { IsLocalNode = true }, force: true));
        Assert.Throws<InvalidOperationException>(() =>
            SwarmNodeSafetyPolicy.ValidateRemoval(new() { Role = "manager" }, force: true));
        Assert.Throws<InvalidOperationException>(() =>
            SwarmNodeSafetyPolicy.ValidateRemoval(new() { Status = "ready" }, force: false));
        SwarmNodeSafetyPolicy.ValidateRemoval(new() { Status = "down" }, force: false);
    }

    [Fact]
    public async Task SwarmNodeListingPreservesEngineIdentityAndLeaderStatusAsync()
    {
        await using var api = new ScriptedDockerApiServer(["GET /nodes"], Json("""
            [{"ID":"manager-7","Status":{"State":"ready","Addr":"10.1.0.9"},
              "Spec":{"Role":"manager","Availability":"active"},"Description":{"Hostname":"test-pc"},
              "ManagerStatus":{"Leader":true,"Reachability":"reachable","Addr":"10.1.0.9:2377"}}]
            """));
        using var swarm = api.CreateService(RuntimeKind.DockerSwarm);
        var node = Assert.Single(await swarm.GetSwarmNodesAsync());
        Assert.Equal("manager-7", node.Id);
        Assert.Equal("manager", node.Role);
        Assert.Equal("leader", node.ManagerStatus, ignoreCase: true);
    }

    [Fact]
    public Task DuplicatingStackReservesNamesOnlyWithinItsWorkspaceAsync() => TestAccess.OnStaAsync(async () =>
    {
        using var project = new TestProject();
        var manager = project.Editor.SheetManager;
        var first = AddWorkspace("manager-a");
        var other = AddWorkspace("manager-b");
        var original = Assert.Single(first.Sheets);
        var state = NameStack(original, "sample");
        state.DeployedStackName = "sample";
        state.DeployedServiceIds = ["service-fixture"];
        state.LastDeployedAt = DateTimeOffset.UnixEpoch;
        state.DeployState = SwarmStackDeployState.Deployed;
        SwarmStackSheetRegistry.Persist(original, state);
        var existing = Assert.IsType<SheetViewModel>(manager.AddSwarmStackSheet(first));
        NameStack(existing, "SAMPLE-COPY");
        NameStack(Assert.Single(other.Sheets), "sample-copy-2");

        Assert.True(await manager.DuplicateSheetAsync(original));
        var copy = SwarmStackSheetRegistry.GetOrCreate(project.ActiveSheet);
        Assert.Same(first, manager.ActiveWorkspace);
        Assert.Equal("sample-copy-2", copy.StackName);
        Assert.Equal(state.Yaml, copy.Yaml);
        Assert.Equal(SwarmStackDeployState.Draft, copy.DeployState);
        Assert.Empty(copy.DeployedServiceIds);
        Assert.Null(copy.LastDeployedAt);

        ConnectionWorkspaceViewModel AddWorkspace(string name) => manager.AddWorkspace(
            new ConnectionProfile { Type = EndpointType.DockerContext, RuntimeKind = RuntimeKind.DockerSwarm,
                Name = name, DockerEndpoint = $"tcp://{name}:2375" },
            TestDouble.Create<IDockerService>(), activate: false);

        static SwarmStackSheetState NameStack(SheetViewModel sheet, string name)
        {
            var stack = SwarmStackSheetRegistry.GetOrCreate(sheet);
            stack.StackName = name;
            stack.Yaml = StackOptions().Yaml;
            SwarmStackSheetRegistry.Persist(sheet, stack);
            return stack;
        }
    });

    [Fact]
    public void NewStackNeverUsesPruneBeforeAnExistingStackIsApproved()
    {
        var options = StackOptions();
        var creation = SwarmStackCommandBuilder.BuildDeployArguments(options, "folder with spaces/file.yml");
        var update = SwarmStackCommandBuilder.BuildDeployArguments(options, "folder with spaces/file.yml", true);
        Assert.DoesNotContain("--prune", creation);
        Assert.Contains("--prune", update);
        Assert.Contains("folder with spaces/file.yml", update);
    }

    [Fact]
    public async Task ExistingClusterStackCannotBeUpdatedWithoutApprovalAsync()
    {
        var runner = new StackRunner("current");
        var deploy = new DockerCliSwarmStackService(runner);
        var result = await deploy.DeployAsync(StackOptions(), new ConnectionProfile());
        Assert.False(result.Success);
        Assert.DoesNotContain(runner.Commands, args => args[0] == "stack");
        Assert.Contains(runner.Commands, args => args.Contains("label=com.docker.stack.namespace=demo"));
    }

    [Fact]
    public async Task ApprovedStackMutationStopsIfServiceIdentityChangesAsync()
    {
        var runner = new StackRunner("replacement-id");
        var deploy = new DockerCliSwarmStackService(runner);
        var result = await deploy.DeployAsync(StackOptions(), new ConnectionProfile(), ["removed-old-id"], default);
        Assert.False(result.Success);
        Assert.DoesNotContain(runner.Commands, args => args[0] == "stack");
    }

    [Fact]
    public async Task NewStackDeploySendsItsYamlAndCleansTemporaryInputAsync()
    {
        var runner = new StackRunner("");
        var deploy = new DockerCliSwarmStackService(runner);
        var result = await deploy.DeployAsync(StackOptions(), new ConnectionProfile());
        Assert.True(result.Success, result.CombinedOutput);
        Assert.Equal(StackOptions().Yaml, runner.CapturedYaml);
        Assert.False(File.Exists(runner.DeploymentPath));
    }

    [Fact]
    public void RenderedStackOnlyDiscardsTheComposeProjectName()
    {
        string input = "name: transient\nservices:\n  app:\n    image: test:1\n    environment: {name: retain}\n";
        string result = DockerCliSwarmStackService.RemoveComposeProjectName(input);
        var root = ComposeYamlHelper.ParseMapping(result);
        Assert.Null(ComposeYamlHelper.GetValue(root, "name"));
        var app = ComposeYamlHelper.GetServiceMap(root, "app");
        Assert.Equal("test:1", ComposeYamlHelper.GetValue(app, "image")?.ToString());
        var environment = ComposeYamlHelper.GetMapping(ComposeYamlHelper.GetValue(app, "environment"));
        Assert.Equal("retain", ComposeYamlHelper.GetValue(environment, "name")?.ToString());
    }

    [Fact]
    public void StackConfigReadsExplicitEnvFileWithoutResolvingRelativePaths()
    {
        var args = SwarmStackCommandBuilder.BuildComposeConfigArguments("demo.yml", "local settings.env");
        Assert.Equal(new[] { "compose", "--env-file", "local settings.env", "-f", "demo.yml", "config",
            "--no-normalize", "--no-path-resolution" }, args);
    }

    [Fact]
    public void ReadinessDoesNotInventClusterStateWhenNetworkProbeFails()
    {
        var checks = SwarmReadinessPolicy.Evaluate(false, new(true, "29.0", ""), null, null, null);
        Assert.Contains(checks, row => row.Name == "Docker Engine" && row.Severity == SwarmReadinessSeverity.Blocked);
        Assert.DoesNotContain(checks, row => row.Category == "Managers");
    }

    [Fact]
    public void ReadinessRequiresAMajorityOfReachableManagers()
    {
        DockerSwarmNode[] nodes =
        [
            new() { Role = "manager", Status = "ready", ManagerStatus = "leader" },
            new() { Role = "manager", Status = "ready", ManagerStatus = "unreachable" },
            new() { Role = "manager", Status = "down", ManagerStatus = "reachable" }
        ];
        var checks = SwarmReadinessPolicy.Evaluate(true, new(true, "29.0", ""),
            SwarmClusterState.Create("active", true, "m1"), nodes, 2);
        Assert.Equal(SwarmReadinessSeverity.Blocked, Assert.Single(checks, check => check.Name == "Quorum reachability").Severity);
    }

    [Fact]
    public void MissingIngressAndDrainedNodesRemainDistinctWarnings()
    {
        var checks = SwarmReadinessPolicy.Evaluate(true, new(true, "29.0", ""),
            SwarmClusterState.Create("active", true, "m1"),
            [new DockerSwarmNode { Role = "manager", Status = "ready", ManagerStatus = "leader", Availability = "drain" }],
            2, ingressNetworkAvailable: false);
        Assert.Equal(SwarmReadinessSeverity.Warning, Assert.Single(checks, item => item.Name == "Scheduling").Severity);
        Assert.Equal(SwarmReadinessSeverity.Warning, Assert.Single(checks, item => item.Name == "Routing mesh ingress").Severity);
    }


    private static SwarmStackDeploymentOptions StackOptions() => new()
    {
        StackName = "demo",
        Yaml = "services:\n  web:\n    image: alpine:3\n"
    };

    private sealed class StackRunner(string visibleService) : ISwarmStackCommandRunner
    {
        public List<string[]> Commands { get; } = [];
        public string? CapturedYaml { get; private set; }
        public string? DeploymentPath { get; private set; }

        public async Task<SwarmStackCommandResult> RunAsync(IReadOnlyList<string> arguments,
            ConnectionProfile profile, string? workingDirectory, CancellationToken cancellationToken)
        {
            Commands.Add(arguments.ToArray());
            if (arguments[0] == "service")
                return new(true, 0, visibleService, "");
            if (arguments.Count < 2 || arguments[0] != "stack" || arguments[1] != "deploy")
                throw new InvalidOperationException($"Unexpected command {string.Join(' ', arguments)}");

            int fileArgument = Array.IndexOf(arguments.ToArray(), "-c");
            DeploymentPath = arguments[fileArgument + 1];
            CapturedYaml = await File.ReadAllTextAsync(DeploymentPath, cancellationToken);
            return new(true, 0, "fixture deployed", "");
        }
    }
}
