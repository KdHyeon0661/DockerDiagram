using DockerDiagram.ApplicationServices;
using DockerDiagram.Contracts;
using DockerDiagram.Infrastructure;
using DockerDiagram.Models;
using DockerDiagram.ViewModels;

namespace DockerDiagram.Tests;

public sealed class ComposeTests
{
    [Fact]
    public void YamlServiceNamesStayCaseSensitive()
    {
        var map = ComposeYamlHelper.ParseMapping("""
            services:
              API: {image: alpine:3}
              api: {image: busybox:1}
            """)!;
        Assert.Equal("alpine:3", ComposeYamlHelper.GetValue(ComposeYamlHelper.GetServiceMap(map, "API"), "image"));
        Assert.Equal("busybox:1", ComposeYamlHelper.GetValue(ComposeYamlHelper.GetServiceMap(map, "api"), "image"));
    }

    [Fact]
    public void EnvironmentAndCommandSurviveComposeMapping()
    {
        var service = ComposeYamlHelper.ParseMapping("""
            environment: {URL: 'http://internal:8080/?a=b'}
            command: ['web server', '--port', '9000']
            """)!;
        Assert.Equal("URL=http://internal:8080/?a=b",
            Assert.Single(ComposeYamlHelper.ToEnvironmentList(ComposeYamlHelper.GetValue(service, "environment"))));
        string command = ComposeYamlHelper.ReadContainerCommand(ComposeYamlHelper.GetValue(service, "command"));
        Assert.Equal(new[] { "web server", "--port", "9000" }, DockerApiService.ParseCommandArguments(command));
    }

    [Fact]
    public void MappedMountsRetainNamedVolumeAndBindMountOptions()
    {
        var service = ComposeYamlHelper.ParseMapping("""
            volumes:
              - type: volume
                source: warehouse
                target: /data
                volume: {nocopy: true}
              - type: bind
                source: ./config
                target: /etc/service
                read_only: true
            """)!;
        var mounts = ComposeYamlHelper.ToVolumeMounts(ComposeYamlHelper.GetValue(service, "volumes"));
        var named = Assert.Single(mounts, item => item.Kind == MountKind.Volume);
        var bind = Assert.Single(mounts, item => item.Kind == MountKind.Bind);
        Assert.True(named.VolumeNoCopy);
        Assert.Equal("/data", named.Target);
        Assert.Equal("./config", bind.Source);
        Assert.True(bind.ReadOnly);

        var compact = ComposeYamlHelper.ToVolumeMounts(new List<object> { "/tmp/work", "logs:/var/log/app:ro" });
        Assert.Equal(2, compact.Count);
        var anonymous = compact[0];
        Assert.Empty(anonymous.Source);
        Assert.Equal("/tmp/work", anonymous.Target);
        Assert.Equal("logs", compact[1].Source);
        Assert.Equal("/var/log/app", compact[1].Target);
        Assert.True(compact[1].ReadOnly);
    }

    [Fact]
    public void NetworkAddressesAndAliasesAreMappedUnderTheNamedNetwork()
    {
        var service = ComposeYamlHelper.ParseMapping("""
            networks:
              private: {ipv4_address: 10.3.0.40, aliases: [internal]}
              public: {ipv4_address: 10.4.0.20}
            """)!;
        var options = ComposeYamlHelper.GetNetworkOptions(ComposeYamlHelper.GetValue(service, "networks"), "private");
        Assert.Equal("10.3.0.40", options.StaticIPv4);
        Assert.Equal(new[] { "internal" }, options.Aliases);
        var publicOptions = ComposeYamlHelper.GetNetworkOptions(ComposeYamlHelper.GetValue(service, "networks"), "public");
        Assert.Equal("10.4.0.20", publicOptions.StaticIPv4);
        Assert.Empty(publicOptions.Aliases);
    }

