using DockerDiagram.ApplicationServices;
using DockerDiagram.Diagram;
using DockerDiagram.Models;

namespace DockerDiagram.Tests;

public sealed class SwarmResourceBehaviorTests
{
    [Fact]
    public void IsOverlayNetworkAcceptsUserOverlay()
    {
        var network = new DockerNetworkGroup
        {
            Name = "app-mesh",
            Driver = "overlay",
            Scope = "swarm"
        };

        Assert.True(SwarmResourceFilter.IsOverlayNetwork(network));
    }

    [Fact]
    public void IsOverlayNetworkRejectsRoutingMeshIngress()
    {
        var network = new DockerNetworkGroup
        {
            Name = "ingress",
            Driver = "overlay",
            Scope = "swarm"
        };

        Assert.False(SwarmResourceFilter.IsOverlayNetwork(network));
    }

    [Fact]
    public void IsOverlayNetworkRejectsIngressFlagEvenWhenNameIsUnexpected()
    {
        var network = new DockerNetworkGroup
        {
            Name = "routing-mesh",
            Driver = "overlay",
            Scope = "swarm",
            Ingress = true
        };

        Assert.False(SwarmResourceFilter.IsOverlayNetwork(network));
    }

    [Fact]
    public void IsOverlayNetworkRejectsLocalBridge()
    {
        var network = new DockerNetworkGroup
        {
            Name = "bridge-app",
            Driver = "bridge",
            Scope = "local"
        };

        Assert.False(SwarmResourceFilter.IsOverlayNetwork(network));
    }

    [Fact]
    public void DataResourceValidationAcceptsBothKindsAndRejectsInvalidPayloads()
    {
        foreach (SwarmDataResourceKind kind in Enum.GetValues<SwarmDataResourceKind>())
        {
            new SwarmDataResourceCreateOptions
            {
                Kind = kind,
                Name = "app-settings_v1",
                Data = "value",
                Labels = new Dictionary<string, string> { ["environment"] = "test" }
            }.Validate();
        }

        Assert.Throws<ArgumentException>(() => DataOptions("api-key", string.Empty).Validate());
        Assert.Throws<ArgumentException>(() => DataOptions("large-config", new string('x', (500 * 1024) + 1)).Validate());
        foreach (string name in new[] { string.Empty, "bad name", "name/with/slash" })
        {
            Assert.Throws<ArgumentException>(() => DataOptions(name, "value").Validate());
        }
    }

    [Fact]
    public void ResourceReferencesRequireIdentityAndUniqueTargets()
    {
        new SwarmServiceResourceReferenceOptions("resource-id", "api-key", "api_key").Validate();
        Assert.Throws<ArgumentException>(() =>
            new SwarmServiceResourceReferenceOptions(string.Empty, "api-key", "api_key").Validate());

        var duplicateTarget = new SwarmServiceTopologyUpdateOptions
        {
            Service = ValidServiceUpdate(),
            ApplySecrets = true,
            Secrets = new[]
            {
                new SwarmServiceResourceReferenceOptions("one", "first", "shared"),
                new SwarmServiceResourceReferenceOptions("two", "second", "shared")
            }
        };

        Assert.Throws<ArgumentException>(duplicateTarget.Validate);
    }

    [Fact]
    public void TopologyCompilerReplacesDiagramOwnedTopologyAndPreservesServiceSettings()
    {
        SwarmServiceSpecOptions baseline = Baseline();
        var topology = new SwarmDiagramTopologyInput
        {
            HasDiagramPublishedPorts = true,
            PublishedPorts = new[] { new SwarmPublishedPortOptions(443, 8443) },
            HasDiagramMounts = true,
            Mounts = new[] { new SwarmMountOptions(SwarmMountKind.Volume, "web-data", "/data") },
            HasDiagramNetworks = true,
            Networks = new[] { new SwarmNetworkAttachmentOptions("overlay-id") }
        };

        SwarmServiceSpecOptions result = SwarmDiagramTopologyCompiler.Apply(baseline, topology);

        Assert.Equal(baseline.Name, result.Name);
        Assert.Equal(baseline.Image, result.Image);
        Assert.Equal(baseline.EnvironmentVariables, result.EnvironmentVariables);
        Assert.Equal(8443U, result.PublishedPorts.Single().PublishedPort);
        Assert.Equal("web-data", result.Mounts.Single().Source);
        Assert.Equal("overlay-id", result.Networks.Single().Target);
    }

    [Fact]
    public void TopologyCompilerPreservesUnmanagedAndClearsManagedCategories()
    {
        SwarmServiceSpecOptions baseline = Baseline();
        SwarmServiceSpecOptions untouched = SwarmDiagramTopologyCompiler.Apply(
            baseline,
            new SwarmDiagramTopologyInput());
        SwarmServiceSpecOptions cleared = SwarmDiagramTopologyCompiler.Apply(
            baseline,
            new SwarmDiagramTopologyInput
            {
                HasDiagramPublishedPorts = true,
                HasDiagramMounts = true,
                HasDiagramNetworks = true
            });

        Assert.Same(baseline.PublishedPorts, untouched.PublishedPorts);
        Assert.Same(baseline.Mounts, untouched.Mounts);
        Assert.Same(baseline.Networks, untouched.Networks);
        Assert.Empty(cleared.PublishedPorts);
        Assert.Empty(cleared.Mounts);
        Assert.Empty(cleared.Networks);
    }

