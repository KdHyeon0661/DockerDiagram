using DockerDiagram.ApplicationServices;
using DockerDiagram.Models;

namespace DockerDiagram.Tests;

public sealed class SwarmTaskDiagnosticAnalyzerTests
{
    [Fact]
    public void ClassifyRecognizesOperationalProcessAndSchedulingStates()
    {
        var cases = new[]
        {
            ("rejected", "no suitable node (scheduling constraints not satisfied)", SwarmTaskFailureCategory.SchedulingFailure),
            ("rejected", "pull access denied for private/image", SwarmTaskFailureCategory.ImagePullFailure),
            ("rejected", "port is already allocated", SwarmTaskFailureCategory.PortConflict),
            ("orphaned", "", SwarmTaskFailureCategory.Orphaned),
            ("running", "", SwarmTaskFailureCategory.Healthy),
            ("preparing", "", SwarmTaskFailureCategory.Starting)
        };
        foreach ((string state, string error, SwarmTaskFailureCategory expected) in cases)
        {
            Assert.Equal(expected, SwarmTaskDiagnosticAnalyzer.Classify(
                Task("task", slot: 1, state: state, error: error)));
        }

        var exited = new SwarmTaskDiagnostic
        {
            TaskId = "failed",
            Slot = 1,
            NodeId = "node-a",
            NodeName = "node-a",
            DesiredState = "running",
            CurrentState = "failed",
            ExitCode = 137
        };
        Assert.Equal(SwarmTaskFailureCategory.ProcessExit, SwarmTaskDiagnosticAnalyzer.Classify(exited));
        Assert.Equal(
            SwarmTaskFailureCategory.SchedulingPending,
            SwarmTaskDiagnosticAnalyzer.Classify(Task("pending", 1, "pending", nodeId: string.Empty)));
    }

    [Fact]
    public void DiagnosticsSeparateCurrentAttemptsFromHistoryAndSummarizeCurrentFailures()
    {
        {
            SwarmTaskDiagnostic oldTask = Task("old", 1, "shutdown", createdMinutes: 0);
            SwarmTaskDiagnostic currentTask = Task("current", 1, "running", createdMinutes: 1);
            IReadOnlyList<SwarmTaskDiagnostic> replicaResult =
                SwarmTaskDiagnosticAnalyzer.Analyze(new[] { currentTask, oldTask });

            Assert.True(oldTask.IsHistorical);
            Assert.Equal(1, oldTask.AttemptNumber);
            Assert.False(currentTask.IsHistorical);
            Assert.Equal(2, currentTask.AttemptNumber);
            Assert.Equal("current", replicaResult[0].TaskId);

            SwarmTaskDiagnostic first = Task("first", 0, "running", nodeId: "node-a");
            SwarmTaskDiagnostic second = Task("second", 0, "running", nodeId: "node-b");
            SwarmTaskDiagnosticAnalyzer.Analyze(new[] { first, second });

            Assert.False(first.IsHistorical);
            Assert.False(second.IsHistorical);
            Assert.Equal(1, first.AttemptNumber);
            Assert.Equal(1, second.AttemptNumber);
        }

        {
            SwarmTaskDiagnostic oldFailed = Task("old", 1, "failed", createdMinutes: 0);
            SwarmTaskDiagnostic running = Task("new", 1, "running", createdMinutes: 1);
            IReadOnlyList<SwarmTaskDiagnostic> analyzed =
                SwarmTaskDiagnosticAnalyzer.Analyze(new[] { oldFailed, running });
            var report = new SwarmTaskDiagnosticReport { Tasks = analyzed };

            Assert.Equal(1, report.CurrentCount);
            Assert.Equal(1, report.RunningCount);
            Assert.Equal(0, report.FailureCount);
            Assert.Equal(1, report.HistoricalCount);
        }
    }

    private static SwarmTaskDiagnostic Task(
        string id,
        ulong slot,
        string state,
        string error = "",
        int createdMinutes = 0,
        string nodeId = "node-a") =>
        new()
        {
            TaskId = id,
            Slot = slot,
            NodeId = nodeId,
            NodeName = string.IsNullOrWhiteSpace(nodeId) ? "Unassigned" : nodeId,
            DesiredState = "running",
            CurrentState = state,
            Error = error,
            CreatedAt = DateTimeOffset.Parse(
                    "2026-01-01T00:00:00Z",
                    System.Globalization.CultureInfo.InvariantCulture)
                .AddMinutes(createdMinutes)
        };
}
