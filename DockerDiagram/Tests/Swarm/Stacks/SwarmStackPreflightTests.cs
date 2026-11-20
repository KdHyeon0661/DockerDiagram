using DockerDiagram.ApplicationServices;

namespace DockerDiagram.Tests;

public sealed class SwarmStackPreflightTests
{
    [Fact]
    public void PreflightBlocksInvalidInputsAndReportsDeploymentSpecificWarnings()
    {
        PreflightBlocksUnusableBuildAndYamlButWarnsForRegistryBackedBuild();
        PreflightReportsLocalMountRiskOnlyForMultiNodeDeployment();
    }

    private static void PreflightBlocksUnusableBuildAndYamlButWarnsForRegistryBackedBuild()
    {
        const string buildOnly = """
            services:
              api:
                build: ./api
            """;
        const string buildWithImage = """
            services:
              api:
                build: ./api
                image: registry.example/team/api:1
            """;

        SwarmStackPreflightReport blocked = SwarmStackPreflightAnalyzer.Analyze(buildOnly, 1);
        SwarmStackPreflightReport warning = SwarmStackPreflightAnalyzer.Analyze(buildWithImage, 1);
        SwarmStackPreflightReport invalid = SwarmStackPreflightAnalyzer.Analyze(
            "services: [unterminated",
            1);

        Assert.Contains(blocked.BlockingIssues, issue =>
            issue.Message.Contains("Registry", StringComparison.Ordinal));
        Assert.Empty(warning.BlockingIssues);
        Assert.Contains(warning.Warnings, issue =>
            issue.Message.Contains("build", StringComparison.OrdinalIgnoreCase));
        Assert.Single(invalid.BlockingIssues);
    }

    private static void PreflightReportsLocalMountRiskOnlyForMultiNodeDeployment()
    {
        const string yaml = """
            services:
              api:
                image: nginx:alpine
                volumes:
                  - ./config:/app/config:ro
                  - app-data:/app/data
            volumes:
              app-data:
            """;

        SwarmStackPreflightReport multiNode = SwarmStackPreflightAnalyzer.Analyze(yaml, 3);
        SwarmStackPreflightReport singleNode = SwarmStackPreflightAnalyzer.Analyze(yaml, 1);

        Assert.Contains(multiNode.Warnings, issue =>
            issue.Message.Contains("bind mount", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(multiNode.Warnings, issue =>
            issue.Message.Contains("local volume", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(multiNode.Warnings, issue =>
            issue.Message.Contains("Registry", StringComparison.Ordinal));
        Assert.Empty(singleNode.Issues);
    }
}
