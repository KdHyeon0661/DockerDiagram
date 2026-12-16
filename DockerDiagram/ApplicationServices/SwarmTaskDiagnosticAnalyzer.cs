using DockerDiagram.Common;
using DockerDiagram.Models;

namespace DockerDiagram.ApplicationServices
{
    public static class SwarmTaskDiagnosticAnalyzer
    {
        public static IReadOnlyList<SwarmTaskDiagnostic> Analyze(IEnumerable<SwarmTaskDiagnostic> tasks)
        {
            SwarmTaskDiagnostic[] materialized = tasks.ToArray();
            foreach (IGrouping<string, SwarmTaskDiagnostic> group in materialized.GroupBy(AttemptGroupKey))
            {
                SwarmTaskDiagnostic[] attempts = group
                    .OrderBy(task => task.CreatedAt ?? DateTimeOffset.MinValue)
                    .ThenBy(task => task.TaskId, StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                for (int index = 0; index < attempts.Length; index++)
                {
                    attempts[index].AttemptNumber = index + 1;
                    attempts[index].IsHistorical = index < attempts.Length - 1;
                    attempts[index].Category = Classify(attempts[index]);
                    if (attempts[index].IsHistorical && attempts[index].Category is
                        SwarmTaskFailureCategory.Healthy or
                        SwarmTaskFailureCategory.Starting or
                        SwarmTaskFailureCategory.Completed or
                        SwarmTaskFailureCategory.Unknown)
                    {
                        attempts[index].Category = SwarmTaskFailureCategory.Historical;
                    }
                    attempts[index].StatusColor = ColorFor(attempts[index].Category, attempts[index].IsHistorical);
                }
            }

            return materialized
                .OrderBy(task => task.Slot)
                .ThenBy(task => task.IsHistorical ? 1 : 0)
                .ThenByDescending(task => task.CreatedAt ?? DateTimeOffset.MinValue)
                .ThenBy(task => task.TaskId, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }

        public static SwarmTaskFailureCategory Classify(SwarmTaskDiagnostic task)
        {
            string state = task.CurrentState.Trim().ToLowerInvariant();
            if (state == "orphaned") return SwarmTaskFailureCategory.Orphaned;

            string text = $"{task.Error} {task.Message}".ToLowerInvariant();
            if (ContainsImagePullFailure(text)) return SwarmTaskFailureCategory.ImagePullFailure;
            if (ContainsPortConflict(text)) return SwarmTaskFailureCategory.PortConflict;
            if (ContainsSchedulingFailure(text)) return SwarmTaskFailureCategory.SchedulingFailure;

            return state switch
            {
                "rejected" => SwarmTaskFailureCategory.Rejected,
                "failed" or "shutdown" when task.ExitCode != 0 => SwarmTaskFailureCategory.ProcessExit,
                "failed" => SwarmTaskFailureCategory.Failed,
                "shutdown" when !string.IsNullOrWhiteSpace(task.Error) => SwarmTaskFailureCategory.Failed,
                "shutdown" => SwarmTaskFailureCategory.Historical,
                "running" => SwarmTaskFailureCategory.Healthy,
                "complete" => SwarmTaskFailureCategory.Completed,
                "remove" => SwarmTaskFailureCategory.Removed,
                "new" or "pending" when string.IsNullOrWhiteSpace(task.NodeId) => SwarmTaskFailureCategory.SchedulingPending,
                "new" or "pending" or "assigned" or "accepted" or "preparing" or "ready" or "starting" =>
                    SwarmTaskFailureCategory.Starting,
                _ => SwarmTaskFailureCategory.Unknown
            };
        }

        private static string AttemptGroupKey(SwarmTaskDiagnostic task) =>
            task.Slot > 0
                ? $"slot:{task.Slot}"
                : !string.IsNullOrWhiteSpace(task.NodeId)
                    ? $"global:{task.NodeId}"
                    : $"unassigned:{task.TaskId}";

        private static bool ContainsImagePullFailure(string text) =>
            text.Contains("pull access denied", StringComparison.Ordinal) ||
            text.Contains("no such image", StringComparison.Ordinal) ||
            text.Contains("manifest unknown", StringComparison.Ordinal) ||
            text.Contains("failed to resolve reference", StringComparison.Ordinal) ||
            text.Contains("image pull", StringComparison.Ordinal);

        private static bool ContainsPortConflict(string text) =>
            text.Contains("port is already in use", StringComparison.Ordinal) ||
            text.Contains("address already in use", StringComparison.Ordinal) ||
            text.Contains("port is already allocated", StringComparison.Ordinal) ||
            text.Contains("endpoint with name", StringComparison.Ordinal);

        private static bool ContainsSchedulingFailure(string text) =>
            text.Contains("no suitable node", StringComparison.Ordinal) ||
            text.Contains("scheduling constraints", StringComparison.Ordinal) ||
            text.Contains("insufficient resources", StringComparison.Ordinal) ||
            text.Contains("unsupported platform", StringComparison.Ordinal);

        private static string ColorFor(SwarmTaskFailureCategory category, bool historical) =>
            historical ? StatusColors.Historical : category switch
            {
                SwarmTaskFailureCategory.Healthy or SwarmTaskFailureCategory.Completed => StatusColors.Running,
                SwarmTaskFailureCategory.Starting or SwarmTaskFailureCategory.SchedulingPending => StatusColors.Warning,
                SwarmTaskFailureCategory.Unknown or SwarmTaskFailureCategory.Historical or SwarmTaskFailureCategory.Removed => StatusColors.Historical,
                _ => StatusColors.Failed
            };
    }
}
