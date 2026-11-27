using System.Reflection;
using DockerDiagram.ApplicationServices;
using DockerDiagram.Contracts;
using DockerDiagram.Models;
using DockerDiagram.ViewModels;

namespace DockerDiagram.Tests;

public sealed class ComposeYamlHelperTests
{
    [Fact]
    public void ShortVolumeSyntaxPreservesSourceTargetAndAnonymousMounts()
    {
        {
            (string value, string expectedSource, string expectedTarget)[] cases =
            [
                ("cache:/var/cache/app", "cache", "/var/cache/app"),
                ("cache:/var/cache/app:ro", "cache", "/var/cache/app"),
                ("C:\\\\host\\config:/etc/app:rw", "C:\\\\host\\config", "/etc/app")
            ];

            Assert.All(cases, testCase =>
            {
                var (value, expectedSource, expectedTarget) = testCase;
                VolumeMountInfo mount = Assert.Single(ComposeYamlHelper.ToVolumeMounts(value));

                Assert.Equal(expectedSource, mount.Source);
                Assert.Equal(expectedTarget, mount.Target);
                Assert.Equal(ContainerMountParser.IsBindSource(expectedSource) ? MountKind.Bind : MountKind.Volume, mount.Kind);
                Assert.Equal(value.EndsWith(":ro", StringComparison.OrdinalIgnoreCase), mount.ReadOnly);
            });
        }

        {
            VolumeMountInfo mount = Assert.Single(ComposeYamlHelper.ToVolumeMounts("/var/lib/app"));

            Assert.Equal(MountKind.Volume, mount.Kind);
            Assert.Equal(string.Empty, mount.Source);
            Assert.Equal("/var/lib/app", mount.Target);
        }
    }

    [Fact]
    public void HelperProjectsEnvironmentPortsAndCaseInsensitiveServiceYaml()
    {
        Assert.Null(ComposeYamlHelper.ParseMapping("services: [unterminated"));

        Dictionary<object, object>? root = ComposeYamlHelper.ParseMapping("""
            environment:
              ASPNETCORE_ENVIRONMENT: Production
              INHERITED:
            ports:
              - target: 80
                published: 8080
                protocol: tcp
                host_ip: 127.0.0.1
            services:
              API:
                image: example/api:2
                x-company-setting: keep-me
            networks:
              backend:
                ipv4_address: 10.30.0.12
                ipv6_address: fd00::12
                aliases: [api, internal-api]
                driver_opts:
                  com.example.option: enabled
            """);

        List<string> environment = ComposeYamlHelper.ToEnvironmentList(
            ComposeYamlHelper.GetValue(root, "environment"));
        List<string> ports = ComposeYamlHelper.ToPortBindingList(
            ComposeYamlHelper.GetValue(root, "ports"));
        string serviceYaml = ComposeYamlHelper.GetServiceYaml(root, "api");
        var network = ComposeYamlHelper.GetNetworkOptions(
            ComposeYamlHelper.GetValue(root, "networks"),
            "backend");

        Assert.Contains("ASPNETCORE_ENVIRONMENT=Production", environment);
        Assert.Contains("INHERITED", environment);
        Assert.Equal(["127.0.0.1:8080:80/tcp"], ports);
        Assert.Contains("image: example/api:2", serviceYaml, StringComparison.Ordinal);
        Assert.Contains("x-company-setting: keep-me", serviceYaml, StringComparison.Ordinal);
        Assert.Equal("10.30.0.12", network.StaticIPv4);
        Assert.Equal("fd00::12", network.StaticIPv6);
        Assert.Equal(["api", "internal-api"], network.Aliases);
        Assert.Equal("enabled", network.DriverOptions["com.example.option"]);
    }

