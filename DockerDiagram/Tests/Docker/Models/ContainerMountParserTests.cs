using Docker.DotNet.Models;
using DockerDiagram.ApplicationServices;
using DockerDiagram.Models;

namespace DockerDiagram.Tests;

public sealed class ContainerMountParserTests
{
    [Fact]
    public void LegacySyntaxClassifiesNamedBindUncAndAnonymousMounts()
    {
        ContainerMountSpec named = ContainerMountParser.ParseLegacy("data:/data:ro");
        ContainerMountSpec windows = ContainerMountParser.ParseLegacy("C:\\host\\data:/host:rw");
        ContainerMountSpec unc = ContainerMountParser.ParseLegacy("\\\\server\\share:/unc:ro");
        ContainerMountSpec anonymous = ContainerMountParser.ParseLegacy("/anonymous");

        Assert.Equal((MountKind.Volume, "data", "/data", true),
            (named.Kind, named.Source, named.Target, named.ReadOnly));
        Assert.Equal((MountKind.Bind, "C:\\host\\data", "/host", false),
            (windows.Kind, windows.Source, windows.Target, windows.ReadOnly));
        Assert.Equal((MountKind.Bind, "\\\\server\\share", "/unc", true),
            (unc.Kind, unc.Source, unc.Target, unc.ReadOnly));
        Assert.Equal((MountKind.Volume, string.Empty, "/anonymous", false),
            (anonymous.Kind, anonymous.Source, anonymous.Target, anonymous.ReadOnly));
    }

    [Fact]
    public void DockerRunParserPreservesOptionsAndRejectsUnsafeOrAmbiguousMounts()
    {
        List<ContainerMountSpec> mounts = ContainerMountParser.ParseDockerRunTokens(
        [
            "docker", "run",
            "-vdata:/data:ro",
            "--mount", "type=bind,source=C:\\host,target=/host,readonly,bind-propagation=rshared",
            "--tmpfs=/cache:size=2g,mode=1755,ro",
            "alpine"
        ]);

        Assert.Collection(
            mounts,
            volume =>
            {
                Assert.Equal(MountKind.Volume, volume.Kind);
                Assert.True(volume.ReadOnly);
            },
            bind =>
            {
                Assert.Equal(MountKind.Bind, bind.Kind);
                Assert.Equal("rshared", bind.BindPropagation);
                Assert.True(bind.ReadOnly);
            },
            tmpfs =>
            {
                Assert.Equal(MountKind.Tmpfs, tmpfs.Kind);
                Assert.Equal(2L * 1024 * 1024 * 1024, tmpfs.TmpfsSizeBytes);
                Assert.Equal(Convert.ToUInt32("1755", 8), tmpfs.TmpfsMode);
                Assert.True(tmpfs.ReadOnly);
            });

        Assert.Contains(
            "/shared",
            Assert.Throws<FormatException>(() =>
                ContainerMountParser.ParseDockerRunTokens(
                [
                    "docker", "run",
                    "--volume", "data:/shared",
                    "--tmpfs", "/shared",
                    "alpine"
                ])).Message,
            StringComparison.Ordinal);
        Assert.Throws<FormatException>(() =>
            ContainerMountParser.ParseDockerRunTokens(
                ["docker", "run", "-v", "./relative:/data", "alpine"]));
        Assert.Throws<FormatException>(() =>
            ContainerMountParser.ParseDockerRunTokens(
                ["docker", "run", "-v", "data:relative", "alpine"]));
        Assert.Throws<FormatException>(() =>
            ContainerMountParser.ParseLongMount(
                "type=secret,source=token,target=/run/token"));
        Assert.Equal(
            2L * 1024 * 1024 * 1024 * 1024,
            ContainerMountParser.ParseByteSize("2TiB"));
        Assert.Throws<FormatException>(() =>
            ContainerMountParser.ParseByteSize("12 elephants"));
    }

    [Fact]
    public void HostPathDetectionAndComparisonRespectWindowsLinuxAndRelativeRules()
    {
        Assert.True(ContainerMountParser.IsAbsoluteHostPath("\\\\server\\share"));
        Assert.True(ContainerMountParser.IsAbsoluteHostPath("\\\\?\\C:\\data"));
        Assert.True(ContainerMountParser.IsAbsoluteHostPath("C:\\data"));
        Assert.True(ContainerMountParser.IsAbsoluteHostPath("/srv/data"));
        Assert.False(ContainerMountParser.IsAbsoluteHostPath("./data"));
        Assert.False(ContainerMountParser.IsAbsoluteHostPath("../data"));
        Assert.False(ContainerMountParser.IsAbsoluteHostPath("named-volume"));

        Assert.True(ContainerMountParser.HostPathsEqual("C:\\Data\\", "c:\\data"));
        Assert.True(ContainerMountParser.HostPathsEqual(
            "\\\\SERVER\\Share",
            "\\\\server\\share\\"));
        Assert.False(ContainerMountParser.HostPathsEqual("/srv/Data", "/srv/data"));
    }

    [Fact]
    public void InspectMapperRestoresAdvancedOptionsByContainerTarget()
    {
        var actual = new[]
        {
            new MountPoint { Type = "volume", Name = "data", Source = "/docker/volumes/data", Destination = "/data", RW = false },
            new MountPoint { Type = "bind", Source = "C:\\host-normalized", Destination = "/host", RW = true },
            new MountPoint { Type = "tmpfs", Destination = "/run/cache", RW = true }
        };
        var configured = new[]
        {
            new Mount { Type = "volume", Source = "data", Target = "/data", VolumeOptions = new VolumeOptions { NoCopy = true } },
            new Mount { Type = "bind", Source = "C:\\host", Target = "/host", BindOptions = new BindOptions { Propagation = "rshared" } },
            new Mount { Type = "tmpfs", Target = "/run/cache", TmpfsOptions = new TmpfsOptions { SizeBytes = 4096, Mode = Convert.ToUInt32("1770", 8) } }
        };

        List<ContainerMountSpec> mounts = ContainerMountMapper.FromInspect(actual, configured);

        Assert.True(mounts[0].VolumeNoCopy);
        Assert.True(mounts[0].ReadOnly);
        Assert.Equal("rshared", mounts[1].BindPropagation);
        Assert.Equal(4096, mounts[2].TmpfsSizeBytes);
        Assert.Equal(Convert.ToUInt32("1770", 8), mounts[2].TmpfsMode);
    }
}
