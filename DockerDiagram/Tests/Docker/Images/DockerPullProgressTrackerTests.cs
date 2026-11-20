using Docker.DotNet.Models;
using DockerDiagram.Infrastructure;

namespace DockerDiagram.Tests;

public sealed class DockerPullProgressTrackerTests
{
    [Fact]
    public void UpdateTracksIndeterminateAggregateLayerAndErrorStates()
    {
        var tracker = new DockerPullProgressTracker();

        DockerPullProgressSnapshot indeterminate = tracker.Update(new JSONMessage
        {
            Status = "Pulling manifest"
        });
        Assert.Equal("이미지 다운로드 중", indeterminate.Message);
        Assert.Contains("Pulling manifest", indeterminate.DetailMessage, StringComparison.Ordinal);
        Assert.Null(indeterminate.Percent);

        tracker.Update(Message("layer-one", 50, 200));
        DockerPullProgressSnapshot aggregate = tracker.Update(Message("layer-two", 150, 100));
        Assert.Equal(50, aggregate.Percent);
        Assert.Equal(25, aggregate.LargestLayerPercent);
        Assert.Equal(25, aggregate.DisplayPercent);
        Assert.Equal(150, aggregate.CurrentBytes);
        Assert.Equal(300, aggregate.TotalBytes);
        Assert.Equal(2, aggregate.ObservedLayerCount);

        DockerPullProgressSnapshot failed = tracker.Update(new JSONMessage
        {
            Status = "Downloading",
            ErrorMessage = "pull access denied"
        });
        Assert.Equal("이미지 다운로드 오류", failed.Message);
        Assert.Contains("pull access denied", failed.DetailMessage, StringComparison.Ordinal);
        Assert.DoesNotContain("Downloading", failed.DetailMessage, StringComparison.Ordinal);
    }

    private static JSONMessage Message(string id, long current, long total) => new()
    {
        ID = id,
        Status = "Downloading",
        Progress = new JSONProgress
        {
            Current = current,
            Total = total
        }
    };
}
