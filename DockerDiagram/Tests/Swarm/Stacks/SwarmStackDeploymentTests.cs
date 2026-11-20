using DockerDiagram.ApplicationServices;
using DockerDiagram.Contracts;
using DockerDiagram.Infrastructure;
using DockerDiagram.Models;
using System.Text;
using System.Text.Json;

namespace DockerDiagram.Tests;

public sealed class SwarmStackDeploymentTests
{
    private static readonly string[] SuggestUniqueIsScopedByCallerAndCaseInsensitiveExpectedValues1 = new[] { "dev", "PROD", "prod-2" };
    private static readonly string[] SuggestUniqueIsScopedByCallerAndCaseInsensitiveExpectedValues2 = new[] { "other-workspace-stack" };

    [Fact]
    public void SuggestUniqueIsScopedByCallerAndCaseInsensitive()
    {
        string suggestion = SwarmStackIdentityPolicy.SuggestUnique(
            "prod",
            SuggestUniqueIsScopedByCallerAndCaseInsensitiveExpectedValues1);

        Assert.Equal("prod-3", suggestion);
        Assert.True(SwarmStackIdentityPolicy.IsUnique("prod", SuggestUniqueIsScopedByCallerAndCaseInsensitiveExpectedValues2));
    }

    private static readonly string[] ExpectedRemoveArguments = ["stack", "rm", "prod"];

    [Fact]
    public void StackNameDocumentAndServiceSelectionContractsRemainCompatible()
    {
        foreach (string name in new[] { "web", "prod-stack", "a.b_c-1" })
        {
            SwarmStackNamePolicy.Validate(name);
        }
        foreach (string name in new[] { string.Empty, "UpperCase", "-starts-with-dash", "contains space" })
        {
            Assert.Throws<ArgumentException>(() => SwarmStackNamePolicy.Validate(name));
        }
        Assert.Equal("my-production-stack", SwarmStackNamePolicy.Suggest("My Production Stack"));

        const string yaml = "services:\n  api:\n    image: example/api:1\n";
        var metadata = new SwarmStackDocumentMetadata(
            "prod",
            "C:\\deploy\\stack.yml",
            SwarmStackDeployState.Deployed,
            new DateTimeOffset(2026, 9, 21, 10, 30, 0, TimeSpan.Zero),
            string.Empty,
            prune: false,
            withRegistryAuth: true);
        string serialized = SwarmStackDocument.Serialize(yaml, metadata);
        SwarmStackDocumentData parsed = SwarmStackDocument.Parse(serialized);

        Assert.True(SwarmStackDocument.HasMetadata(serialized));
        Assert.Equal("prod", parsed.Metadata.StackName);
        Assert.False(parsed.Metadata.Prune);
        Assert.True(parsed.Metadata.WithRegistryAuth);
        Assert.Equal(yaml, parsed.Yaml);

        string legacyJson = JsonSerializer.Serialize(new
        {
            StackName = "legacy",
            SourcePath = string.Empty,
            DeployState = SwarmStackDeployState.Draft,
            LastDeployedAt = (DateTimeOffset?)null,
            LastError = string.Empty
        });
        string encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(legacyJson));
        SwarmStackDocumentData legacy = SwarmStackDocument.Parse(
            $"# dockerdiagram.swarm-stack: {encoded}\nservices:\n  web:\n    image: nginx\n");
        SwarmStackDocumentData corrupt = SwarmStackDocument.Parse(
            "# dockerdiagram.swarm-stack: not-base64\nservices:\n  web:\n    image: nginx\n");
        Assert.True(legacy.Metadata.Prune);
        Assert.False(legacy.Metadata.WithRegistryAuth);
        Assert.Equal(string.Empty, corrupt.Metadata.StackName);
        Assert.StartsWith("services:", corrupt.Yaml);

