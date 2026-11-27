using System.IO;
using System.Reflection;
using System.Text.Json;
using DockerDiagram.ApplicationServices;
using DockerDiagram.Contracts;
using DockerDiagram.Models;
using DockerDiagram.ViewModels;
using DockerDiagram.Infrastructure;

namespace DockerDiagram.Tests;

public sealed class FileServiceTests
{
    [Fact]
    public void UserDataProtectionRoundTripsAndLoadsLegacyPlaintext()
    {
        const string secret = "DATABASE_PASSWORD=correct-horse-battery-staple";

        string protectedValue = UserDataProtection.Protect(secret);

        Assert.StartsWith(UserDataProtection.Prefix, protectedValue);
        Assert.DoesNotContain("correct-horse-battery-staple", protectedValue, StringComparison.Ordinal);
        Assert.Equal(secret, UserDataProtection.Unprotect(protectedValue));
        Assert.Equal(
            "PLAIN_VALUE=legacy",
            UserDataProtection.Unprotect("PLAIN_VALUE=legacy"));
    }

    [Fact]
    public async Task SaveAndLoadProtectsSensitiveFieldsAndRestoresTheirValues()
    {
        string directory = CreateTestDirectory();
        string path = Path.Combine(directory, "protected.vdm");
        string previousLastPath = DockerDiagram.Properties.Settings.Default.LastFilePath;
        using IDockerService dockerService = DispatchProxy.Create<IDockerService, TrackingDockerServiceProxy>();
        IDialogService dialogService = DispatchProxy.Create<IDialogService, LenientDialogServiceProxy>();
        using var factory = new DockerServiceFactory(_ =>
            DispatchProxy.Create<IDockerService, TrackingDockerServiceProxy>());
        using var main = new MainViewModel(dockerService, dialogService, factory);
        SheetViewModel sheet = main.ActiveSheet!;
        sheet.ComposeRawYaml = "services:\n  api:\n    environment:\n      API_TOKEN: compose-secret";
        sheet.Nodes.Add(new NodeViewModel(dockerService, dockerService, dialogService)
        {
            Type = NodeType.Container,
            Name = "api",
            EnvironmentVariables = new List<string> { "API_TOKEN=environment-secret" },
            ComposeRawServiceYaml = "environment:\n  API_TOKEN: service-secret",
            ComposeRawVolumeYaml = "driver_opts:\n  password: volume-secret"
        });
        sheet.Groups.Add(new GroupViewModel(0, 0, 300, 200, dockerService, dialogService, "backend", GroupType.Network)
        {
            ParentSheet = sheet,
            ComposeRawNetworkYaml = "driver_opts:\n  password: network-secret"
        });

        try
        {
            DiagramSaveResult saveResult = FileService.QuickSaveWithResult(main, path);
            Assert.True(saveResult.Success, saveResult.ErrorMessage);

            string savedJson = File.ReadAllText(path);
            Assert.Contains(UserDataProtection.Prefix, savedJson, StringComparison.Ordinal);
            Assert.DoesNotContain("compose-secret", savedJson, StringComparison.Ordinal);
            Assert.DoesNotContain("environment-secret", savedJson, StringComparison.Ordinal);
            Assert.DoesNotContain("service-secret", savedJson, StringComparison.Ordinal);
            Assert.DoesNotContain("volume-secret", savedJson, StringComparison.Ordinal);
            Assert.DoesNotContain("network-secret", savedJson, StringComparison.Ordinal);

            bool loaded = await FileService.LoadDiagramFromPathAsync(
                main,
                path,
                dockerService,
                dockerService,
                dockerService,
                dialogService);

            Assert.True(loaded);
            Assert.Contains("compose-secret", main.ActiveSheet!.ComposeRawYaml, StringComparison.Ordinal);
            NodeViewModel restoredNode = Assert.Single(main.ActiveSheet.Nodes);
            Assert.Contains("API_TOKEN=environment-secret", restoredNode.EnvironmentVariables);
            Assert.Contains("service-secret", restoredNode.ComposeRawServiceYaml, StringComparison.Ordinal);
            Assert.Contains("volume-secret", restoredNode.ComposeRawVolumeYaml, StringComparison.Ordinal);
            Assert.Contains("network-secret", Assert.Single(main.ActiveSheet.Groups).ComposeRawNetworkYaml, StringComparison.Ordinal);
        }
        finally
        {
            DockerDiagram.Properties.Settings.Default.LastFilePath = previousLastPath;
            DockerDiagram.Properties.Settings.Default.Save();
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void CurrentFormatPersistsSwarmTopologyAndConnectionCompatibility()
    {
        var file = new DiagramFile
        {
            Sheets =
            {
                new SheetData
                {
                    RuntimeKind = RuntimeKind.DockerSwarm,
                    Nodes =
                    {
                        new NodeData
                        {
                            Name = "Published 8080/tcp",
                            ResourceKind = RuntimeResourceKind.SwarmExternalTraffic,
                            IsAutoGeneratedSwarmTopologyNode = true
                        }
                    }
                }
            }
        };

        DiagramFile? restored = JsonSerializer.Deserialize<DiagramFile>(JsonSerializer.Serialize(file));

        Assert.Equal(DiagramFile.CurrentVersion, file.Version);
        Assert.True(restored!.Sheets.Single().Nodes.Single().IsAutoGeneratedSwarmTopologyNode);

        var publishedPort = new ConnectionData
        {
            RelationType = RelationType.SwarmPublishedPort,
            PublishedPort = string.Empty,
            TargetPort = "53",
            Protocol = "udp",
            PublishMode = "host"
        };
        ConnectionData? restoredPort = JsonSerializer.Deserialize<ConnectionData>(
            JsonSerializer.Serialize(publishedPort));
        ConnectionData? legacyPort = JsonSerializer.Deserialize<ConnectionData>(
            """{ "RelationType": 4, "PublishedPort": "8080", "TargetPort": "80", "Protocol": "tcp" }""");
        Assert.Equal("host", restoredPort!.PublishMode);
        Assert.Equal(string.Empty, restoredPort.PublishedPort);
        Assert.Equal("ingress", legacyPort!.PublishMode);

        var resourceReference = new ConnectionData
        {
            RelationType = RelationType.SwarmConfigReference,
            SwarmReferenceTarget = "/etc/app/config.yml",
            SwarmReferenceUid = "1000",
            SwarmReferenceGid = "app",
            SwarmReferenceMode = "0400"
        };
        ConnectionData? restoredReference = JsonSerializer.Deserialize<ConnectionData>(
            JsonSerializer.Serialize(resourceReference));
        ConnectionData? legacyReference = JsonSerializer.Deserialize<ConnectionData>(
            """{ "RelationType": 5 }""");
        Assert.Equal("/etc/app/config.yml", restoredReference!.SwarmReferenceTarget);
        Assert.Equal("1000", restoredReference.SwarmReferenceUid);
        Assert.Equal("app", restoredReference.SwarmReferenceGid);
        Assert.Equal("0400", restoredReference.SwarmReferenceMode);
        Assert.Equal("0", legacyReference!.SwarmReferenceUid);
        Assert.Equal("0", legacyReference.SwarmReferenceGid);
        Assert.Equal("0444", legacyReference.SwarmReferenceMode);
    }

    [Fact]
    public void SheetSynchronizationModeRoundTripsAndLegacySheetDefaultsToSynchronized()
    {
        var sheet = new SheetData
        {
            SyncParticipation = SheetSyncParticipation.Excluded
        };

        SheetData? restored = JsonSerializer.Deserialize<SheetData>(JsonSerializer.Serialize(sheet));
        SheetData? legacy = JsonSerializer.Deserialize<SheetData>("{}");

        Assert.Equal(SheetSyncParticipation.Excluded, restored!.SyncParticipation);
        Assert.Equal(SheetSyncParticipation.Included, legacy!.SyncParticipation);
    }

    [Fact]
    public void AtomicWriteReplacesValidFileAndPreservesItOnInvalidJson()
    {
        string directory = CreateTestDirectory();
        string path = Path.Combine(directory, "diagram.vdm");

        try
        {
            var first = new DiagramFile
            {
                Version = DiagramFile.CurrentVersion,
                ActiveSheetIndex = 0,
                Sheets =
                {
                    new SheetData
                    {
                        Title = "First",
                        MapWidth = 2400,
                        MapHeight = 1800,
                        Scale = 1.25,
                        Nodes =
                        {
                            new NodeData
                            {
                                Id = "node-1",
                                Name = "web",
                                Type = NodeType.Container,
                                X = 120,
                                Y = 240
                            }
                        }
                    }
                }
            };

            DiagramSaveResult firstResult = FileService.WriteValidatedFileAtomically(
                path,
                JsonSerializer.Serialize(first));

            Assert.True(firstResult.Success, firstResult.ErrorMessage);

            var second = new DiagramFile
            {
                Version = DiagramFile.CurrentVersion,
                Sheets = { new SheetData { Title = "Second" } }
            };

            DiagramSaveResult secondResult = FileService.WriteValidatedFileAtomically(
                path,
                JsonSerializer.Serialize(second));

            Assert.True(secondResult.Success, secondResult.ErrorMessage);
            Assert.False(File.Exists(path + ".bak"));

            var third = new DiagramFile
            {
                Version = DiagramFile.CurrentVersion,
                Sheets =
                {
                    new SheetData
                    {
                        Title = "Third",
                        Scale = 1.25,
                        HasViewportCenter = true,
                        ViewportCenterX = 480,
                        ViewportCenterY = 360
                    }
                }
            };

            DiagramSaveResult thirdResult = FileService.WriteValidatedFileAtomically(
                path,
                JsonSerializer.Serialize(third));

            Assert.True(thirdResult.Success, thirdResult.ErrorMessage);

            DiagramFile? restored = JsonSerializer.Deserialize<DiagramFile>(File.ReadAllText(path));

            Assert.NotNull(restored);
            Assert.Equal(DiagramFile.CurrentVersion, restored.Version);
            SheetData restoredSheet = restored.Sheets.Single();
            Assert.Equal("Third", restoredSheet.Title);
            Assert.True(restoredSheet.HasViewportCenter);
            Assert.Equal(480, restoredSheet.ViewportCenterX);
            Assert.Equal(360, restoredSheet.ViewportCenterY);
            Assert.False(File.Exists(path + ".bak"));

            string[] originalContents = [File.ReadAllText(path), "original-content"];
            Assert.All(originalContents, originalContent =>
            {
                File.WriteAllText(path, originalContent);
                DiagramSaveResult result = FileService.WriteValidatedFileAtomically(path, "{ invalid json");

                Assert.False(result.Success);
                Assert.Equal(originalContent, File.ReadAllText(path));
                Assert.False(File.Exists(path + ".bak"));
                Assert.Empty(Directory.EnumerateFiles(directory, "*.tmp"));
            });
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void ViewportCenterRestoresSameWorldPositionAcrossViewportSizes()
    {
        using IDockerService dockerService = DispatchProxy.Create<IDockerService, TrackingDockerServiceProxy>();
        IDialogService dialogService = DispatchProxy.Create<IDialogService, UnexpectedDialogServiceProxy>();
        using var sheet = new SheetViewModel(
            "Viewport",
            new ConnectionProfile(),
            dockerService,
            dialogService)
        {
            Scale = 1.25,
            OffsetX = -100,
            OffsetY = -50
        };

        Assert.False(sheet.RestoreViewportOffset(viewportWidth: 1000, viewportHeight: 800));
        Assert.True(sheet.CaptureViewportCenter(viewportWidth: 1000, viewportHeight: 800));
        Assert.Equal(480, sheet.ViewportCenterX);
        Assert.Equal(360, sheet.ViewportCenterY);

        sheet.OffsetX = 0;
        sheet.OffsetY = 0;

        Assert.True(sheet.RestoreViewportOffset(viewportWidth: 1400, viewportHeight: 1000));
        Assert.Equal(100, sheet.OffsetX);
        Assert.Equal(50, sheet.OffsetY);
    }

    [Fact]
    public async Task LoadDiagramFromPathAsyncReconstructionFailurePreservesCurrentWorkspace()
    {
        string directory = CreateTestDirectory();
        string path = Path.Combine(directory, "broken-after-parse.vdm");
        File.WriteAllText(path, """
            {
              "Version": "1.39",
              "Sheets": [
                {
                  "Title": "Reconstructed before the failure"
                },
                {
                  "Title": "Broken",
                  "RuntimeKind": 0,
                  "Nodes": [],
                  "Groups": [],
                  "Connections": [null]
                }
              ]
            }
            """);

        using IDockerService dockerService = DispatchProxy.Create<IDockerService, TrackingDockerServiceProxy>();
        IDialogService dialogService = DispatchProxy.Create<IDialogService, LenientDialogServiceProxy>();
        using var factory = new DockerServiceFactory(_ =>
            DispatchProxy.Create<IDockerService, TrackingDockerServiceProxy>());
        using var main = new MainViewModel(dockerService, dialogService, factory);
        SheetViewModel originalSheet = main.ActiveSheet!;
        ConnectionWorkspaceViewModel originalWorkspace = main.SheetManager.ActiveWorkspace!;

        try
        {
            bool loaded = await FileService.LoadDiagramFromPathAsync(
                main,
                path,
                dockerService,
                dockerService,
                dockerService,
                dialogService);

            Assert.False(loaded);
            Assert.Same(originalSheet, main.ActiveSheet);
            Assert.Same(originalWorkspace, main.SheetManager.ActiveWorkspace);
            Assert.Same(originalSheet, Assert.Single(main.AllSheets));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task LoadDiagramFromPathAsyncInvalidActiveSheetIndexFallsBackToFirstSheet()
    {
        await AssertInvalidActiveSheetIndexFallsBackToFirstSheet(-1);
        await AssertInvalidActiveSheetIndexFallsBackToFirstSheet(99);
    }

    private static async Task AssertInvalidActiveSheetIndexFallsBackToFirstSheet(
        int activeSheetIndex)
    {
        string directory = CreateTestDirectory();
        string path = Path.Combine(directory, "invalid-active-index.vdm");
        var file = new DiagramFile
        {
            ActiveSheetIndex = activeSheetIndex,
            Sheets =
            {
                new SheetData { Title = "First" },
                new SheetData { Title = "Second" }
            }
        };
        File.WriteAllText(path, JsonSerializer.Serialize(file));

        using IDockerService dockerService = DispatchProxy.Create<IDockerService, TrackingDockerServiceProxy>();
        IDialogService dialogService = DispatchProxy.Create<IDialogService, LenientDialogServiceProxy>();
        using var factory = new DockerServiceFactory(_ =>
            DispatchProxy.Create<IDockerService, TrackingDockerServiceProxy>());
        using var main = new MainViewModel(dockerService, dialogService, factory);

        try
        {
            bool loaded = await FileService.LoadDiagramFromPathAsync(
                main,
                path,
                dockerService,
                dockerService,
                dockerService,
                dialogService);

            Assert.True(loaded);
            Assert.NotNull(main.ActiveSheet);
            Assert.Equal("First", main.ActiveSheet.Title);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void CurrentFormatRoundTripsExplicitMountTypesAndConnectorMetadata()
    {
        var file = new DiagramFile
        {
            Sheets =
            {
                new SheetData
                {
                    Nodes =
                    {
                        new NodeData
                        {
                            Id = "container",
                            Type = NodeType.Container,
                            MountSpecifications =
                            [
                                new ContainerMountSpec
                                {
                                    Kind = MountKind.Bind,
                                    Source = "C:\\host\\data",
                                    Target = "/data",
                                    ReadOnly = true,
                                    BindPropagation = "rshared"
                                },
                                new ContainerMountSpec
                                {
                                    Kind = MountKind.Tmpfs,
                                    Target = "/run/cache",
                                    TmpfsSizeBytes = 4096,
                                    TmpfsMode = Convert.ToUInt32("1750", 8)
                                }
                            ]
                        }
                    },
                    Connections =
                    {
                        new ConnectionData
                        {
                            SourceNodeId = "container",
                            TargetNodeId = "host-path",
                            RelationType = RelationType.VolumeMount,
                            MountPath = "/data",
                            MountKind = MountKind.Bind,
                            MountReadOnly = true,
                            MountOptions = "ro · rshared"
                        }
                    }
                }
            }
        };

        string json = JsonSerializer.Serialize(file);
        DiagramFile? restored = JsonSerializer.Deserialize<DiagramFile>(json);

        Assert.DoesNotContain("KindLabel", json, StringComparison.Ordinal);
        Assert.DoesNotContain("OptionSummary", json, StringComparison.Ordinal);
        Assert.Equal(MountKind.Bind, restored!.Sheets[0].Nodes[0].MountSpecifications[0].Kind);
        Assert.Equal(MountKind.Tmpfs, restored.Sheets[0].Nodes[0].MountSpecifications[1].Kind);
        Assert.Equal(4096, restored.Sheets[0].Nodes[0].MountSpecifications[1].TmpfsSizeBytes);
        Assert.Equal(MountKind.Bind, restored.Sheets[0].Connections[0].MountKind);
        Assert.True(restored.Sheets[0].Connections[0].MountReadOnly);
    }

    [Fact]
    public async Task LegacyPathShapedVolumeMigratesToHostPathAndExplicitBindMount()
    {
        string directory = CreateTestDirectory();
        string path = Path.Combine(directory, "legacy-bind.vdm");
        var legacy = new DiagramFile
        {
            Version = "1.43",
            Sheets =
            {
                new SheetData
                {
                    Title = "Legacy",
                    Groups = null!,
                    Nodes =
                    {
                        new NodeData
                        {
                            Id = "container",
                            Name = "api",
                            DockerId = "container-1",
                            Type = NodeType.Container
                        },
                        new NodeData
                        {
                            Id = "storage",
                            Name = "C:\\host\\data",
                            DockerVolumeName = "C:\\host\\data",
                            Type = NodeType.Volume
                        }
                    },
                    Connections =
                    {
                        new ConnectionData
                        {
                            SourceNodeId = "container",
                            TargetNodeId = "storage",
                            RelationType = RelationType.VolumeMount,
                            MountPath = "/data"
                        }
                    }
                }
            }
        };
        File.WriteAllText(path, JsonSerializer.Serialize(legacy));

        using IDockerService dockerService = DispatchProxy.Create<IDockerService, TrackingDockerServiceProxy>();
        IDialogService dialogService = DispatchProxy.Create<IDialogService, LenientDialogServiceProxy>();
        using var factory = new DockerServiceFactory(_ =>
            DispatchProxy.Create<IDockerService, TrackingDockerServiceProxy>());
        using var main = new MainViewModel(dockerService, dialogService, factory);

        try
        {
            bool loaded = await FileService.LoadDiagramFromPathAsync(
                main,
                path,
                dockerService,
                dockerService,
                dockerService,
                dialogService);

            Assert.True(loaded);
            Assert.Empty(main.ActiveSheet!.Groups);
            NodeViewModel hostPath = Assert.Single(main.ActiveSheet!.Nodes, node => node.Type == NodeType.HostPath);
            NodeViewModel container = Assert.Single(main.ActiveSheet.Nodes, node => node.Type == NodeType.Container);
            Assert.Equal("C:\\host\\data", hostPath.HostPath);
            ConnectorViewModel connector = Assert.Single(main.ActiveSheet.Connectors);
            Assert.Equal(MountKind.Bind, connector.MountKind);
            ContainerMountSpec mount = Assert.Single(container.MountSpecifications);
            Assert.Equal(MountKind.Bind, mount.Kind);
            Assert.Equal("C:\\host\\data", mount.Source);
            Assert.Equal("/data", mount.Target);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static string CreateTestDirectory()
    {
        string directory = Path.Combine(Path.GetTempPath(), "DockerDiagram.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return directory;
    }
}

public class UnexpectedDialogServiceProxy : DispatchProxy
{
    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
        throw new NotSupportedException($"Unexpected dialog service call: {targetMethod?.Name}");
}

public class LenientDialogServiceProxy : DispatchProxy
{
    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        Type returnType = targetMethod?.ReturnType ?? typeof(void);
        if (returnType == typeof(void)) return null;
        if (returnType == typeof(bool)) return true;
        if (returnType == typeof(DialogChoice)) return DialogChoice.Cancel;
        if (returnType == typeof(Task)) return Task.CompletedTask;
        if (returnType.IsGenericType && returnType.GetGenericTypeDefinition() == typeof(Task<>))
        {
            Type valueType = returnType.GetGenericArguments()[0];
            object? value = valueType.IsValueType ? Activator.CreateInstance(valueType) : null;
            return typeof(Task).GetMethod(nameof(Task.FromResult))!
                .MakeGenericMethod(valueType)
                .Invoke(null, new[] { value });
        }
        return returnType.IsValueType ? Activator.CreateInstance(returnType) : null;
    }
}
