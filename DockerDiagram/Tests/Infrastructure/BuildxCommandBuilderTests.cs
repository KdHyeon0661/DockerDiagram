using DockerDiagram.Infrastructure;
using DockerDiagram.Models;

namespace DockerDiagram.Tests;

public sealed class BuildxCommandBuilderTests
{
    [Fact]
    public void CommandConstructionPreservesArgumentValuesAndRespectsTheDockerContext()
    {
        {
            ImageBuildRequest request = CreateRequest(
                ImageBuildOutputType.OciArchive,
                "C:\\output folder\\app.oci.tar") with
            {
                BuildxOptions = CreateRequest(
                    ImageBuildOutputType.OciArchive,
                    "C:\\output folder\\app.oci.tar").BuildxOptions! with
                {
                    Secrets =
                    [
                        new BuildxBuildSecret("npm", BuildxSecretSourceType.Environment, "NPM_TOKEN"),
                        new BuildxBuildSecret("nuget", BuildxSecretSourceType.File, "C:\\secret,files\\nuget.config")
                    ]
                }
            };

            IReadOnlyList<string> arguments = BuildxCommandBuilder.CreateBuildArguments(
                request,
                "C:\\temp folder\\metadata.json");

            Assert.Equal("C:\\source folder\\Dockerfile.custom", ValueAfter(arguments, "--file"));
            Assert.Equal("registry.example.com/team/app:2", ValueAfter(arguments, "--tag"));
            Assert.Equal("desktop-linux", ValueAfter(arguments, "--builder"));
            Assert.Equal("linux/amd64,linux/arm64", ValueAfter(arguments, "--platform"));
            Assert.Equal("runtime", ValueAfter(arguments, "--target"));
            Assert.Contains("--pull", arguments);
            Assert.Contains("--no-cache", arguments);
            Assert.Equal("type=oci,dest=C:\\output folder\\app.oci.tar", ValueAfter(arguments, "--output"));
            Assert.Equal("C:\\source folder", arguments[^1]);
            Assert.Equal(
                ["CONFIGURATION=Release", "TOKEN=value with spaces=and=equals"],
                ValuesAfter(arguments, "--build-arg").OrderBy(value => value));
            Assert.Equal(
                [
                    "type=env,id=npm,src=NPM_TOKEN",
                    "type=file,id=nuget,src=\"C:\\secret,files\\nuget.config\""
                ],
                ValuesAfter(arguments, "--secret"));
            Assert.DoesNotContain(arguments, argument => argument.Contains("secret-value", StringComparison.Ordinal));
        }

        {
            ImageBuildRequest request = CreateRequest(ImageBuildOutputType.Registry, string.Empty);
            request = request with
            {
                BuildxOptions = request.BuildxOptions! with
                {
                    BuilderName = "  desktop-linux  ",
                    Platforms = [" linux/amd64 ", "linux/arm64/v8"],
                    BuildArguments = new Dictionary<string, string>(),
                    TargetStage = "  runtime  ",
                    Pull = false,
                    NoCache = false
                }
            };

            IReadOnlyList<string> arguments = BuildxCommandBuilder.CreateBuildArguments(
                request,
                "metadata.json");
            var profile = new ConnectionProfile
            {
                Type = EndpointType.DockerContext,
                DockerContextName = "production"
            };
            System.Diagnostics.ProcessStartInfo startInfo =
                DockerBuildxCommandRunner.CreateStartInfo(arguments, profile);

            Assert.Equal("desktop-linux", ValueAfter(arguments, "--builder"));
            Assert.Equal("linux/amd64,linux/arm64/v8", ValueAfter(arguments, "--platform"));
            Assert.Equal("runtime", ValueAfter(arguments, "--target"));
            Assert.DoesNotContain("--build-arg", arguments);
            Assert.DoesNotContain("--pull", arguments);
            Assert.DoesNotContain("--no-cache", arguments);
            Assert.Equal("docker", startInfo.FileName);
            Assert.False(startInfo.UseShellExecute);
            Assert.Equal(arguments, startInfo.ArgumentList);
            Assert.Equal("production", startInfo.Environment["DOCKER_CONTEXT"]);
            Assert.False(startInfo.Environment.ContainsKey("DOCKER_HOST"));
        }
    }

    [Fact]
    public void CreateBuildArgumentsMapsExporterSemanticsAndEscapesCsvDestinations()
    {
        Assert.Contains("--load", BuildxCommandBuilder.CreateBuildArguments(
            CreateRequest(ImageBuildOutputType.DockerImageStore, string.Empty),
            "metadata.json"));
        Assert.Contains("--push", BuildxCommandBuilder.CreateBuildArguments(
            CreateRequest(ImageBuildOutputType.Registry, string.Empty),
            "metadata.json"));
        Assert.Equal(
            "type=cacheonly",
            ValueAfter(
                BuildxCommandBuilder.CreateBuildArguments(
                    CreateRequest(ImageBuildOutputType.CacheOnly, string.Empty),
                    "metadata.json"),
                "--output"));
        Assert.Equal(
            "type=local,dest=\"C:\\output,\"\"quoted\"\"\"",
            ValueAfter(
                BuildxCommandBuilder.CreateBuildArguments(
                    CreateRequest(ImageBuildOutputType.LocalDirectory, "C:\\output,\"quoted\""),
                    "metadata.json"),
                "--output"));
    }

    private static string[] ValuesAfter(
        IReadOnlyList<string> arguments,
        string flag) =>
        arguments
            .Select((value, index) => (value, index))
            .Where(item => item.value == flag)
            .Select(item => arguments[item.index + 1])
            .ToArray();

    private static string ValueAfter(IReadOnlyList<string> arguments, string flag)
    {
        int index = arguments.ToList().IndexOf(flag);
        Assert.True(index >= 0 && index + 1 < arguments.Count);
        return arguments[index + 1];
    }

    private static ImageBuildRequest CreateRequest(
        ImageBuildOutputType outputType,
        string outputLocation) =>
        new(
            "registry.example.com/team/app:2",
            "C:\\source folder",
            "C:\\source folder\\Dockerfile.custom",
            ImageBuildBackend.Buildx)
        {
            BuildxOptions = new BuildxImageBuildOptions(
                "desktop-linux",
                ["linux/amd64", "linux/arm64"],
                new Dictionary<string, string>
                {
                    ["TOKEN"] = "value with spaces=and=equals",
                    ["CONFIGURATION"] = "Release"
                },
                "runtime",
                Pull: true,
                NoCache: true,
                outputType,
                outputLocation)
        };
}
