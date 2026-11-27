using DockerDiagram.Infrastructure;
using DockerDiagram.Models;

namespace DockerDiagram.Tests;

public sealed class SwarmServiceContractTests
{
    [Fact]
    public void ResolveMapsExistingRuntimeState()
    {
        (RuntimeBindingState bindingState, bool isCreating, bool isCreationFailed, bool isRuntimeAvailable, bool isBoundToEngine, SwarmServiceLifecycleState expected)[] cases =
        [
            (RuntimeBindingState.Draft, false, false, true, false, SwarmServiceLifecycleState.Draft),
            (RuntimeBindingState.Applying, true, false, true, false, SwarmServiceLifecycleState.Creating),
            (RuntimeBindingState.Error, false, true, true, false, SwarmServiceLifecycleState.Failed),
            (RuntimeBindingState.Bound, false, false, false, true, SwarmServiceLifecycleState.Offline),
            (RuntimeBindingState.Missing, false, false, true, false, SwarmServiceLifecycleState.Offline),
            (RuntimeBindingState.Bound, false, false, true, true, SwarmServiceLifecycleState.Bound)
        ];

        Assert.All(cases, testCase =>
        {
            var (bindingState, isCreating, isCreationFailed, isRuntimeAvailable, isBoundToEngine, expected) = testCase;
            SwarmServiceLifecycleState actual = SwarmServiceLifecycle.Resolve(
                bindingState,
                isCreating,
                isCreationFailed,
                isRuntimeAvailable,
                isBoundToEngine);

            Assert.Equal(expected, actual);
        });
    }

    [Fact]
    public void LifecycleTransitionsFollowSupportedStateChanges()
    {
        (SwarmServiceLifecycleState Current, SwarmServiceLifecycleState Next, bool Allowed)[] transitions =
        [
            (SwarmServiceLifecycleState.Draft, SwarmServiceLifecycleState.Creating, true),
            (SwarmServiceLifecycleState.Creating, SwarmServiceLifecycleState.Bound, true),
            (SwarmServiceLifecycleState.Creating, SwarmServiceLifecycleState.Failed, true),
            (SwarmServiceLifecycleState.Failed, SwarmServiceLifecycleState.Creating, true),
            (SwarmServiceLifecycleState.Bound, SwarmServiceLifecycleState.Offline, true),
            (SwarmServiceLifecycleState.Offline, SwarmServiceLifecycleState.Bound, true),
            (SwarmServiceLifecycleState.Draft, SwarmServiceLifecycleState.Bound, false),
        ];
        Assert.All(transitions, transition => Assert.Equal(
            transition.Allowed, SwarmServiceLifecycle.CanTransition(transition.Current, transition.Next)));
    }

    [Fact]
    public void MutationResponsesRequireCreationIdentityAndNormalizeWarnings()
    {
        (string Response, string[] Warnings)[] cases =
        [
            ("""{ "ID": " service-123 ", "Warnings": [" first warning ", "", null] }""", ["first warning"]),
            ("""{ "ID": "service-123", "Warnings": null }""", []),
            ("""{ "ID": "service-123" }""", [])
        ];
        Assert.All(cases, testCase =>
        {
            SwarmServiceCreateApiResponse result = SwarmServiceMutationResponseParser.ParseCreate(testCase.Response);
            Assert.Equal("service-123", result.ServiceId);
            Assert.Equal(testCase.Warnings, result.Warnings);
        });

        Assert.Throws<InvalidOperationException>(() =>
            SwarmServiceMutationResponseParser.ParseCreate("""{ "Warnings": [] }"""));
        Assert.Empty(SwarmServiceMutationResponseParser.ParseUpdateWarnings(string.Empty));
    }

    [Fact]
    public void ServiceContractsValidateSpecsAndNormalizeMutationIdentity()
    {
        {
            CreateValidSpec().Validate();

            SwarmServiceMutationResult result = SwarmServiceMutationResult.Create(" service-id ");

            Assert.Equal("service-id", result.ServiceId);
            Assert.Empty(result.Warnings);
        }

        {
            foreach (string name in new[] { string.Empty, "contains space", "-starts-with-dash" })
            {
                Assert.Throws<ArgumentException>(() => CreateValidSpec(name).Validate());
            }

            var globalWithReplicas = new SwarmServiceSpecOptions
            {
                Name = "global-agent",
                Image = "example/agent:latest",
                Mode = SwarmServiceModeKind.Global,
                Replicas = 1
            };
            var duplicatePort = new SwarmServiceSpecOptions
            {
                Name = "web-api",
                Image = "example/web-api:1.0",
                PublishedPorts = new[]
                {
                    new SwarmPublishedPortOptions(80, 8080),
                    new SwarmPublishedPortOptions(8080, 8080)
                }
            };

            Assert.Throws<ArgumentException>(globalWithReplicas.Validate);
            Assert.Throws<ArgumentException>(duplicatePort.Validate);
            Assert.Throws<ArgumentException>(
                new SwarmServiceUpdateOptions { Spec = CreateValidSpec() }.Validate);
        }
    }

    private static SwarmServiceSpecOptions CreateValidSpec(string name = "web-api") => new()
    {
        Name = name,
        Image = "example/web-api:1.0",
        Mode = SwarmServiceModeKind.Replicated,
        Replicas = 2,
        EnvironmentVariables = new[] { "ASPNETCORE_ENVIRONMENT=Production" },
        PublishedPorts = new[] { new SwarmPublishedPortOptions(8080, 8080) },
        Networks = new[] { new SwarmNetworkAttachmentOptions("frontend") },
        Mounts = new[] { new SwarmMountOptions(SwarmMountKind.Volume, "web-data", "/data") }
    };
}