    [Fact]
    public void ComposeExportUsesEditedConnectionsAndMounts()
    {
        using var disk = new ScenarioDirectory();
        using var context = new TestSheet();
        var app = NamedService(context, "frontend");
        var database = NamedService(context, "backend");
        context.Sheet.ComposeRawYaml = """
            include:
              - shared.yaml
              - path: [base.yaml, override.yaml]
                project_directory: services
                env_file: [common.env, service.env]
            services:
              frontend: {image: alpine:3}
              backend: {image: alpine:3}
            """;
        context.Sheet.ComposeSourceDirectory = disk.Root;
        app.ComposeRawServiceYaml = """
            depends_on:
              backend: {condition: service_started}
              db: {condition: service_healthy, restart: true}
            volumes: [orphan:/old]
            x-owned: keep
            """;
        Assert.True(context.Sheet.TryAddDirectedConnection(app, database, RelationType.Dependency));
        var before = ComposeYamlHelper.GetServiceMap(Export(context.Sheet), "frontend");
        var originalDependencies = ComposeYamlHelper.GetMapping(ComposeYamlHelper.GetValue(before, "depends_on"));
        Assert.Equal("service_started", Condition(originalDependencies, "backend"));
        Assert.Equal("service_healthy", Condition(originalDependencies, "db"));

        context.Sheet.Connectors.Remove(Assert.Single(context.Sheet.Connectors));
        context.Sheet.SynchronizeContainerMounts(app, [new() { Kind = MountKind.Volume, Source = "assets", Target = "/data" }]);

        Directory.CreateDirectory(disk.PathFor("export"));
        string output = disk.PathFor("export/compose.yaml");
        var dialogs = TestDouble.Create<IDialogService>((method, _) =>
            method.Name == nameof(IDialogService.ShowSaveFileDialog) ? output : null);
        ComposeExportService.ExportToCompose(context.Sheet, dialogs);
        var root = ComposeYamlHelper.ParseMapping(File.ReadAllText(output));
        var includes = Assert.IsType<List<object>>(ComposeYamlHelper.GetValue(root, "include"));
        Assert.Equal("../shared.yaml", includes[0]);
        var include = ComposeYamlHelper.GetMapping(includes[1]);
        Assert.Equal(new[] { "../base.yaml", "../override.yaml" },
            ComposeYamlHelper.ToStringList(ComposeYamlHelper.GetValue(include, "path")));
        Assert.Equal("../services", ComposeYamlHelper.GetValue(include, "project_directory"));
        Assert.Equal(new[] { "../common.env", "../service.env" },
            ComposeYamlHelper.ToStringList(ComposeYamlHelper.GetValue(include, "env_file")));
        var after = ComposeYamlHelper.GetServiceMap(root, "frontend");
        var remainingDependencies = ComposeYamlHelper.GetMapping(ComposeYamlHelper.GetValue(after, "depends_on"));
        Assert.Null(ComposeYamlHelper.GetValue(remainingDependencies, "backend"));
        Assert.Equal("service_healthy", Condition(remainingDependencies, "db"));
        var includedDependency = ComposeYamlHelper.GetMapping(ComposeYamlHelper.GetValue(remainingDependencies, "db"));
        Assert.Equal("true", ComposeYamlHelper.GetValue(includedDependency, "restart")?.ToString(), ignoreCase: true);
        Assert.Equal("keep", ComposeYamlHelper.GetValue(after, "x-owned"));
        var mount = Assert.Single(ComposeYamlHelper.ToVolumeMounts(ComposeYamlHelper.GetValue(after, "volumes")));
        Assert.Equal(("/data", "assets"), (mount.Target, mount.Source));

        static object? Condition(Dictionary<object, object>? dependencies, string name) =>
            ComposeYamlHelper.GetValue(ComposeYamlHelper.GetMapping(ComposeYamlHelper.GetValue(dependencies, name)), "condition");
    }

    [Fact]
    public void ProjectIdentityIncludesOrderOfOverrideFiles()
    {
        var first = DockerComposeProject.CreateIdentityKey("Compose", "repo", "/srv", "/srv/base.yml,/srv/live.yml");
        var second = DockerComposeProject.CreateIdentityKey("Compose", "repo", "/srv", "/srv/live.yml,/srv/base.yml");
        Assert.NotEqual(first, second);
    }

