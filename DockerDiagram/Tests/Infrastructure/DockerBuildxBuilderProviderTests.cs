using DockerDiagram.Contracts;
using DockerDiagram.Infrastructure;
using DockerDiagram.Models;

namespace DockerDiagram.Tests;

public sealed class DockerBuildxBuilderProviderTests
{
    [Fact]
    public async Task GetBuildersAsyncMapsValidRowsAndReportsDiscoveryFailures()
    {
        {
            var runner = new StubBuildxCommandRunner
            {
                Result = new BuildxCommandResult(
                    0,
                    """
                    {"Current":false,"Driver":"docker","Name":"default","Nodes":[{"Name":"default","Endpoint":"default","Status":"running","Buildkit":"v0.13.2","Platforms":"linux/amd64, linux/386"}]}
                    {"Current":true,"Driver":"docker-container","Name":"remote","Nodes":[{"Name":"healthy","Endpoint":"production","Status":"running","BuildKit":"v0.13.2","Platforms":["linux/amd64","linux/arm64*"]},{"Name":"offline","Endpoint":"ssh://arm.example","Status":"stopped","Buildkit":"v0.13.3","Platforms":["linux/arm/v7"],"Error":"node unavailable"}]}
                    """,
                    string.Empty)
            };
            var profile = new ConnectionProfile
            {
                Type = EndpointType.DockerContext,
                DockerContextName = "production",
                DockerEndpoint = "tcp://manager.example:2376"
            };

            IReadOnlyList<BuildxBuilderInfo> builders =
                await new DockerBuildxBuilderProvider(runner, profile).GetBuildersAsync();

            Assert.Equal(["remote", "default"], builders.Select(builder => builder.Name));
            BuildxBuilderInfo current = builders[0];
            Assert.True(current.IsCurrent);
            Assert.True(current.IsAvailable);
            Assert.Equal("running, stopped", current.Status);
            Assert.Equal("v0.13.2, v0.13.3", current.BuildKitVersion);
            Assert.Equal(["linux/amd64", "linux/arm/v7", "linux/arm64"], current.Platforms);
            Assert.Equal("node unavailable", current.AllErrors);
            Assert.Equal(BuildxEndpointMatch.MatchesActiveConnection, current.NodeDetails[0].EndpointMatch);
            Assert.Equal(BuildxCommandBuilder.CreateBuilderListArguments(), runner.Arguments);
        }

        {
            var failedRunner = new StubBuildxCommandRunner
            {
                Result = new BuildxCommandResult(1, string.Empty, "buildx plugin is missing")
            };
            InvalidOperationException cliError = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                new DockerBuildxBuilderProvider(failedRunner).GetBuildersAsync());
            Assert.Contains("buildx plugin is missing", cliError.Message, StringComparison.Ordinal);

            var mixedRunner = new StubBuildxCommandRunner
            {
                Result = new BuildxCommandResult(
                    0,
                    """
                    not-json
                    []
                    {"Current":true,"Driver":"docker","Name":"default","Nodes":[]}
                    {"Current":false,"Driver":"docker-container","Name":"DEFAULT","Nodes":[]}
                    {"Current":false,"Driver":"docker","Name":"","Nodes":[]}
                    """,
                    string.Empty)
            };
            BuildxBuilderInfo builder = Assert.Single(
                await new DockerBuildxBuilderProvider(mixedRunner).GetBuildersAsync());
            Assert.Equal("default", builder.Name);

            var emptyRunner = new StubBuildxCommandRunner
            {
                Result = new BuildxCommandResult(0, "not-json\n{\"Name\":\"\"}", string.Empty)
            };
            InvalidOperationException emptyError = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                new DockerBuildxBuilderProvider(emptyRunner).GetBuildersAsync());
            Assert.Contains("정보를 반환하지 않았습니다", emptyError.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task ProviderForwardsCancellationAndEndpointMatcherSeparatesConnections()
    {
        var runner = new StubBuildxCommandRunner
        {
            Result = new BuildxCommandResult(
                0,
                "{\"Current\":true,\"Driver\":\"docker\",\"Name\":\"default\",\"Nodes\":[]}",
                string.Empty)
        };
        using var cancellation = new CancellationTokenSource();

        await new DockerBuildxBuilderProvider(runner).GetBuildersAsync(cancellation.Token);

        Assert.Equal(cancellation.Token, runner.CancellationToken);
        Assert.Equal(
            BuildxEndpointMatch.MatchesActiveConnection,
            BuildxEndpointMatcher.Match(
                "default",
                new ConnectionProfile { Type = EndpointType.Local }));
        Assert.Equal(
            BuildxEndpointMatch.MatchesActiveConnection,
            BuildxEndpointMatcher.Match(
                "production",
                new ConnectionProfile
                {
                    Type = EndpointType.DockerContext,
                    DockerContextName = "production"
                }));
        Assert.Equal(
            BuildxEndpointMatch.DifferentConnection,
            BuildxEndpointMatcher.Match(
                "staging",
                new ConnectionProfile
                {
                    Type = EndpointType.DockerContext,
                    DockerContextName = "production"
                }));
    }
}

internal sealed class StubBuildxCommandRunner : IBuildxCommandRunner
{
    public BuildxCommandResult Result { get; set; } = new(0, string.Empty, string.Empty);
    public IReadOnlyList<string>? Arguments { get; private set; }
    public CancellationToken CancellationToken { get; private set; }
    public Func<IReadOnlyList<string>, IProgress<BuildxOutputLine>?, CancellationToken, Task<BuildxCommandResult>>? Handler { get; set; }

    public Task<BuildxCommandResult> RunAsync(
        IReadOnlyList<string> arguments,
        IProgress<BuildxOutputLine>? progress = null,
        CancellationToken cancellationToken = default)
    {
        Arguments = arguments;
        CancellationToken = cancellationToken;
        return Handler?.Invoke(arguments, progress, cancellationToken) ?? Task.FromResult(Result);
    }
}