        IReadOnlyList<DockerContainer> selected = SwarmStackServiceSelector.Select(
            new[]
            {
                Service("one", "prod_api", "prod"),
                Service("two", "test_api", "test"),
                Service("three", "standalone", string.Empty)
            },
            "PROD");
        Assert.Equal("one", Assert.Single(selected).Id);
    }

    [Fact]
    public void StackCommandsKeepUntrustedValuesAsSeparateArguments()
    {
        var options = new SwarmStackDeploymentOptions
        {
            StackName = "prod-stack",
            Yaml = "services: {}",
            Prune = true,
            WithRegistryAuth = true,
            ResolveImage = "changed"
        };

        IReadOnlyList<string> deploy = SwarmStackCommandBuilder.BuildDeployArguments(
            options,
            "C:\\temp folder\\stack.yml");
        IReadOnlyList<string> compose = SwarmStackCommandBuilder.BuildComposeConfigArguments(
            "C:\\deploy folder\\stack.yml",
            "C:\\deploy folder\\.env");

        Assert.Equal("stack", deploy[0]);
        Assert.Equal("deploy", deploy[1]);
        Assert.Contains("--prune", deploy);
        Assert.Contains("--with-registry-auth", deploy);
        Assert.Contains("C:\\temp folder\\stack.yml", deploy);
        Assert.Equal("prod-stack", deploy[^1]);
        Assert.Equal("compose", compose[0]);
        Assert.Contains("--env-file", compose);
        Assert.Contains("C:\\deploy folder\\.env", compose);
        Assert.Contains("--no-normalize", compose);
        Assert.Contains("--no-path-resolution", compose);
    }

    [Fact]
    public async Task DeploymentServiceWritesTemporaryYamlAndUsesStackCommands()
    {
        var runner = new RecordingRunner();
        var service = new DockerCliSwarmStackService(runner);
        var options = new SwarmStackDeploymentOptions
        {
            StackName = "prod",
            Yaml = "services:\n  web:\n    image: nginx\n"
        };

        SwarmStackCommandResult result = await service.DeployAsync(options, new ConnectionProfile());

        Assert.True(result.Success);
        Assert.Equal(options.Yaml, runner.YamlSeenDuringRun);
        Assert.Equal("stack", runner.Arguments[0]);
        Assert.Equal("deploy", runner.Arguments[1]);
        Assert.Equal("prod", runner.Arguments[^1]);
        Assert.False(File.Exists(runner.ComposePath));

        await service.RemoveAsync("prod", new ConnectionProfile());
        Assert.Equal(ExpectedRemoveArguments, runner.Arguments);
    }

    [Fact]
    public async Task DeploymentServicePreservesSourcePathBaseForUnchangedAndEditedYaml()
    {
        await DeploymentServiceUsesOriginalSourceAndRelativePathBaseWhenUnchanged();
        await DeploymentServiceKeepsEditedYamlBesideSourceAndCleansTemporaryFile();
    }

    private static async Task DeploymentServiceUsesOriginalSourceAndRelativePathBaseWhenUnchanged()
    {
        string directory = CreateTestDirectory();
        string sourcePath = Path.Combine(directory, "stack.yml");
        const string yaml = "services:\n  web:\n    image: nginx\nconfigs:\n  app:\n    file: ./config/app.conf\n";
        await File.WriteAllTextAsync(sourcePath, yaml);

        try
        {
            var runner = new RecordingRunner();
            var service = new DockerCliSwarmStackService(runner);

            await service.DeployAsync(new SwarmStackDeploymentOptions
            {
                StackName = "prod",
                SourcePath = sourcePath,
                Yaml = yaml
            }, new ConnectionProfile());

            Assert.Equal(Path.GetFullPath(sourcePath), runner.ComposePath);
            Assert.Equal(Path.GetFullPath(directory), runner.WorkingDirectory);
            Assert.True(File.Exists(sourcePath));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static async Task DeploymentServiceKeepsEditedYamlBesideSourceAndCleansTemporaryFile()
    {
        string directory = CreateTestDirectory();
        string sourcePath = Path.Combine(directory, "stack.yml");
        const string sourceYaml = "services:\n  web:\n    image: nginx:1\n";
        const string editedYaml = "services:\n  web:\n    image: nginx:2\n";
        await File.WriteAllTextAsync(sourcePath, sourceYaml);

        try
        {
            var runner = new RecordingRunner();
            var service = new DockerCliSwarmStackService(runner);

            await service.DeployAsync(new SwarmStackDeploymentOptions
            {
                StackName = "prod",
                SourcePath = sourcePath,
                Yaml = editedYaml
            }, new ConnectionProfile());

            Assert.Equal(Path.GetFullPath(directory), Path.GetDirectoryName(runner.ComposePath));
            Assert.Equal(Path.GetFullPath(directory), runner.WorkingDirectory);
            Assert.NotEqual(Path.GetFullPath(sourcePath), runner.ComposePath);
            Assert.Equal(editedYaml, runner.YamlSeenDuringRun);
            Assert.False(File.Exists(runner.ComposePath));
            Assert.Equal(sourceYaml, await File.ReadAllTextAsync(sourcePath));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task DeploymentServiceResolvesDotEnvAndRemovesOnlyComposeProjectName()
    {
        string directory = CreateTestDirectory();
        string sourcePath = Path.Combine(directory, "stack.yml");
        string envPath = Path.Combine(directory, ".env");
        const string yaml = "services:\n  web:\n    image: nginx:${TAG}\n";
        await File.WriteAllTextAsync(sourcePath, yaml);
        await File.WriteAllTextAsync(envPath, "TAG=alpine\n");

        try
        {
            var runner = new InterpolationRunner();
            var service = new DockerCliSwarmStackService(runner);
            SwarmStackCommandResult result = await service.DeployAsync(new SwarmStackDeploymentOptions
            {
                StackName = "prod",
                SourcePath = sourcePath,
                Yaml = yaml
            }, new ConnectionProfile());

            Assert.True(result.Success);
            Assert.Equal(2, runner.Calls.Count);
            Assert.Equal("compose", runner.Calls[0][0]);
            Assert.Contains(envPath, runner.Calls[0]);
            Assert.Equal("stack", runner.Calls[1][0]);
            Assert.DoesNotContain("name:", runner.DeployedYaml, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("image: nginx:alpine", runner.DeployedYaml, StringComparison.Ordinal);
            Assert.False(File.Exists(runner.DeployedPath));
            Assert.Equal(yaml, await File.ReadAllTextAsync(sourcePath));

            Assert.True(DockerCliSwarmStackService.RequiresComposeInterpolation("image: nginx:${TAG}"));
            Assert.True(DockerCliSwarmStackService.RequiresComposeInterpolation("image: nginx:$TAG"));
            Assert.False(DockerCliSwarmStackService.RequiresComposeInterpolation("command: echo $$HOSTNAME"));
            string stripped = DockerCliSwarmStackService.RemoveComposeProjectName(
                "name: project\nservices:\n  api:\n    image: example/name:1\n");
            Assert.DoesNotContain("name: project", stripped, StringComparison.Ordinal);
            Assert.Contains("image: example/name:1", stripped, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task DeploymentServiceRejectsMissingRememberedSourceInsteadOfChangingPathBase()
    {
        var runner = new RecordingRunner();
        var service = new DockerCliSwarmStackService(runner);
        var options = new SwarmStackDeploymentOptions
        {
            StackName = "prod",
            SourcePath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "missing.yml"),
            Yaml = "services:\n  web:\n    image: nginx\n"
        };

        await Assert.ThrowsAsync<FileNotFoundException>(() =>
            service.DeployAsync(options, new ConnectionProfile()));
        Assert.Empty(runner.Arguments);
    }

    private static DockerContainer Service(string id, string name, string stack) => new()
    {
        Id = id,
        Name = name,
        IsSwarmService = true,
        ComposeProjectName = stack
    };

    private static string CreateTestDirectory()
    {
        string directory = Path.Combine(
            Path.GetTempPath(),
            "DockerDiagram.Stack.Tests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return directory;
    }

    private sealed class RecordingRunner : ISwarmStackCommandRunner
    {
        public string[] Arguments { get; private set; } = Array.Empty<string>();
        public string ComposePath { get; private set; } = string.Empty;
        public string YamlSeenDuringRun { get; private set; } = string.Empty;
        public string WorkingDirectory { get; private set; } = string.Empty;

        public async Task<SwarmStackCommandResult> RunAsync(
            IReadOnlyList<string> arguments,
            ConnectionProfile profile,
            string? workingDirectory,
            CancellationToken cancellationToken)
        {
            Arguments = arguments.ToArray();
            WorkingDirectory = Path.GetFullPath(workingDirectory ?? Environment.CurrentDirectory);
            int composeFlag = arguments.ToList().IndexOf("-c");
            if (composeFlag >= 0)
            {
                ComposePath = arguments[composeFlag + 1];
                YamlSeenDuringRun = await File.ReadAllTextAsync(ComposePath, cancellationToken);
            }
            return new SwarmStackCommandResult(true, 0, "ok", string.Empty);
        }
    }

    private sealed class InterpolationRunner : ISwarmStackCommandRunner
    {
        public List<IReadOnlyList<string>> Calls { get; } = [];
        public string DeployedPath { get; private set; } = string.Empty;
        public string DeployedYaml { get; private set; } = string.Empty;

        public async Task<SwarmStackCommandResult> RunAsync(
            IReadOnlyList<string> arguments,
            ConnectionProfile profile,
            string? workingDirectory,
            CancellationToken cancellationToken)
        {
            Calls.Add(arguments.ToArray());
            if (arguments[0] == "compose")
            {
                return new SwarmStackCommandResult(
                    true,
                    0,
                    "name: source-folder\nservices:\n  web:\n    image: nginx:alpine\n",
                    string.Empty);
            }

            int composeFlag = arguments.ToList().IndexOf("-c");
            DeployedPath = arguments[composeFlag + 1];
            DeployedYaml = await File.ReadAllTextAsync(DeployedPath, cancellationToken);
            return new SwarmStackCommandResult(true, 0, "ok", string.Empty);
        }
    }
}
