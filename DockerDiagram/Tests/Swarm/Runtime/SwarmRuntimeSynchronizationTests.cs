using Docker.DotNet.Models;
using DockerDiagram.ApplicationServices;
using DockerDiagram.Models;

namespace DockerDiagram.Tests;

public sealed class SwarmRuntimeSynchronizationTests
{
    private static readonly string[] ExpectedPartialSyncFailures = ["Services", "Nodes"];

    [Fact]
    public async Task RequestPumpCoalescesActiveRequestsAndStopsAfterDispose()
    {
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int runs = 0;
        var pump = new CoalescingAsyncRequestPump(async () =>
        {
            int current = Interlocked.Increment(ref runs);
            if (current == 1)
            {
                firstStarted.SetResult();
                await releaseFirst.Task;
            }
        });

        Task first = pump.RequestAsync();
        await firstStarted.Task;
        Task[] queued = Enumerable.Range(0, 20).Select(_ => pump.RequestAsync()).ToArray();
        releaseFirst.SetResult();
        await Task.WhenAll(queued.Append(first));

        Assert.Equal(2, runs);
        pump.Dispose();
        await pump.RequestAsync();
        Assert.Equal(2, runs);
    }

    [Fact]
    public void DockerEventFilterIncludesSwarmResourcesAndIgnoresExecNoise()
    {
        foreach (string type in new[] { "service", "task", "node", "secret", "config", "swarm" })
        {
            Assert.True(DockerSyncCoordinator.IsDiagramRelevantDockerEvent(new Message
            {
                Type = type,
                Action = "update"
            }));
        }

        Assert.False(DockerSyncCoordinator.IsDiagramRelevantDockerEvent(new Message
        {
            Type = "container",
            Action = "exec_start"
        }));
    }

    [Fact]
    public void IdentityAndPartialSyncStateHandleRecreationAmbiguityAndDeduplication()
    {
        SwarmIdentityMatch<Identity> currentId = SwarmRuntimeIdentityMatcher.Match(
            new[] { new Identity("new", "api"), new Identity("old", "renamed") },
            "old",
            "api",
            item => item.Id,
            item => item.Name);
        SwarmIdentityMatch<Identity> rebound = SwarmRuntimeIdentityMatcher.Match(
            new[] { new Identity("new-id", "api") },
            "deleted-id",
            "API",
            item => item.Id,
            item => item.Name);
        SwarmIdentityMatch<Identity> ambiguous = SwarmRuntimeIdentityMatcher.Match(
            new[] { new Identity("one", "api"), new Identity("two", "API") },
            "missing",
            "api",
            item => item.Id,
            item => item.Name);

        Assert.Equal("old", currentId.Resource?.Id);
        Assert.False(currentId.ReboundByName);
        Assert.Equal("new-id", rebound.Resource?.Id);
        Assert.True(rebound.ReboundByName);
        Assert.Null(ambiguous.Resource);
        Assert.False(ambiguous.ReboundByName);
        Assert.Equal(
            ExpectedPartialSyncFailures,
            SwarmPartialSyncState.Parse("Partial sync: Services, Nodes, services"));
        Assert.Empty(SwarmPartialSyncState.Parse("Last updated: 12:34:56"));
    }

    private sealed record Identity(string Id, string Name);
}
