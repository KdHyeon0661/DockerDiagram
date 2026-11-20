using System.Reflection;
using DockerDiagram.ApplicationServices;
using DockerDiagram.Contracts;
using DockerDiagram.Models;
using DockerDiagram.ViewModels;

namespace DockerDiagram.Tests;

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
