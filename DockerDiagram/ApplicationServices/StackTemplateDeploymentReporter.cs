using DockerDiagram.Models;

namespace DockerDiagram.ApplicationServices
{
    internal sealed class StackTemplateDeploymentReporter
    {
        private readonly IProgress<StackTemplateDeploymentProgress>? _progress;
        private readonly IProgress<StackTemplateDeploymentLogEntry>? _log;
        private long _logSequence;

        public StackTemplateDeploymentReporter(
            IProgress<StackTemplateDeploymentProgress>? progress,
            IProgress<StackTemplateDeploymentLogEntry>? log)
        {
            _progress = progress;
            _log = log;
        }

        public void Report(
            StackTemplateDeploymentStage stage,
            string message,
            int completedUnits,
            int totalUnits,
            StackTemplateDeploymentResourceKind resourceKind = StackTemplateDeploymentResourceKind.None,
            string resourceName = "",
            string detail = "",
            double? currentItemPercent = null,
            bool isCancellationRequested = false,
            StackTemplateDeploymentLogLevel logLevel = StackTemplateDeploymentLogLevel.Information,
            bool writeLog = true)
        {
            DateTimeOffset timestamp = DateTimeOffset.UtcNow;
            _progress?.Report(new StackTemplateDeploymentProgress(
                stage,
                message,
                completedUnits,
                totalUnits,
                resourceKind,
                resourceName,
                detail,
                currentItemPercent,
                isCancellationRequested,
                timestamp));

            if (!writeLog) return;

            _log?.Report(new StackTemplateDeploymentLogEntry(
                Interlocked.Increment(ref _logSequence),
                timestamp,
                logLevel,
                stage,
                message,
                resourceKind,
                resourceName,
                detail));
        }
    }
}
