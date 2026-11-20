using System.Diagnostics;
using System.IO;
using DockerDiagram.Common;
using DockerDiagram.Contracts;
using DockerDiagram.Models;

namespace DockerDiagram.Infrastructure
{
    public sealed class DockerBuildxCommandRunner : IBuildxCommandRunner
    {
        private const int RetainedLineCount = 500;
        private static readonly TimeSpan CancellationExitTimeout = TimeSpan.FromSeconds(10);
        private static readonly TimeSpan PumpDrainTimeout = TimeSpan.FromSeconds(2);
        private readonly ConnectionProfile _profile;

        public DockerBuildxCommandRunner(ConnectionProfile profile)
        {
            _profile = profile ?? throw new ArgumentNullException(nameof(profile));
        }

        public async Task<BuildxCommandResult> RunAsync(
            IReadOnlyList<string> arguments,
            IProgress<BuildxOutputLine>? progress = null,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(arguments);
            cancellationToken.ThrowIfCancellationRequested();

            ProcessStartInfo startInfo = CreateStartInfo(arguments, _profile);
            using var process = new Process { StartInfo = startInfo };
            try
            {
                if (!process.Start())
                    throw new InvalidOperationException("Docker CLI 프로세스를 시작할 수 없습니다.");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw new InvalidOperationException(
                    $"Docker CLI를 시작하지 못했습니다. Docker Desktop과 buildx 설치 상태를 확인하세요. {ex.GetBaseException().Message}",
                    ex);
            }

            var standardOutput = new BoundedLineBuffer(RetainedLineCount);
            var standardError = new BoundedLineBuffer(RetainedLineCount);
            Task outputPump = PumpLinesAsync(
                process.StandardOutput,
                BuildxOutputChannel.StandardOutput,
                standardOutput,
                progress);
            Task errorPump = PumpLinesAsync(
                process.StandardError,
                BuildxOutputChannel.StandardError,
                standardError,
                progress);

            try
            {
                await process.WaitForExitAsync(cancellationToken);
                await Task.WhenAll(outputPump, errorPump);
            }
            catch (OperationCanceledException)
            {
                TryKillProcessTree(process);
                bool exited = await WaitForExitAfterCancellationAsync(process);
                if (!exited) TryCloseRedirectedStreams(process);
                await DrainPumpsAfterCancellationAsync(outputPump, errorPump);
                throw;
            }

            return new BuildxCommandResult(
                process.ExitCode,
                standardOutput.ToString(),
                standardError.ToString());
        }

        internal static ProcessStartInfo CreateStartInfo(
            IReadOnlyList<string> arguments,
            ConnectionProfile profile)
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = "docker",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            foreach (string argument in arguments)
                startInfo.ArgumentList.Add(argument);
            DockerCliTargetEnvironment.Apply(startInfo, profile);
            return startInfo;
        }

        private static async Task PumpLinesAsync(
            StreamReader reader,
            BuildxOutputChannel channel,
            BoundedLineBuffer buffer,
            IProgress<BuildxOutputLine>? progress)
        {
            string? line;
            while ((line = await reader.ReadLineAsync()) != null)
            {
                buffer.Add(line);
                progress?.Report(new BuildxOutputLine(channel, line));
            }
        }

        private static void TryKillProcessTree(Process process)
        {
            try
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
            }
            catch (Exception ex)
            {
                AppLog.Warning("취소된 Buildx 프로세스 종료 실패", ex);
            }
        }

        private static async Task<bool> WaitForExitAfterCancellationAsync(Process process)
        {
            try
            {
                Task waitTask = process.WaitForExitAsync();
                if (await WaitForTaskAsync(waitTask, CancellationExitTimeout))
                {
                    await waitTask;
                    return true;
                }

                ObserveFault(waitTask);
                AppLog.Warning(
                    $"취소된 Buildx 프로세스가 {CancellationExitTimeout.TotalSeconds:0}초 안에 종료되지 않았습니다.");
                return false;
            }
            catch (Exception ex)
            {
                AppLog.Warning("취소된 Buildx 프로세스 종료 대기 실패", ex);
                return false;
            }
        }

        internal static async Task<bool> WaitForTaskAsync(Task task, TimeSpan timeout)
        {
            ArgumentNullException.ThrowIfNull(task);
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(timeout, TimeSpan.Zero);
            return ReferenceEquals(await Task.WhenAny(task, Task.Delay(timeout)), task);
        }

        private static async Task DrainPumpsAfterCancellationAsync(params Task[] pumps)
        {
            Task combined = Task.WhenAll(pumps);
            if (!await WaitForTaskAsync(combined, PumpDrainTimeout))
            {
                ObserveFault(combined);
                AppLog.Warning("취소된 Buildx 출력 스트림 정리가 제한 시간을 초과했습니다.");
                return;
            }

            try
            {
                await combined;
            }
            catch (Exception ex)
            {
                AppLog.Warning("취소된 Buildx 출력 스트림 정리 실패", ex);
            }
        }

        private static void TryCloseRedirectedStreams(Process process)
        {
            try { process.StandardOutput.Dispose(); }
            catch (Exception ex) { AppLog.Warning("Buildx 표준 출력 스트림 종료 실패", ex); }
            try { process.StandardError.Dispose(); }
            catch (Exception ex) { AppLog.Warning("Buildx 표준 오류 스트림 종료 실패", ex); }
        }

        private static void ObserveFault(Task task)
        {
            _ = task.ContinueWith(
                completed => _ = completed.Exception,
                default,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        private sealed class BoundedLineBuffer(int capacity)
        {
            private readonly Queue<string> _lines = new(capacity);
            private readonly object _sync = new();

            public void Add(string line)
            {
                lock (_sync)
                {
                    if (_lines.Count == capacity) _lines.Dequeue();
                    _lines.Enqueue(line);
                }
            }

            public override string ToString()
            {
                lock (_sync)
                {
                    return string.Join(Environment.NewLine, _lines);
                }
            }
        }
    }
}
