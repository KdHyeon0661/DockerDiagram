using DockerDiagram.Infrastructure;

namespace DockerDiagram.Tests;

public sealed class DockerImageReferenceParserTests
{
    [Fact]
    public void SplitHandlesDefaultTagsRegistryPortsExplicitTagsAndWhitespace()
    {
        Assert.Equal(
            ("nginx", "latest"),
            DockerImageReferenceParser.Split("nginx", "latest"));
        Assert.Equal(
            ("nginx", "1.27"),
            DockerImageReferenceParser.Split("nginx:1.27", "latest"));
        Assert.Equal(
            ("registry.example:5000/team/api", "2"),
            DockerImageReferenceParser.Split(
                "registry.example:5000/team/api:2",
                "latest"));
        Assert.Equal(
            ("registry.example:5000/team/api", "stable"),
            DockerImageReferenceParser.Split(
                "registry.example:5000/team/api",
                "stable"));
        Assert.Equal(
            ("alpine", "3.20"),
            DockerImageReferenceParser.Split("  alpine:3.20  ", "latest"));
    }
}
