using DockerDiagram.Models;
using DockerDiagram.ViewModels;

namespace DockerDiagram.Tests;

public sealed class AdvancedImageBuildSettingsViewModelTests
{
    [Fact]
    public void TryCreateRequestMapsAdvancedSettingsAndRejectsDuplicateArguments()
    {
        {
            var settings = new AdvancedImageBuildSettingsViewModel([CreateBuilder("desktop-linux", isCurrent: true)])
            {
                ImageReference = " registry.example.com/team/app:2 ",
                BuildContextPath = " C:\\source ",
                DockerfilePath = " C:\\source\\Dockerfile ",
                BuilderName = " desktop-linux ",
                PlatformsText = "linux/amd64, linux/arm64",
                BuildArgumentsText = "CONFIGURATION=Release\nTOKEN=value=with=equals",
                SecretsText = "nuget=file:C:\\secrets\\nuget.config\nnpm=env:NPM_TOKEN",
                TargetStage = " runtime ",
                Pull = true,
                NoCache = true,
                SelectedOutput = FindOutput(ImageBuildOutputType.LocalDirectory),
                OutputLocation = " C:\\exports\\site "
            };

            bool created = settings.TryCreateRequest(out ImageBuildRequest? request, out string error);

            Assert.True(created, error);
            Assert.NotNull(request);
            Assert.Equal(ImageBuildBackend.Buildx, request.Backend);
            Assert.Equal("registry.example.com/team/app:2", request.ImageReference);
            Assert.Equal("C:\\source", request.BuildContextPath);
            BuildxImageBuildOptions options = Assert.IsType<BuildxImageBuildOptions>(request.BuildxOptions);
            Assert.Equal("desktop-linux", options.BuilderName);
            Assert.Equal(["linux/amd64", "linux/arm64"], options.Platforms);
            Assert.Equal("Release", options.BuildArguments["CONFIGURATION"]);
            Assert.Equal("value=with=equals", options.BuildArguments["TOKEN"]);
            Assert.Equal(
                [
                    new BuildxBuildSecret("nuget", BuildxSecretSourceType.File, "C:\\secrets\\nuget.config"),
                    new BuildxBuildSecret("npm", BuildxSecretSourceType.Environment, "NPM_TOKEN")
                ],
                options.Secrets);
            Assert.Equal("runtime", options.TargetStage);
            Assert.True(options.Pull);
            Assert.True(options.NoCache);
            Assert.Equal(ImageBuildOutputType.LocalDirectory, options.OutputType);
            Assert.Equal("C:\\exports\\site", options.OutputLocation);
        }

        {
            AdvancedImageBuildSettingsViewModel settings = ValidSettings();
            settings.BuildArgumentsText =
                "# build configuration\n EMPTY=  value with spaces  \nVERSION=1=2";

            Assert.True(
                settings.TryCreateRequest(out ImageBuildRequest? request, out string firstError),
                firstError);
            BuildxImageBuildOptions options = Assert.IsType<BuildxImageBuildOptions>(request?.BuildxOptions);
            Assert.Equal("  value with spaces", options.BuildArguments["EMPTY"]);
            Assert.Equal("1=2", options.BuildArguments["VERSION"]);

            settings.BuildArgumentsText = "VERSION=1\nVERSION=2";
            Assert.False(settings.TryCreateRequest(out request, out string duplicateError));
            Assert.Null(request);
            Assert.Contains("중복", duplicateError, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void BuilderSelectionSurfacesCapabilitiesWarningsAndSelectionErrors()
    {
        BuildxBuilderInfo stopped = new(
            "default",
            true,
            "docker",
            "stopped",
            "v0.13.2",
            ["linux/amd64", "linux/arm64"],
            string.Empty);
        BuildxBuilderInfo unavailable = new(
            "offline",
            false,
            "docker-container",
            string.Empty,
            string.Empty,
            [],
            "builder connection failed");
        var settings = new AdvancedImageBuildSettingsViewModel([stopped, unavailable])
        {
            ImageReference = "registry.example.com/team/app:1",
            BuildContextPath = "C:\\source",
            DockerfilePath = "C:\\source\\Dockerfile",
            PlatformsText = "linux/amd64,linux/arm64",
            SelectedOutput = FindOutput(ImageBuildOutputType.DockerImageStore)
        };

        Assert.True(
            settings.TryCreateRequest(out ImageBuildRequest? request, out string warningError),
            warningError);
        Assert.NotNull(request);
        Assert.Contains("다중 플랫폼", settings.PreflightWarning, StringComparison.Ordinal);
        Assert.Contains("자동으로 기동", settings.PreflightWarning, StringComparison.Ordinal);

        settings.BuilderName = "offline";
        Assert.False(settings.TryCreateRequest(out request, out string unavailableError));
        Assert.Contains("builder connection failed", unavailableError, StringComparison.Ordinal);

        settings.BuilderName = "missing";
        Assert.False(settings.TryCreateRequest(out request, out string missingError));
        Assert.Contains("missing", missingError, StringComparison.Ordinal);
    }

    private static AdvancedImageBuildSettingsViewModel ValidSettings() => new()
    {
        ImageReference = "example/api:1",
        BuildContextPath = "C:\\source",
        DockerfilePath = "C:\\source\\Dockerfile",
        PlatformsText = "linux/amd64"
    };

    private static ImageBuildOutputChoice FindOutput(ImageBuildOutputType type) =>
        new AdvancedImageBuildSettingsViewModel().OutputChoices.Single(choice => choice.Type == type);

    private static BuildxBuilderInfo CreateBuilder(string name, bool isCurrent = false) =>
        new(
            name,
            isCurrent,
            "docker-container",
            "running",
            "v0.13.2",
            ["linux/amd64", "linux/arm64"],
            string.Empty);
}
