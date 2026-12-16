using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Docker.DotNet;
using DockerDiagram.ApplicationServices;
using DockerDiagram.Contracts;
using DockerDiagram.Infrastructure;
using DockerDiagram.Models;
using DockerDiagram.Views;
using Newtonsoft.Json.Linq;
using Xunit.Abstractions;

namespace DockerDiagram.Tests;

[AttributeUsage(AttributeTargets.Method)]
public sealed class RealEnvironmentFactAttribute : FactAttribute
{
    public RealEnvironmentFactAttribute(string? toggle = null)
    {
        if (Environment.GetEnvironmentVariable("DOCKERDIAGRAM_RUN_LIVE_TESTS") != "1")
        {
            Skip = "Set DOCKERDIAGRAM_RUN_LIVE_TESTS=1 to opt into real environment tests.";
            return;
        }

        if (toggle != null && Environment.GetEnvironmentVariable(toggle) is { Length: > 0 } choice && choice != "1")
            Skip = $"Clear {toggle} or set it to 1 to run this fixture.";
    }
}

[CollectionDefinition("Live runtime environment", DisableParallelization = true)]
public sealed class LiveRuntimeEnvironmentCollection { }

[Collection("Live runtime environment")]
public sealed class LiveEnvironmentTests(ITestOutputHelper output)
{
    [RealEnvironmentFact("DOCKERDIAGRAM_LIVE_WPF")]
    public async Task OfflineDialogRendersAndItsOfflineButtonClosesTheModalAsync()
    {
        await TestAccess.OnStaAsync(async () =>
        {
            using var project = new TestProject();
            var window = new MainWindow(project.Editor, project.Dialogs)
            {
                ShowActivated = false,
                ShowInTaskbar = false
            };
            var startup = typeof(MainWindow).GetMethod("Window_Loaded", BindingFlags.Instance | BindingFlags.NonPublic)!;
            window.Loaded -= startup.CreateDelegate<RoutedEventHandler>(window);
            try
            {
                window.Show();
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                typeof(MainWindow).GetField("_startupCompleted", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .SetValue(window, true);

                var workspace = project.Editor.SheetManager.ActiveWorkspace!;
                var openConnection = Assert.IsType<Button>(window.FindName("DockerDesktopConnectionButton"));
                Assert.Equal(Visibility.Collapsed, openConnection.Visibility);
                Assert.Empty(project.ActiveSheet.Nodes);
                await HandleDialogAsync(() => workspace.ConnectionState = RuntimeConnectionState.Disconnected,
                    dialog => dialog.Close());
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Assert.DoesNotContain(window.OwnedWindows.OfType<DockerUnavailableWindow>(), dialog => dialog.IsVisible);
                Assert.True(openConnection.IsVisible);

                await HandleDialogAsync(() => openConnection.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)), dialog =>
                {
                    var button = Assert.Single(Buttons(dialog.Content),
                        candidate => candidate.Content?.ToString()?.Contains("비동기", StringComparison.Ordinal) == true);
                    button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                });
                Assert.False(project.ActiveSheet.IsSyncEnabled);
                Assert.True(openConnection.IsVisible);
                Assert.DoesNotContain(window.OwnedWindows.OfType<DockerUnavailableWindow>(), dialog => dialog.IsVisible);
            }
            finally
            {
                project.Editor.IsModified = false;
                window.Close();
            }

            async Task HandleDialogAsync(Action open, Action<DockerUnavailableWindow> close)
            {
                var completion = new TaskCompletionSource();
                var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(25) };
                timer.Tick += (_, _) =>
                {
                    var dialog = window.OwnedWindows.OfType<DockerUnavailableWindow>()
                        .FirstOrDefault(candidate => candidate.IsVisible && candidate.IsLoaded);
                    if (dialog == null) return;
                    timer.Stop();
                    try
                    {
                        Assert.True(dialog.Opacity > 0);
                        Assert.NotEmpty(Assert.IsType<TextBlock>(dialog.FindName("ReasonText")).Text);
                        close(dialog);
                        completion.SetResult();
                    }
                    catch (Exception error)
                    {
                        dialog.Close();
                        completion.SetException(error);
                    }
                };
                timer.Start();
                try
                {
                    var opening = window.Dispatcher.InvokeAsync(open);
                    await Task.WhenAll(completion.Task, opening.Task).WaitAsync(TimeSpan.FromSeconds(5));
                    await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                }
                finally { timer.Stop(); }
            }
        });
    }

    [RealEnvironmentFact]
    public async Task LocalDockerVolumeRoundTripsWithFixtureOwnershipAsync()
    {
        using var engine = new DockerApiService(new ConnectionProfile());
        Assert.True(await engine.PingAsync(), "The local Docker Engine must be reachable before creating the fixture volume.");
        string name = "dockerdiagram-test-" + Guid.NewGuid().ToString("N");
        bool created = false;
        try
        {
            await engine.CreateVolumeAsync(new VolumeCreateOptions
            {
                DockerVolumeName = name, Labels = new() { ["dockerdiagram.testing"] = name }
            });
            created = true;
            var volume = await engine.InspectVolumeAsync(name);
            Assert.Equal(name, volume.Name);
            Assert.Equal(name, volume.Labels["dockerdiagram.testing"]);
        }
        finally
        {
            if (created) await engine.RemoveVolumeAsync(name);
        }

        Assert.Null(await InspectIfPresentAsync(() => engine.InspectVolumeAsync(name)));
    }

    [RealEnvironmentFact]
    public async Task DockerEngineAcceptsAMutualTlsCertificateAsync()
    {
        string[] settings = ["DOCKERDIAGRAM_LIVE_TLS_ENDPOINT", "DOCKERDIAGRAM_LIVE_TLS_CA",
            "DOCKERDIAGRAM_LIVE_TLS_CERT", "DOCKERDIAGRAM_LIVE_TLS_KEY"];
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        if (settings.All(setting => string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(setting))))
        {
            await using var fixture = new MutualTlsDockerFixture();
            using var client = new DockerApiService(fixture.Profile);
            await client.VerifyConnectionAsync(timeout.Token);
            await fixture.ObservedPing.WaitAsync(timeout.Token);
            return;
        }

        using var engine = new DockerApiService(new ConnectionProfile
        {
            Type = EndpointType.DockerContext,
            DockerEndpoint = Setting("DOCKERDIAGRAM_LIVE_TLS_ENDPOINT"),
            DockerTlsEnabled = true,
            DockerTlsCaPath = Setting("DOCKERDIAGRAM_LIVE_TLS_CA"),
            DockerTlsCertPath = Setting("DOCKERDIAGRAM_LIVE_TLS_CERT"),
            DockerTlsKeyPath = Setting("DOCKERDIAGRAM_LIVE_TLS_KEY")
        });
        await engine.VerifyConnectionAsync(timeout.Token);
    }

    [RealEnvironmentFact]
    public async Task SshRuntimeHandlesRejectedOrAuthenticatedTunnelsAsync()
    {
        string[] settings = ["DOCKERDIAGRAM_LIVE_SSH_HOST", "DOCKERDIAGRAM_LIVE_SSH_USER",
            "DOCKERDIAGRAM_LIVE_SSH_KEY", "DOCKERDIAGRAM_LIVE_SSH_PORT",
            "DOCKERDIAGRAM_LIVE_SSH_SOCKET", "DOCKERDIAGRAM_LIVE_SSH_CONFIG"];
        if (settings.All(name => string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(name))))
        {
            output.WriteLine("SSH fixture: reject an invalid protocol handshake over loopback.");
            await VerifyRejectedSshHandshakeAsync();
            return;
        }

        output.WriteLine("Configured SSH server: authenticate, forward the Docker socket, and ping the engine.");
        string host = Setting("DOCKERDIAGRAM_LIVE_SSH_HOST");
        string user = Setting("DOCKERDIAGRAM_LIVE_SSH_USER");
        string key = Setting("DOCKERDIAGRAM_LIVE_SSH_KEY");
        int sshPort = ParseSshPort(Environment.GetEnvironmentVariable("DOCKERDIAGRAM_LIVE_SSH_PORT"));
        string? socket = Environment.GetEnvironmentVariable("DOCKERDIAGRAM_LIVE_SSH_SOCKET");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var dialogs = TestDouble.Create<IDialogService>((method, _) =>
            method.Name == nameof(IDialogService.ShowHostKeyConfirm)
                ? false
                : throw new InvalidOperationException($"Unexpected SSH dialog: {method.Name}"));
        string? configuredFile = Environment.GetEnvironmentVariable("DOCKERDIAGRAM_LIVE_SSH_CONFIG");
        string? config = string.IsNullOrWhiteSpace(configuredFile) ? null : configuredFile;
        using var tunnel = await SshTunnelManager.GetOrStartTunnelAsync(host, sshPort, user, key, socket, dialogs,
            timeout.Token, config);
        using var engine = new DockerApiService(new ConnectionProfile
        {
            Type = EndpointType.SshRemote, HostIp = host, SshUsername = user, SshPort = sshPort,
            SshKeyFilePath = key, RemoteDockerSocketPath = SshTunnelManager.NormalizeRemoteDockerSocketPath(socket),
            SshTunnel = tunnel
        });
        try { await engine.VerifyConnectionAsync(timeout.Token); }
        catch (HttpRequestException error)
        {
            throw new InvalidOperationException($"Docker ping failed through the SSH tunnel. {tunnel.RecentError}", error);
        }
    }

    private static async Task VerifyRejectedSshHandshakeAsync()
    {
        using var files = new ScenarioDirectory();
        using var key = RSA.Create(2048);
        string keyPath = files.Write("id_rsa", key.ExportRSAPrivateKeyPem());
        string config = files.Write("ssh_config", "");
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var exchange = ReplyWithWrongProtocolAsync(listener, timeout.Token);
        try
        {
            var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                SshTunnelManager.GetOrStartTunnelAsync("127.0.0.1", port, "fixture", keyPath, null,
                    TestDouble.Create<IDialogService>(), timeout.Token, config));
            Assert.StartsWith("SSH", failure.Message);
            Assert.StartsWith("SSH-2.0-", await exchange);
        }
        finally
        {
            await timeout.CancelAsync();
            try { await exchange; }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested) { }
        }
    }

    private static async Task<string?> ReplyWithWrongProtocolAsync(TcpListener listener, CancellationToken token)
    {
        using var connection = await listener.AcceptTcpClientAsync(token);
        using var stream = connection.GetStream();
        using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
        string? identification = await reader.ReadLineAsync(token);
        await stream.WriteAsync("HTTP/1.1 400 Bad Request\r\n\r\n"u8.ToArray(), token);
        return identification;
    }

    [RealEnvironmentFact]
    public async Task SwarmManagerCreatesAndRemovesAZeroReplicaServiceAsync()
    {
        string name = "dockerdiagram-test-" + Guid.NewGuid().ToString("N");
        if (Environment.GetEnvironmentVariable("DOCKERDIAGRAM_LIVE_SWARM") == "1")
        {
            output.WriteLine("Configured Swarm manager: create, observe, and remove a zero-replica service.");
            string? endpoint = Environment.GetEnvironmentVariable("DOCKERDIAGRAM_LIVE_SWARM_ENDPOINT");
            var profile = string.IsNullOrWhiteSpace(endpoint)
                ? new ConnectionProfile { RuntimeKind = RuntimeKind.DockerSwarm }
                : new ConnectionProfile
                {
                    RuntimeKind = RuntimeKind.DockerSwarm, Type = EndpointType.DockerContext, DockerEndpoint = endpoint,
                    DockerTlsEnabled = true, DockerTlsCaPath = Setting("DOCKERDIAGRAM_LIVE_SWARM_CA"),
                    DockerTlsCertPath = Setting("DOCKERDIAGRAM_LIVE_SWARM_CERT"),
                    DockerTlsKeyPath = Setting("DOCKERDIAGRAM_LIVE_SWARM_KEY")
                };
            using var manager = new DockerApiService(profile);
            await VerifySwarmServiceCycleAsync(manager, name);
            return;
        }

        output.WriteLine("Scripted Docker API: verify the Swarm request sequence and service payload.");
        const string id = "fixture-service";
        var managerInfo = ScriptedDockerApiServer.Json("""
            {"Swarm":{"LocalNodeState":"active","ControlAvailable":true,"NodeID":"fixture-manager"}}
            """);
        string created = new JObject
        {
            ["ID"] = id,
            ["Version"] = new JObject { ["Index"] = 1 },
            ["Spec"] = new JObject
            {
                ["Name"] = name,
                ["Mode"] = new JObject { ["Replicated"] = new JObject { ["Replicas"] = 0 } }
            },
            ["ServiceStatus"] = new JObject { ["RunningTasks"] = 0, ["DesiredTasks"] = 0 }
        }.ToString();
        await using var fixture = new ScriptedDockerApiServer(
            ["GET /info", "GET /info", "POST /services/create", $"GET /services/{id}",
             "GET /services?status=true", $"DELETE /services/{id}", "GET /services?status=true"],
            managerInfo, managerInfo, ScriptedDockerApiServer.Json("""{"ID":"fixture-service"}""", 201),
            ScriptedDockerApiServer.Json(created), ScriptedDockerApiServer.Json($"[{created}]"),
            ScriptedDockerApiServer.Empty(204), ScriptedDockerApiServer.Json("[]"));
        using var client = fixture.CreateService(RuntimeKind.DockerSwarm);
        await VerifySwarmServiceCycleAsync(client, name);
        var create = Assert.Single(fixture.Requests, request => request.Method == "POST");
        var spec = JObject.Parse(create.Body);
        Assert.Equal(0, spec["Mode"]?["Replicated"]?["Replicas"]?.Value<int>());
        Assert.Equal(name, spec["Labels"]?["dockerdiagram.testing"]?.Value<string>());
    }

    private static async Task VerifySwarmServiceCycleAsync(DockerApiService swarm, string name)
    {
        Assert.True((await swarm.GetSwarmStateAsync()).IsManager, "This fixture requires a Swarm manager.");
        string? createdId = null;
        try
        {
            var result = await swarm.CreateSwarmServiceAsync(new SwarmServiceCreateOptions
            {
                Spec = new()
                {
                    Name = name, Image = "busybox:1.36", Replicas = 0,
                    Labels = new Dictionary<string, string> { ["dockerdiagram.testing"] = name }
                }
            });
            createdId = result.ServiceId;
            var observed = Assert.Single(await swarm.GetSwarmServicesAsync(), row => row.Id == createdId);
            Assert.Equal(name, observed.Name);
            Assert.Equal(0UL, observed.SwarmDesiredReplicas);
        }
        finally
        {
            if (createdId != null) await swarm.RemoveSwarmServiceAsync(createdId);
        }

        Assert.DoesNotContain(await swarm.GetSwarmServicesAsync(), row => row.Id == createdId);
    }

    [RealEnvironmentFact]
    public async Task KubectlReviewsTheManifestOnTheExplicitContextWithoutPersistingItAsync()
    {
        string? context = Environment.GetEnvironmentVariable("DOCKERDIAGRAM_LIVE_KUBE_CONTEXT");
        if (!string.IsNullOrWhiteSpace(context))
        {
            var target = await DockerApiService.ReadCurrentKubernetesProfileAsync();
            Assert.Equal(context, target.KubernetesContextName);
            await VerifyManifestDryRunAsync(target);
            return;
        }

        await using var fixture = new KubernetesApiFixture();
        string? originalConfig = Environment.GetEnvironmentVariable("KUBECONFIG");
        try
        {
            Environment.SetEnvironmentVariable("KUBECONFIG", fixture.ConfigFile);
            var defaultTarget = await DockerApiService.ReadCurrentKubernetesProfileAsync();
            Assert.Equal(KubernetesApiFixture.UnselectedContext, defaultTarget.KubernetesContextName);
            await VerifyManifestDryRunAsync(new ConnectionProfile
            {
                RuntimeKind = RuntimeKind.Kubernetes,
                KubernetesContextName = KubernetesApiFixture.Context,
                KubernetesServer = fixture.Server,
                KubernetesNamespace = KubernetesApiFixture.Namespace
            });
            fixture.AssertDryRun();
        }
        finally { Environment.SetEnvironmentVariable("KUBECONFIG", originalConfig); }
    }

    private static async Task VerifyManifestDryRunAsync(ConnectionProfile profile)
    {
        using var engine = new DockerApiService(profile);
        using var files = new ScenarioDirectory();
        string resource = "dockerdiagram-test-" + Guid.NewGuid().ToString("N");
        string ns = profile.KubernetesNamespace ?? "default";
        string manifest = files.Write("config.yml", $"""
            apiVersion: v1
            kind: ConfigMap
            metadata:
              name: {resource}
              namespace: {ns}
              labels:
                dockerdiagram.testing: {resource}
            data:
              marker: fixture
            """);
        var before = await engine.GetKubernetesConfigMapsAsync();
        Assert.DoesNotContain(before, item => item.Name == $"{ns}/{resource}");

        KubernetesManifestReview review;
        DockerContainer? persisted;
        try
        {
            review = await engine.ReviewKubernetesManifestAsync(manifest);
        }
        finally
        {
            var after = await engine.GetKubernetesConfigMapsAsync();
            persisted = after.SingleOrDefault(item => item.Name == $"{ns}/{resource}");
            if (persisted != null)
            {
                var metadata = JObject.Parse(persisted.KubernetesRawJson)["metadata"];
                if (metadata?["labels"]?["dockerdiagram.testing"]?.Value<string>() == resource &&
                    metadata?["uid"]?.Value<string>() is { Length: > 0 } uid)
                    await engine.DeleteKubernetesResourceAsync("configmap", ns, resource, uid);
            }
        }

        Assert.Null(persisted);
        var change = Assert.Single(review.Changes);
        Assert.Equal(KubernetesDesignAction.Create, change.Action);
        Assert.Equal(resource, change.Resource.Name);
        Assert.Equal(ns, change.Resource.Namespace);
        Assert.Equal(profile.KubernetesServer, review.Server);
    }

    [RealEnvironmentFact("DOCKERDIAGRAM_LIVE_BUILDX")]
    public async Task BuildxBuildsWithACacheOnlyExporterAsync()
    {
        using var files = new ScenarioDirectory();
        string dockerfile = files.Write("Dockerfile", "FROM scratch\nCOPY marker /fixture.txt\n");
        files.Write("marker", "dockerdiagram live fixture");
        var profile = new ConnectionProfile();
        using var engine = new DockerApiService(profile);
        var runner = new DockerBuildxCommandRunner(profile);
        var builders = new DockerBuildxBuilderProvider(runner, profile);
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var builder = (await builders.GetBuildersAsync(timeout.Token))
            .FirstOrDefault(candidate => candidate.IsAvailable && candidate.Driver == "docker" &&
                candidate.NodeDetails.Count > 0 &&
                candidate.NodeDetails.All(node => node.EndpointMatch == BuildxEndpointMatch.MatchesActiveConnection));
        Assert.NotNull(builder);

        var build = new BuildxImageBuildBackend(runner, builders);
        var request = new ImageBuildRequest("dockerdiagram-live:" + Guid.NewGuid().ToString("N"),
            files.Root, dockerfile, ImageBuildBackend.Buildx)
        {
            BuildxOptions = new(builder.Name, [], new Dictionary<string, string>(), "", false, true, ImageBuildOutputType.CacheOnly, "")
        };
        Assert.Null(await InspectIfPresentAsync(() => engine.InspectImageAsync(request.ImageReference, timeout.Token)));
        ImageBuildResult result;
        Docker.DotNet.Models.ImageInspectResponse? stored;
        try
        {
            result = await build.BuildAsync(request, cancellationToken: timeout.Token);
        }
        finally
        {
            stored = await InspectIfPresentAsync(() => engine.InspectImageAsync(request.ImageReference));
            if (stored != null) await engine.DeleteImageAsync(request.ImageReference);
        }
        Assert.Null(stored);
        Assert.Equal(ImageBuildOutputType.CacheOnly, result.OutputType);
        Assert.False(result.UpdatesLocalImageStore);
    }

    internal static int ParseSshPort(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return 22;
        if (ushort.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out ushort port) && port > 0)
            return port;
        throw new InvalidOperationException("DOCKERDIAGRAM_LIVE_SSH_PORT must be a port from 1 to 65535.");
    }

    private static async Task<T?> InspectIfPresentAsync<T>(Func<Task<T>> inspect) where T : class
    {
        try { return await inspect(); }
        catch (DockerApiException error) when (error.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private static string Setting(string key) => Environment.GetEnvironmentVariable(key)
        ?? throw new InvalidOperationException($"Setting {key} is required.");

    private static IEnumerable<Button> Buttons(object root)
    {
        if (root is Button button) yield return button;
        if (root is not DependencyObject dependency) yield break;
        foreach (object child in LogicalTreeHelper.GetChildren(dependency))
            foreach (Button descendant in Buttons(child))
                yield return descendant;
    }
}