    [Fact]
    public void ComposeCliPinsTheTargetAndKeepsFilePathsInOneArgument()
    {
        using var root = new ScenarioDirectory();
        string file = root.Write("my compose.yml", "services: {}");
        var target = new ConnectionProfile { Type = EndpointType.DockerContext, DockerContextName = "isolated" };
        var command = DockerComposeCliService.CreateStartInfo(file, target, "run-test");
        Assert.Equal(root.Root, command.WorkingDirectory);
        Assert.Equal("isolated", command.Environment["DOCKER_CONTEXT"]);
        Assert.Contains(file, command.ArgumentList);
        Assert.Contains("--no-recreate", command.ArgumentList);
    }

    [Fact]
    public void MissingComposeInputStopsCommandConstruction()
    {
        using var root = new ScenarioDirectory();
        Assert.Throws<FileNotFoundException>(() =>
            DockerComposeCliService.CreateStartInfo(root.PathFor("not-found.yml"), new ConnectionProfile()));
    }

    [Fact]
    public void BuiltInTemplateReferencesResolveWithinEachTemplate()
    {
        var templates = StackTemplateCatalog.LoadBuiltIn();
        Assert.NotEmpty(templates);
        Assert.Equal(templates.Count, templates.Select(t => t.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        foreach (var template in templates)
        {
            Assert.NotEmpty(template.Containers);
            var containers = template.Containers.Select(c => c.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var volumes = template.Volumes.Select(v => v.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
            Assert.All(template.Containers.SelectMany(c => c.VolumeMounts), mount => Assert.Contains(mount.Volume, volumes));
            Assert.All(template.Dependencies, dependency =>
            {
                Assert.Contains(dependency.Source, containers);
                Assert.Contains(dependency.Target, containers);
            });
        }
    }

    [Fact]
    public async Task DiagramOnlyTemplateSubstitutesValuesWithoutCallingDockerAsync()
    {
        using var context = new TestSheet();
        var template = new StackTemplateDefinition
        {
            Id = "sample", Name = "sample",
            Variables = [new() { Key = "IMAGE_TAG", DefaultValue = "3" }],
            Containers = [new() { Key = "worker", Name = "${PROJECT}-worker", Image = "alpine:${IMAGE_TAG}" }]
        };
        var service = new StackTemplateDeploymentService(context.Engine, context.Dialogs);
        var application = await service.ApplyAsync(template, new StackTemplateDeploymentOptions
            { ProjectName = "studio", DeployToDocker = false }, context.Sheet, 40, 60);
        var node = Assert.Single(application.Nodes);
        Assert.Equal("alpine:3", node.ImageName);
        Assert.Equal("studio-worker", node.Name);
        Assert.Contains(node, context.Sheet.Nodes);
    }

    [Fact]
    public void UserCancelAndApplicationShutdownKeepTheirOwnCause()
    {
        using var stopped = new CancellationTokenSource();
        using var appOperation = new StackTemplateDeploymentCancellation(stopped.Token);
        using var userOperation = new StackTemplateDeploymentCancellation();
        stopped.Cancel();
        Assert.True(appOperation.IsCancellationRequested);
        Assert.False(appOperation.WasCanceledByUser);
        Assert.True(userOperation.RequestCancellation());
        Assert.True(userOperation.IsCancellationRequested);
        Assert.True(userOperation.WasCanceledByUser);
        Assert.False(userOperation.RequestCancellation());
    }

    private static NodeViewModel NamedService(TestSheet context, string name)
    {
        var node = context.Container(name);
        node.ImageName = "alpine:3";
        node.ComposeServiceName = name;
        return node;
    }

    private static Dictionary<object, object> Export(SheetViewModel sheet) =>
        ComposeYamlHelper.ParseMapping(
            TestAccess.Call<string>(typeof(ComposeExportService), "GenerateYaml", null, sheet))!;
}