    [Fact]
    public void HelperPreservesSupportedMountOptionsAndIgnoresUnsupportedTypes()
    {
        Dictionary<object, object>? root = ComposeYamlHelper.ParseMapping("""
            volumes:
              - data:/var/lib/app:ro
              - type: bind
                source: ./config
                target: /etc/app
                bind:
                  propagation: rshared
              - type: tmpfs
                target: /run/cache
                tmpfs:
                  size: 64m
                  mode: 1770
              - type: secret
                source: api-token
                target: /run/token
            tmpfs:
              - /run
              - /cache:size=32m,mode=1750,ro
            """);

        List<VolumeMountInfo> mounts = ComposeYamlHelper.ToVolumeMounts(
            ComposeYamlHelper.GetValue(root, "volumes"));
        List<ContainerMountSpec> serviceTmpfs = ComposeYamlHelper.ToTmpfsMounts(
            ComposeYamlHelper.GetValue(root, "tmpfs"));

        Assert.Equal(3, mounts.Count);
        Assert.Equal(MountKind.Volume, mounts[0].Kind);
        Assert.True(mounts[0].ReadOnly);
        Assert.Equal(MountKind.Bind, mounts[1].Kind);
        Assert.Equal("rshared", mounts[1].BindPropagation);
        Assert.Equal(MountKind.Tmpfs, mounts[2].Kind);
        Assert.Equal(64L * 1024 * 1024, mounts[2].TmpfsSizeBytes);
        Assert.Equal(Convert.ToUInt32("1770", 8), mounts[2].TmpfsMode);
        Assert.Equal(2, serviceTmpfs.Count);
        Assert.Equal("/cache", serviceTmpfs[1].Target);
        Assert.Equal(32L * 1024 * 1024, serviceTmpfs[1].TmpfsSizeBytes);
        Assert.True(serviceTmpfs[1].ReadOnly);
    }

}

public sealed class ComposeMountExportTests
{
    [Fact]
    public void ExportReplacesImportedMountKeysWithCurrentStructuredMountState()
    {
        using IDockerService dockerService = DispatchProxy.Create<IDockerService, TrackingDockerServiceProxy>();
        IDialogService dialogService = DispatchProxy.Create<IDialogService, LenientDialogServiceProxy>();
        using var sheet = new SheetViewModel("Compose", new ConnectionProfile(), dockerService, dialogService)
        {
            ComposeRawYaml = "name: preserved-project\nservices: {}\nvolumes:\n  old-data: {}\nnetworks:\n  old-net: {}\nx-root: keep-root\n"
        };
        var container = new NodeViewModel(dockerService, dockerService, dialogService)
        {
            Type = NodeType.Container,
            Name = "app",
            ImageName = "alpine:latest",
            ComposeServiceName = "app",
            ComposeRawServiceYaml = "image: alpine:old\nvolumes:\n  - old-data:/old\ntmpfs:\n  - /old-cache\nx-preserved: keep-me\n",
            ParentSheet = sheet
        };
        sheet.Nodes.Add(container);
        sheet.AddGroup(new GroupViewModel(
            100,
            100,
            300,
            200,
            dockerService,
            dialogService,
            "frontend",
            GroupType.Network)
        {
            Driver = "bridge"
        });
        sheet.SynchronizeContainerMounts(
            container,
            [
                new ContainerMountSpec { Kind = MountKind.Volume, Source = "current-data", Target = "/data" },
                new ContainerMountSpec { Kind = MountKind.Tmpfs, Target = "/cache", TmpfsSizeBytes = 4096 }
            ]);

        Dictionary<object, object> service = ExportService(sheet, "app");
        List<VolumeMountInfo> mounts = ComposeYamlHelper.ToVolumeMounts(
            ComposeYamlHelper.GetValue(service, "volumes"));

        Assert.Null(ComposeYamlHelper.GetValue(service, "tmpfs"));
        Assert.Equal("keep-me", ComposeYamlHelper.GetValue(service, "x-preserved")?.ToString());
        Assert.Contains(mounts, mount =>
            mount.Kind == MountKind.Volume &&
            mount.Source == "current-data" &&
            mount.Target == "/data");
        Assert.Contains(mounts, mount =>
            mount.Kind == MountKind.Tmpfs &&
            mount.Target == "/cache");
        Assert.DoesNotContain(mounts, mount => mount.Target is "/old" or "/old-cache");
        Dictionary<object, object> root =
            ComposeYamlHelper.ParseMapping(GenerateYaml(sheet))!;
        Assert.NotNull(ComposeYamlHelper.GetNetworkMap(root, "frontend"));
        Assert.Null(ComposeYamlHelper.GetNetworkMap(root, "old-net"));
        Assert.Equal("keep-root", ComposeYamlHelper.GetValue(root, "x-root")?.ToString());

    }

    private static Dictionary<object, object> ExportService(SheetViewModel sheet, string serviceName)
    {
        Dictionary<object, object> root = ComposeYamlHelper.ParseMapping(GenerateYaml(sheet))!;
        return ComposeYamlHelper.GetServiceMap(root, serviceName)!;
    }

    private static string GenerateYaml(SheetViewModel sheet)
    {
        MethodInfo generateYaml = typeof(ComposeExportService).GetMethod(
            "GenerateYaml",
            BindingFlags.NonPublic | BindingFlags.Static)!;
        return (string)generateYaml.Invoke(null, [sheet])!;
    }
}
