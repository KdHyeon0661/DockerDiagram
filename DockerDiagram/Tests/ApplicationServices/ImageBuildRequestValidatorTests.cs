using DockerDiagram.ApplicationServices;
using DockerDiagram.Models;

namespace DockerDiagram.Tests;

public sealed class ImageBuildRequestValidatorTests
{
    [Fact]
    public void ValidateAppliesPlatformAndOptionRulesForEachBackend()
    {
        {
            ImageBuildRequestValidator.Validate(CreateBuildxRequest(
                ImageBuildOutputType.Registry,
                ["darwin", "linux/amd64", "linux/arm/v7"]));
            ImageBuildRequestValidator.Validate(CreateBuildxRequest(
                ImageBuildOutputType.DockerImageStore,
                ["local"]));
            ImageBuildRequestValidator.Validate(CreateBuildxRequest(
                ImageBuildOutputType.DockerImageStore,
                ["linux/amd64", "linux/arm64"]));
        }

        {
            ImageBuildRequest buildx = CreateBuildxRequest(ImageBuildOutputType.Registry);
            ImageBuildRequest engineWithBuildxOptions = buildx with
            {
                Backend = ImageBuildBackend.DockerEngineApi
            };
            var buildxWithoutOptions = new ImageBuildRequest(
                "example/api:1",
                "C:\\source",
                "C:\\source\\Dockerfile",
                ImageBuildBackend.Buildx);
            ImageBuildRequest unknownBackend = buildx with
            {
                Backend = (ImageBuildBackend)999
            };

            Assert.Contains(
                "Docker Engine API",
                Assert.Throws<ArgumentException>(() =>
                    ImageBuildRequestValidator.Validate(engineWithBuildxOptions)).Message,
                StringComparison.Ordinal);
            Assert.Contains(
                "Buildx 빌드 옵션",
                Assert.Throws<ArgumentException>(() =>
                    ImageBuildRequestValidator.Validate(buildxWithoutOptions)).Message,
                StringComparison.Ordinal);
            Assert.Throws<ArgumentOutOfRangeException>(() =>
                ImageBuildRequestValidator.Validate(unknownBackend));
        }
    }

    [Fact]
    public void ValidateEnforcesExporterLocationAndArchivePlatformRules()
    {
        foreach (ImageBuildOutputType outputType in new[]
                 {
                     ImageBuildOutputType.OciArchive,
                     ImageBuildOutputType.DockerArchive,
                     ImageBuildOutputType.LocalDirectory
                 })
        {
            Assert.Contains(
                "출력 경로",
                Assert.Throws<ArgumentException>(() =>
                    ImageBuildRequestValidator.Validate(CreateBuildxRequest(outputType))).Message,
                StringComparison.Ordinal);
        }

        ImageBuildRequest multiPlatformArchive = CreateBuildxRequest(
            ImageBuildOutputType.DockerArchive,
            ["linux/amd64", "linux/arm64"],
            "C:\\output\\app.tar");

        Assert.Contains(
            "여러 플랫폼",
            Assert.Throws<ArgumentException>(() =>
                ImageBuildRequestValidator.Validate(multiPlatformArchive)).Message,
            StringComparison.Ordinal);
    }

    [Fact]
    public void ValidateChecksNamesCollectionsAndSecretSources()
    {
        {
            ImageBuildRequest invalidBuilder = WithOptions(options => options with { BuilderName = "builder name" });
            ImageBuildRequest duplicatePlatforms = WithOptions(options => options with
            {
                Platforms = ["linux/amd64", "LINUX/AMD64"]
            });
            ImageBuildRequest nullPlatform = WithOptions(options => options with { Platforms = [null!] });
            ImageBuildRequest invalidArgument = WithOptions(options => options with
            {
                BuildArguments = new Dictionary<string, string> { ["BAD-NAME"] = "value" }
            });
            ImageBuildRequest invalidTarget = WithOptions(options => options with { TargetStage = "bad stage" });
            ImageBuildRequest nullArguments = WithOptions(options => options with { BuildArguments = null! });
            ImageBuildRequest unknownOutput = WithOptions(options => options with
            {
                OutputType = (ImageBuildOutputType)999
            });

            Assert.Contains("builder 이름", ValidationError(invalidBuilder), StringComparison.Ordinal);
            Assert.Contains("중복", ValidationError(duplicatePlatforms), StringComparison.Ordinal);
            Assert.Contains("플랫폼 형식", ValidationError(nullPlatform), StringComparison.Ordinal);
            Assert.Contains("build argument 이름", ValidationError(invalidArgument), StringComparison.Ordinal);
            Assert.Contains("target stage", ValidationError(invalidTarget), StringComparison.Ordinal);
            Assert.Contains("build arguments 목록", ValidationError(nullArguments), StringComparison.Ordinal);
            Assert.Throws<ArgumentOutOfRangeException>(() =>
                ImageBuildRequestValidator.Validate(unknownOutput));
        }

        {
            ImageBuildRequest valid = WithOptions(options => options with
            {
                Secrets =
                [
                    new BuildxBuildSecret("nuget", BuildxSecretSourceType.File, "C:\\secrets\\nuget.config"),
                    new BuildxBuildSecret("npm", BuildxSecretSourceType.Environment, "NPM_TOKEN")
                ]
            });
            ImageBuildRequest duplicate = WithOptions(options => options with
            {
                Secrets =
                [
                    new BuildxBuildSecret("token", BuildxSecretSourceType.Environment, "TOKEN_A"),
                    new BuildxBuildSecret("token", BuildxSecretSourceType.Environment, "TOKEN_B")
                ]
            });

            ImageBuildRequestValidator.Validate(valid);
            Assert.Contains("중복", ValidationError(duplicate), StringComparison.Ordinal);
        }
    }

    private static string ValidationError(ImageBuildRequest request) =>
        Assert.Throws<ArgumentException>(() => ImageBuildRequestValidator.Validate(request)).Message;

    private static ImageBuildRequest WithOptions(
        Func<BuildxImageBuildOptions, BuildxImageBuildOptions> transform)
    {
        ImageBuildRequest request = CreateBuildxRequest(ImageBuildOutputType.Registry);
        return request with { BuildxOptions = transform(request.BuildxOptions!) };
    }

    private static ImageBuildRequest CreateBuildxRequest(
        ImageBuildOutputType outputType,
        IReadOnlyList<string>? platforms = null,
        string outputLocation = "") =>
        new("example/api:1", "C:\\source", "C:\\source\\Dockerfile", ImageBuildBackend.Buildx)
        {
            BuildxOptions = new BuildxImageBuildOptions(
                "desktop-linux",
                platforms ?? ["linux/amd64"],
                new Dictionary<string, string> { ["CONFIGURATION"] = "Release" },
                "runtime",
                Pull: true,
                NoCache: false,
                outputType,
                outputLocation)
        };
}