    [Fact]
    public void TopologyCompilerRejectsDuplicatePortAndMountTargets()
    {
        var duplicatePort = new SwarmDiagramTopologyInput
        {
            HasDiagramPublishedPorts = true,
            PublishedPorts = new[]
            {
                new SwarmPublishedPortOptions(80, 8080),
                new SwarmPublishedPortOptions(81, 8080)
            }
        };
        var duplicateMount = new SwarmDiagramTopologyInput
        {
            HasDiagramMounts = true,
            Mounts = new[]
            {
                new SwarmMountOptions(SwarmMountKind.Volume, "first", "/data"),
                new SwarmMountOptions(SwarmMountKind.Volume, "second", "/data")
            }
        };

        Assert.Throws<ArgumentException>(() => SwarmDiagramTopologyCompiler.Apply(Baseline(), duplicatePort));
        Assert.Throws<ArgumentException>(() => SwarmDiagramTopologyCompiler.Apply(Baseline(), duplicateMount));
    }

    [Fact]
    public void IngressSupportRecognizesRequiredAndAvailableRoutingMeshNetworks()
    {
        var ingress = new SwarmServiceSpecOptions
        {
            PublishedPorts = new[]
            {
                new SwarmPublishedPortOptions(80, 8080, SwarmPortProtocol.Tcp, SwarmPublishMode.Ingress)
            }
        };
        var host = new SwarmServiceSpecOptions
        {
            PublishedPorts = new[]
            {
                new SwarmPublishedPortOptions(80, 8080, SwarmPortProtocol.Tcp, SwarmPublishMode.Host)
            }
        };

        Assert.True(SwarmIngressNetworkSupport.RequiresIngress(ingress));
        Assert.False(SwarmIngressNetworkSupport.RequiresIngress(host));
        Assert.True(SwarmIngressNetworkSupport.HasIngressNetwork(new[]
        {
            new DockerNetworkGroup { Name = "routing-mesh", Ingress = true }
        }));
        Assert.True(SwarmIngressNetworkSupport.HasIngressNetwork(new[]
        {
            new DockerNetworkGroup { Name = "ingress", Driver = "overlay", Scope = "swarm" }
        }));
        Assert.False(SwarmIngressNetworkSupport.HasIngressNetwork(new[]
        {
            new DockerNetworkGroup { Name = "ingress", Driver = "bridge", Scope = "local" }
        }));
    }

    [Fact]
    public void PublishedPortParserMapsValidInputAndReportsInvalidFields()
    {
        SwarmPublishedPortOptions result =
            SwarmPublishedPortInputParser.Parse("", "53", "udp", "host");

        Assert.Null(result.PublishedPort);
        Assert.Equal(53U, result.TargetPort);
        Assert.Equal(SwarmPortProtocol.Udp, result.Protocol);
        Assert.Equal(SwarmPublishMode.Host, result.PublishMode);

        var invalidInputs = new[]
        {
            ("0", "80", "tcp", "ingress", "Public Port"),
            ("65536", "80", "tcp", "ingress", "Public Port"),
            ("8080", "", "tcp", "ingress", "Target Port"),
            ("8080", "70000", "tcp", "ingress", "Target Port"),
            ("8080", "80", "icmp", "ingress", "Protocol"),
            ("8080", "80", "tcp", "invalid", "Publish Mode")
        };
        foreach ((string published, string target, string protocol, string mode, string expected) in invalidInputs)
        {
            Assert.False(SwarmPublishedPortInputParser.TryParse(
                published, target, protocol, mode, out _, out string error));
            Assert.Contains(expected, error, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void ResourceReferenceParserMapsValidInputAndReportsInvalidFields()
    {
        SwarmResourceTargetOptions result = SwarmResourceReferenceInputParser.Parse(
            " /etc/app/config.yml ",
            " appuser ",
            " appgroup ",
            "0400");

        Assert.Equal("/etc/app/config.yml", result.FileName);
        Assert.Equal("appuser", result.Uid);
        Assert.Equal("appgroup", result.Gid);
        Assert.Equal(256u, result.Mode);
        Assert.Equal("0400", SwarmResourceReferenceInputParser.FormatMode(result.Mode));

        var invalidInputs = new[]
        {
            ("", "0", "0", "0444", "Target"),
            ("secret", "bad user", "0", "0444", "UID"),
            ("secret", "0", "bad group", "0444", "GID"),
            ("secret", "0", "0", "0488", "Mode"),
            ("secret", "0", "0", "1000", "Mode")
        };
        foreach ((string target, string uid, string gid, string mode, string expected) in invalidInputs)
        {
            Assert.False(SwarmResourceReferenceInputParser.TryParse(
                target, uid, gid, mode, out _, out string error));
            Assert.Contains(expected, error, StringComparison.OrdinalIgnoreCase);
        }
    }

    private static SwarmDataResourceCreateOptions DataOptions(string name, string data) => new()
    {
        Kind = SwarmDataResourceKind.Secret,
        Name = name,
        Data = data
    };

    private static SwarmServiceUpdateOptions ValidServiceUpdate() => new()
    {
        ServiceId = "service-id",
        Version = 1,
        Spec = new SwarmServiceSpecOptions
        {
            Name = "service",
            Image = "nginx:latest"
        }
    };

    private static SwarmServiceSpecOptions Baseline() => new()
    {
        Name = "web",
        Image = "example/web:1.0",
        Replicas = 2,
        EnvironmentVariables = new[] { "APP_ENV=production" },
        PublishedPorts = new[] { new SwarmPublishedPortOptions(80, 8080) },
        Mounts = new[] { new SwarmMountOptions(SwarmMountKind.Volume, "legacy-data", "/legacy") },
        Networks = new[] { new SwarmNetworkAttachmentOptions("legacy-network") }
    };
}
