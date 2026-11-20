using DockerDiagram.Infrastructure;
using DockerDiagram.Models;

namespace DockerDiagram.Tests;

public sealed class SwarmServiceContractTests
{
    [Theory]
    [InlineData(RuntimeBindingState.Draft, false, false, true, false, SwarmServiceLifecycleState.Draft)]
    [InlineData(RuntimeBindingState.Applying, true, false, true, false, SwarmServiceLifecycleState.Creating)]
    [InlineData(RuntimeBindingState.Error, false, true, true, false, SwarmServiceLifecycleState.Failed)]
    [InlineData(RuntimeBindingState.Bound, false, false, false, true, SwarmServiceLifecycleState.Offline)]
    [InlineData(RuntimeBindingState.Missing, false, false, true, false, SwarmServiceLifecycleState.Offline)]
    [InlineData(RuntimeBindingState.Bound, false, false, true, true, SwarmServiceLifecycleState.Bound)]
    public void ResolveMapsExistingRuntimeState(
        RuntimeBindingState bindingState,
        bool isCreating,
        bool isCreationFailed,
        bool isRuntimeAvailable,
        bool isBoundToEngine,
        SwarmServiceLifecycleState expected)
    {
        SwarmServiceLifecycleState actual = SwarmServiceLifecycle.Resolve(
            bindingState,
            isCreating,
            isCreationFailed,
            isRuntimeAvailable,
            isBoundToEngine);

        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData(SwarmServiceLifecycleState.Draft, SwarmServiceLifecycleState.Creating)]
    [InlineData(SwarmServiceLifecycleState.Creating, SwarmServiceLifecycleState.Bound)]
    [InlineData(SwarmServiceLifecycleState.Creating, SwarmServiceLifecycleState.Failed)]
    [InlineData(SwarmServiceLifecycleState.Failed, SwarmServiceLifecycleState.Creating)]
    [InlineData(SwarmServiceLifecycleState.Bound, SwarmServiceLifecycleState.Offline)]
    [InlineData(SwarmServiceLifecycleState.Offline, SwarmServiceLifecycleState.Bound)]
    public void CanTransitionAllowsSupportedTransitions(
        SwarmServiceLifecycleState current,
        SwarmServiceLifecycleState next)
    {
        Assert.True(SwarmServiceLifecycle.CanTransition(current, next));
    }

    [Fact]
    public void CanTransitionDoesNotSkipCreationFromDraftToBound()
    {
        Assert.False(SwarmServiceLifecycle.CanTransition(
            SwarmServiceLifecycleState.Draft,
            SwarmServiceLifecycleState.Bound));
    }

    private static readonly string[] ParseCreateReadsIdAndNonEmptyWarningsExpectedValues = new[] { "first warning" };

    [Fact]
    public void ParseCreateReadsIdAndNonEmptyWarnings()
    {
        SwarmServiceCreateApiResponse result = SwarmServiceMutationResponseParser.ParseCreate(
            """{ "ID": " service-123 ", "Warnings": [" first warning ", "", null] }""");

        Assert.Equal("service-123", result.ServiceId);
        Assert.Equal(ParseCreateReadsIdAndNonEmptyWarningsExpectedValues, result.Warnings);
    }

    [Fact]
    public void ParseCreateRejectsMissingId()
    {
        Assert.Throws<InvalidOperationException>(() =>
            SwarmServiceMutationResponseParser.ParseCreate("""{ "Warnings": [] }"""));
    }

    [Fact]
    public void ParseUpdateWarningsAllowsEmptyResponse()
    {
        Assert.Empty(SwarmServiceMutationResponseParser.ParseUpdateWarnings(string.Empty));
    }

    [Theory]
    [InlineData("""{ "ID": "service-123", "Warnings": null }""")]
    [InlineData("""{ "ID": "service-123" }""")]
    public void ParseCreateTreatsMissingOrNullWarningsAsEmpty(string response)
    {
        SwarmServiceCreateApiResponse result =
            SwarmServiceMutationResponseParser.ParseCreate(response);

        Assert.Equal("service-123", result.ServiceId);
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public void ServiceContractsAcceptValidSpecsAndNormalizeMutationResults()
    {
        CreateValidSpec().Validate();

        SwarmServiceMutationResult result = SwarmServiceMutationResult.Create(" service-id ");

        Assert.Equal("service-id", result.ServiceId);
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public void ServiceContractsRejectInvalidNamesModesPortsAndUpdateIdentity()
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
