using System.Diagnostics;
using System.IO;
using System.Text.Json;
using DockerDiagram.Common;
using DockerDiagram.Contracts;
using DockerDiagram.Models;

namespace DockerDiagram.Infrastructure
{
    public class DockerComposeCliService : IComposeService
    {
        private static readonly TimeSpan CommandTimeout = ContainerCreationTiming.ComposeCommandTimeout;

        public async Task<string> ResolveProjectNameAsync(
            string composeFilePath,
            ConnectionProfile profile,
            CancellationToken cancellationToken = default)
        {
            ComposeCommandResult result = await RunCommandAsync(CreateStartInfo(composeFilePath, profile,
                command: ["config", "--format", "json"]), "config", cancellationToken);
            if (!result.Success)
                throw new InvalidOperationException($"Compose 구성에서 프로젝트 이름을 확인하지 못했습니다 (종료 코드 {result.ExitCode}).");

            using JsonDocument configuration = JsonDocument.Parse(result.StandardOutput);
            string? name = configuration.RootElement.TryGetProperty("name", out JsonElement projectName) &&
                projectName.ValueKind == JsonValueKind.String ? projectName.GetString() : null;
            if (string.IsNullOrWhiteSpace(name))
                throw new InvalidDataException("Compose 구성에 유효한 프로젝트 이름이 없습니다.");
            return name;
        }

        public Task<ComposeCommandResult> UpAsync(
            string composeFilePath,
            string projectName,
            ConnectionProfile profile,
            bool updateExisting,
            CancellationToken cancellationToken = default) =>
            RunCommandAsync(CreateStartInfo(composeFilePath, profile, projectName,
                new Dictionary<string, string> { ["COMPOSE_REMOVE_ORPHANS"] = "false" },
                updateExisting ? ["up", "-d"] : ["up", "-d", "--no-recreate"]), "up", cancellationToken);

        public Task<ComposeCommandResult> UpTemplateAsync(
            string composeFilePath,
            string projectName,
            ConnectionProfile profile,
            IReadOnlyDictionary<string, string> environment,
            CancellationToken cancellationToken = default) =>
            RunCommandAsync(CreateStartInfo(composeFilePath, profile, projectName, environment), "up", cancellationToken);

        public Task<ComposeCommandResult> ListContainerIdsAsync(
            string composeFilePath,
            string projectName,
            ConnectionProfile profile,
            CancellationToken cancellationToken = default) =>
            RunCommandAsync(CreateStartInfo(composeFilePath, profile, projectName,
                command: ["ps", "--all", "--quiet", "--no-trunc", "--orphans=false"]), "ps", cancellationToken);

        public Task<ComposeCommandResult> DownTemplateAsync(
            string composeFilePath,
            string projectName,
            ConnectionProfile profile,
            IReadOnlyDictionary<string, string> environment,
            CancellationToken cancellationToken = default) =>
            RunCommandAsync(CreateStartInfo(composeFilePath, profile, projectName, environment,
                ["down"]), "down", cancellationToken);

        private static async Task<ComposeCommandResult> RunCommandAsync(
            ProcessStartInfo startInfo,
            string command,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var process = new Process { StartInfo = startInfo };
            using var timeout = new CancellationTokenSource(CommandTimeout);
            using var operation = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken,
                timeout.Token);

            if (!process.Start())
                throw new InvalidOperationException("docker compose 프로세스를 시작할 수 없습니다.");

            Task<string> standardOutput = process.StandardOutput.ReadToEndAsync(operation.Token);
            Task<string> standardError = process.StandardError.ReadToEndAsync(operation.Token);

            try
            {
                await process.WaitForExitAsync(operation.Token);
                await Task.WhenAll(standardOutput, standardError);
            }
            catch (OperationCanceledException)
            {
                try
                {
                    if (!process.HasExited)
                    {
                        process.Kill(entireProcessTree: true);
                        await process.WaitForExitAsync(CancellationToken.None);
                    }
                }
                catch (Exception killException)
                {
                    AppLog.Warning("취소된 docker compose 프로세스 종료 실패", killException);
                }

                if (cancellationToken.IsCancellationRequested)
                    throw;

                throw new TimeoutException(
                    $"docker compose {command} 명령이 {CommandTimeout.TotalMinutes:0}분 안에 완료되지 않아 중단했습니다.");
            }

            return new ComposeCommandResult
            {
                Success = process.ExitCode == 0,
                ExitCode = process.ExitCode,
                StandardOutput = await standardOutput,
                StandardError = await standardError
            };
        }

        internal static ProcessStartInfo CreateStartInfo(
            string composeFilePath,
            ConnectionProfile profile,
            string? templateProject = null,
            IReadOnlyDictionary<string, string>? templateEnvironment = null,
            IReadOnlyList<string>? command = null)
        {
            if (string.IsNullOrWhiteSpace(composeFilePath) || !File.Exists(composeFilePath))
                throw new FileNotFoundException("Compose 파일을 찾을 수 없습니다.", composeFilePath);

            var startInfo = new ProcessStartInfo
            {
                FileName = "docker",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = Path.GetDirectoryName(composeFilePath)
            };
            startInfo.ArgumentList.Add("compose");
            if (templateProject != null)
            {
                startInfo.ArgumentList.Add("--project-name");
                startInfo.ArgumentList.Add(templateProject);
            }
            startInfo.ArgumentList.Add("-f");
            startInfo.ArgumentList.Add(composeFilePath);
            command ??= templateProject == null ? ["up", "-d"] : ["up", "-d", "--no-recreate"];
            foreach (string argument in command)
                startInfo.ArgumentList.Add(argument);
            DockerCliTargetEnvironment.Apply(startInfo, profile);
            if (templateEnvironment != null)
            {
                foreach ((string key, string value) in templateEnvironment)
                    startInfo.Environment[key] = value;
            }
            return startInfo;
        }
    }
}
