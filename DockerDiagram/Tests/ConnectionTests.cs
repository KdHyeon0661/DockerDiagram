using System.Diagnostics;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Docker.DotNet.Models;
using DockerDiagram.ApplicationServices;
using DockerDiagram.Contracts;
using DockerDiagram.Infrastructure;
using DockerDiagram.Models;
using DockerDiagram.ViewModels;
using DockerDiagram.Views;

namespace DockerDiagram.Tests;

public sealed class ConnectionTests
{
    [Fact]
    public async Task AlreadyRunningEngineSkipsDesktopLaunchAsync()
    {
        var phases = new List<DockerStartupPhase>();
        var engine = TestDouble.Create<ISystemService>((method, _) => method.Name == nameof(ISystemService.PingAsync)
            ? Task.FromResult(true)
            : throw new InvalidOperationException(method.Name));

        await DockerServiceHelper.StartDockerAsync(engine, new StartupObserver(phases));

        Assert.Equal(new[] { DockerStartupPhase.Checking, DockerStartupPhase.Ready }, phases);
    }

    [Fact]
    public async Task CanceledDesktopStartupDoesNotProbeOrLaunchAsync()
    {
        var engine = TestDouble.Create<ISystemService>();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            DockerServiceHelper.StartDockerAsync(engine, cancellationToken: new CancellationToken(true)));
    }

    [Fact]
    public async Task OfflineDialogLaysOutEnabledActionsForBothEngineStatesAsync()
    {
        await TestAccess.OnStaAsync(() =>
        {
            foreach (var (running, heading, reason) in new[]
                     { (false, "꺼져", "daemon closed"), (true, "Engine", "daemon unready") })
            {
                var window = new DockerUnavailableWindow(running, reason);
                try
                {
                    var layout = Assert.IsAssignableFrom<FrameworkElement>(window.Content);
                    layout.Measure(new Size(700, 500));
                    layout.Arrange(new Rect(0, 0, 700, 500));
                    layout.UpdateLayout();
                    Assert.True(window.Opacity > 0);
                    Assert.Equal(Visibility.Visible, layout.Visibility);
                    Assert.True(layout.Opacity > 0);
                    Assert.Contains(heading, Assert.IsType<TextBlock>(window.FindName("HeadingText")).Text);
                    Assert.Equal(reason, Assert.IsType<TextBlock>(window.FindName("ReasonText")).Text);
                    var buttons = VisualButtons(layout).Where(button => button.IsEnabled).ToArray();
                    Assert.Equal(3, buttons.Length);
                    var retry = Assert.Single(buttons, button => button.Content?.ToString()?.Contains("연결") == true);
                    Point center = retry.TranslatePoint(new Point(retry.ActualWidth / 2, retry.ActualHeight / 2), layout);
                    Assert.True(retry.ActualWidth > 0 && retry.ActualHeight > 0);
                    Assert.NotNull(VisualTreeHelper.HitTest(layout, center));
                }
                finally { window.Close(); }
            }
        });
    }

    [Fact]
    public void LocalWorkspaceDoesNotTreatKubernetesAsDockerDesktop()
    {
        var service = TestDouble.Create<IDockerService>();
        Assert.True(new ConnectionWorkspaceViewModel(new ConnectionProfile(), service).IsLocalDocker);
        Assert.False(new ConnectionWorkspaceViewModel(new ConnectionProfile
            { RuntimeKind = RuntimeKind.Kubernetes }, service).IsLocalDocker);
    }

    [Fact]
    public Task ReconnectChangesOnlyTheAffectedWorkspaceAsync() => TestAccess.OnStaAsync(async () =>
    {
        bool online = true;
        var engine = TestDouble.Create<IDockerService>((method, args) => method.Name switch
        {
            nameof(ISystemService.PingAsync) => Task.FromResult(online),
            nameof(ISystemService.MonitorDockerEventsAsync) => Task.Delay(Timeout.Infinite, (CancellationToken)args[1]!),
            nameof(IContainerService.GetContainersAsync) => Task.FromResult(new List<DockerContainer>()),
            nameof(IVolumeService.GetVolumesAsync) => Task.FromResult(new List<DockerVolume>()),
            nameof(INetworkService.GetNetworksAsync) => Task.FromResult(new List<DockerNetworkGroup>()),
            _ => throw new InvalidOperationException(method.Name)
        });
        using var project = new TestProject(engine);
        var manager = project.Editor.SheetManager;
        var sheet = project.ActiveSheet;
        var workspace = Assert.IsType<ConnectionWorkspaceViewModel>(manager.ActiveWorkspace);
        var other = manager.AddWorkspace(new ConnectionProfile { Type = EndpointType.DockerContext,
            Name = "other", DockerEndpoint = "tcp://other.example:2375" }, TestDouble.Create<IDockerService>(), activate: false);
        other.ConnectionState = RuntimeConnectionState.Connected;
        var node = sheet.PlaceNodeAt(new DockerContainer { Name = "worker", Image = "alpine" }, 80, 120);
        var changes = new List<string?>();
        workspace.PropertyChanged += (_, change) => changes.Add(change.PropertyName);
        using var sync = new DockerSyncCoordinator(project.Editor.Explorer, manager, project.Dialogs, startImmediately: false);
        Assert.True(await sync.ReconnectAsync(sheet));
        online = false;
        Assert.False(await sync.ReconnectAsync(sheet));
        Assert.True(workspace.IsOffline);
        Assert.False(workspace.IsOnline);
        Assert.True(sheet.IsRuntimeUnavailable);
        Assert.Contains(nameof(workspace.IsOffline), changes);
        Assert.True(other.IsOnline);
        Assert.False(Assert.Single(other.Sheets).IsRuntimeUnavailable);
        Assert.Contains(node, sheet.Nodes);

        online = true;
        Assert.True(await sync.ReconnectAsync(sheet));
        Assert.True(workspace.IsOnline);
        Assert.False(workspace.IsOffline);
        Assert.False(sheet.IsRuntimeUnavailable);
        Assert.Contains(node, sheet.Nodes);
    });

    [Fact]
    public void EventsIgnoreContainerExecNoiseButRefreshSwarmServices()
    {
        Assert.False(DockerSyncCoordinator.IsDiagramRelevantDockerEvent(new Message
            { Type = "container", Action = "exec_start" }));
        Assert.True(DockerSyncCoordinator.IsDiagramRelevantDockerEvent(new Message
            { Type = "service", Action = "update" }));
    }

    [Fact]
    public void ContextInspectionReadsNamedEngineEndpoint()
    {
        var context = DockerContextService.ParseContextInspect("""
            [{"Name":"sandbox-context","Endpoints":{"docker":{"Host":"tcp://docker.example:2376","SkipTLSVerify":false}}}]
            """);
        Assert.Equal("sandbox-context", context.Name);
        Assert.Equal("tcp://docker.example:2376", context.DockerEndpoint);
        Assert.Throws<InvalidOperationException>(() => DockerContextService.ParseContextInspect("[]"));
    }

    [Fact]
    public void ClientPemIsLoadedWithItsMatchingPrivateKey()
    {
        using var directory = new ScenarioDirectory();
        using RSA rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=client-fixture", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var original = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        string certificate = directory.Write("client.pem", original.ExportCertificatePem());
        string key = directory.Write("client-key.pem", rsa.ExportPkcs8PrivateKeyPem());

        using var loaded = DockerApiService.LoadDockerClientCertificate(certificate, key);
        Assert.True(loaded.HasPrivateKey);
        Assert.Equal(original.Thumbprint, loaded.Thumbprint);
    }

    [Fact]
    public void LocalSshForwardingOverridesInheritedDockerEnvironment()
    {
        var command = new ProcessStartInfo("docker");
        command.Environment["DOCKER_CONTEXT"] = "other-engine";
        command.Environment["DOCKER_CERT_PATH"] = "stale";

        using Process process = Process.GetCurrentProcess();
        using var tunnel = new SshTunnelManager.TunnelLease(new SshTunnelManager.Tunnel(process, 41461), () => { });
        var profile = new ConnectionProfile { Type = EndpointType.SshRemote, SshTunnel = tunnel };
        DockerCliTargetEnvironment.Apply(command, profile);

        Assert.Equal("tcp://127.0.0.1:41461", command.Environment["DOCKER_HOST"]);
        Assert.DoesNotContain("DOCKER_CONTEXT", command.Environment.Keys);
        Assert.DoesNotContain("DOCKER_CERT_PATH", command.Environment.Keys);
        tunnel.Dispose();
        Assert.Throws<InvalidOperationException>(() => DockerCliTargetEnvironment.ResolveDockerHost(profile));
    }

    [Fact]
    public void SshSocketAndKeyStayInTheirOwnArguments()
    {
        Assert.Equal("/var/run/docker.sock", SshTunnelManager.NormalizeRemoteDockerSocketPath(null));
        Assert.Throws<ArgumentException>(() => SshTunnelManager.NormalizeRemoteDockerSocketPath("relative.sock"));
        Assert.Throws<ArgumentException>(() => SshTunnelManager.NormalizeRemoteDockerSocketPath("/bad:socket"));
        var arguments = SshTunnelManager.BuildOpenSshArguments(
            "node.example", 2022, "deploy", @"C:\test keys\key.pem", "/run/test.sock", 41111);
        Assert.Equal(@"C:\test keys\key.pem", arguments[1]);
        Assert.Contains("127.0.0.1:41111:/run/test.sock", arguments);
        Assert.Equal(new[] { "-l", "deploy", "--", "node.example" }, arguments.TakeLast(4));
    }

    [Fact]
    public Task SavedSshProfileRequiresItsOwnTunnelAsync() => TestAccess.OnStaAsync(async () =>
    {
        using var disk = new ScenarioDirectory();
        using var project = new TestProject();
        var manager = project.Editor.SheetManager;
        var profile = new ConnectionProfile { Name = "primary", Type = EndpointType.SshRemote, HostIp = "node.example",
            SshUsername = "fixture", RemoteDockerSocketPath = "/run/first.sock" };
        var otherProfile = profile.CopyForRuntime("other-profile", RuntimeKind.DockerEngine);
        otherProfile.Name = "secondary";
        otherProfile.RemoteDockerSocketPath = "/run/other.sock";
        Assert.False(ConnectionProfile.IsSameSshTarget(profile, otherProfile));
        using Process process = Process.GetCurrentProcess();
        using var tunnel = new SshTunnelManager.TunnelLease(new SshTunnelManager.Tunnel(process, 41231), () => { });
        profile.SshTunnel = tunnel;
        var workspace = manager.AddWorkspace(profile, TestDouble.Create<IDockerService>(), activate: false);
        manager.AddWorkspace(otherProfile, TestDouble.Create<IDockerService>(), activate: false);
        Assert.False(workspace.RequiresSshConnection);
        string path = disk.PathFor("ssh.vdm");
        Assert.True((await project.SaveAsync(path)).Success);
        Assert.True(await project.OpenAsync(path));
        var first = Assert.Single(manager.Workspaces, item => item.DisplayName == "primary");
        var second = Assert.Single(manager.Workspaces, item => item.DisplayName == "secondary");
        Assert.True(first.RequiresSshConnection);
        Assert.True(second.RequiresSshConnection);
        Assert.Equal("/run/first.sock", first.Profile.RemoteDockerSocketPath);
        Assert.Equal("/run/other.sock", second.Profile.RemoteDockerSocketPath);
        Assert.NotSame(first.DockerService, second.DockerService);
    });


    private static IEnumerable<Button> VisualButtons(object root)
    {
        if (root is Button button) yield return button;
        if (root is not DependencyObject dependency) yield break;
        foreach (object child in LogicalTreeHelper.GetChildren(dependency))
            foreach (Button descendant in VisualButtons(child))
                yield return descendant;
    }

    private sealed class StartupObserver(List<DockerStartupPhase> phases) : IProgress<DockerStartupProgress>
    {
        public void Report(DockerStartupProgress value) => phases.Add(value.Phase);
    }
}
