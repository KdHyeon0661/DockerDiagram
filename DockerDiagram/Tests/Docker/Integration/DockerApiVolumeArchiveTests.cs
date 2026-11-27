using Docker.DotNet;
using DockerDiagram.Infrastructure;
using DockerDiagram.Models;

namespace DockerDiagram.Tests;

public sealed class DockerApiVolumeArchiveTests
{
    [Fact]
    public async Task VolumeArchiveOperationsAlwaysRemoveTemporaryContainers()
    {
        const string progress = "{\"status\":\"done\"}\n";
        (string ContainerId, bool Restore, bool TransferFails, ScriptedDockerApiServer.Response TransferResponse)[] cases =
        [
            ("backup-container", false, false, ScriptedDockerApiServer.Archive("volume-archive"u8.ToArray())),
            ("backup-container", false, true, ScriptedDockerApiServer.Json("""{"message":"archive failed"}""", 500)),
            ("restore-container", true, false, ScriptedDockerApiServer.Empty(200))
        ];

        await Assert.AllAsync(cases, async testCase =>
        {
            await using var server = new ScriptedDockerApiServer(
                new ScriptedDockerApiServer.Response(200, progress, "application/json"),
                ScriptedDockerApiServer.Json($$"""{"Id":"{{testCase.ContainerId}}","Warnings":[]}""", 201),
                ScriptedDockerApiServer.Empty(204),
                testCase.TransferResponse,
                ScriptedDockerApiServer.Empty(204));
            using var service = server.CreateService(RuntimeKind.DockerEngine);
            string directory = CreateTempDirectory();
            string archivePath = Path.Combine(directory, "backup.tar");

            try
            {
                if (testCase.Restore)
                {
                    await File.WriteAllBytesAsync(archivePath, "volume-archive"u8.ToArray());
                    await service.RestoreVolumeAsync("data", archivePath);
                }
                else if (testCase.TransferFails)
                {
                    await Assert.ThrowsAsync<DockerApiException>(() => service.BackupVolumeAsync("data", archivePath));
                    Assert.False(File.Exists(archivePath));
                }
                else
                {
                    await service.BackupVolumeAsync("data", archivePath);
                    Assert.Equal("volume-archive", await File.ReadAllTextAsync(archivePath));
                }

                Assert.Equal(5, server.Requests.Count);
                Assert.StartsWith("/images/create", server.Requests[0].Target, StringComparison.Ordinal);
                Assert.StartsWith("/containers/create", server.Requests[1].Target, StringComparison.Ordinal);
                string containerPath = $"/containers/{testCase.ContainerId}";
                Assert.Equal(("POST", $"{containerPath}/start"), server.Requests[2].MethodAndTarget);
                Assert.StartsWith($"{containerPath}/archive", server.Requests[3].Target, StringComparison.Ordinal);
                if (testCase.Restore)
                {
                    Assert.Equal("PUT", server.Requests[3].Method);
                    Assert.Contains("path=%2F", server.Requests[3].Target, StringComparison.OrdinalIgnoreCase);
                }

                Assert.Equal("DELETE", server.Requests[4].Method);
                Assert.StartsWith(containerPath, server.Requests[4].Target, StringComparison.Ordinal);
                Assert.Contains("force=1", server.Requests[4].Target, StringComparison.OrdinalIgnoreCase);
            }
            finally
            {
                Directory.Delete(directory, recursive: true);
            }
        });
    }

    private static string CreateTempDirectory()
    {
        string directory = Path.Combine(Path.GetTempPath(), $"DockerDiagramTests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        return directory;
    }
}
