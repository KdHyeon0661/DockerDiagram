using System.Collections.ObjectModel;
using DockerDiagram.Models;
using DockerDiagram.ViewModels;

namespace DockerDiagram.Tests;

public sealed class ResourceSynchronizationTests
{
    [Fact]
    public void ClusterNodeSnapshotRaisesDisplayPropertyNotifications()
    {
        var swarmNode = new DockerSwarmNode { Id = "swarm", Role = "worker" };
        var swarmChanges = new HashSet<string?>();
        swarmNode.PropertyChanged += (_, args) => swarmChanges.Add(args.PropertyName);

        DockerResourceCollectionSynchronizer.ApplySnapshot(
            swarmNode,
            new DockerSwarmNode
            {
                Id = "swarm",
                Hostname = "manager-1",
                Role = "manager",
                ManagerStatus = "leader",
                Status = "ready"
            });

        Assert.Contains(nameof(DockerSwarmNode.Hostname), swarmChanges);
        Assert.Contains(nameof(DockerSwarmNode.Role), swarmChanges);
        Assert.Contains(nameof(DockerSwarmNode.RoleLabel), swarmChanges);
        Assert.Contains(nameof(DockerSwarmNode.Status), swarmChanges);

        var kubernetesNode = new DockerKubernetesNode { Id = "kube", Role = "worker" };
        var kubernetesChanges = new HashSet<string?>();
        kubernetesNode.PropertyChanged += (_, args) => kubernetesChanges.Add(args.PropertyName);

        DockerResourceCollectionSynchronizer.ApplySnapshot(
            kubernetesNode,
            new DockerKubernetesNode
            {
                Id = "kube",
                Role = "control-plane",
                Status = "Ready",
                Version = "v1.34",
                InternalIp = "10.0.0.2"
            });

        Assert.Contains(nameof(DockerKubernetesNode.Role), kubernetesChanges);
        Assert.Contains(nameof(DockerKubernetesNode.RoleLabel), kubernetesChanges);
        Assert.Contains(nameof(DockerKubernetesNode.Status), kubernetesChanges);
        Assert.Contains(nameof(DockerKubernetesNode.Version), kubernetesChanges);
        Assert.Contains(nameof(DockerKubernetesNode.InternalIp), kubernetesChanges);
    }

    [Fact]
    public void ContainerSnapshotUpdatesExistingObjectWithoutReplacingIt()
    {
        var existing = new DockerContainer
        {
            Id = "container-1",
            Name = "old-name",
            Image = "nginx:old",
            State = "exited",
            StateColor = "#FF0000",
            Ports = "80/tcp"
        };
        var latest = new DockerContainer
        {
            Id = "container-1",
            Name = "new-name",
            Image = "nginx:new",
            State = "running",
            StateColor = "#00FF00",
            Ports = "18080->80/tcp",
            ComposeProjectName = "web",
            ComposeResourceName = "frontend",
            ProjectSource = "Compose",
            Labels = new Dictionary<string, string> { ["tier"] = "frontend" },
            KubernetesKind = "Deployment",
            KubernetesReadyReplicas = 2
        };
        var collection = new ObservableCollection<DockerContainer> { existing };

        DockerResourceCollectionSynchronizer.Sync(collection, new[] { latest }, item => item.Id);

        Assert.Same(existing, collection[0]);
        Assert.Equal("new-name", existing.Name);
        Assert.Equal("nginx:new", existing.Image);
        Assert.Equal("running", existing.State);
        Assert.Equal("#00FF00", existing.StateColor);
        Assert.Equal("18080->80/tcp", existing.Ports);
        Assert.Equal("web", existing.ComposeProjectName);
        Assert.Equal("frontend", existing.ComposeResourceName);
        Assert.Equal("Compose", existing.ProjectSource);
        Assert.Equal("frontend", existing.Labels["tier"]);
        Assert.Equal("Deployment", existing.KubernetesKind);
        Assert.Equal(2, existing.KubernetesReadyReplicas);
    }

    [Fact]
    public void SynchronizationRemovesMissingItemsAndAddsNewItems()
    {
        var removed = new DockerVolume { Id = "old", Name = "old" };
        var kept = new DockerVolume { Id = "keep", Name = "keep" };
        var latestKept = new DockerVolume { Id = "keep", Name = "keep", ProjectSource = "Compose" };
        var added = new DockerVolume { Id = "new", Name = "new" };
        var collection = new ObservableCollection<DockerVolume> { removed, kept };

        DockerResourceCollectionSynchronizer.Sync(collection, new[] { latestKept, added }, item => item.Id);

        Assert.DoesNotContain(removed, collection);
        Assert.Same(kept, collection[0]);
        Assert.Same(added, collection[1]);
        Assert.Equal("Compose", kept.ProjectSource);
    }

}
