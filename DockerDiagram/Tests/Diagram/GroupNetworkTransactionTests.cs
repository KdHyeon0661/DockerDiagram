using System.Reflection;
using DockerDiagram.Contracts;
using DockerDiagram.Models;
using DockerDiagram.ViewModels;

namespace DockerDiagram.Tests;

public sealed class GroupNetworkTransactionTests
{
    [Fact]
    public void GroupLayeringUsesAreaThenPlacesTheRightmostEqualGroupOnTop()
    {
        INetworkService networkService =
            DispatchProxy.Create<INetworkService, FailingNetworkMutationProxy>();
        using IDockerService dockerService =
            DispatchProxy.Create<IDockerService, TrackingDockerServiceProxy>();
        IDialogService dialogService =
            DispatchProxy.Create<IDialogService, LenientDialogServiceProxy>();
        using var sheet = new SheetViewModel(
            "Layering",
            new ConnectionProfile
            {
                Type = EndpointType.DockerContext,
                DockerEndpoint = "npipe://test"
            },
            dockerService,
            dialogService);

        GroupViewModel large = CreateGroup(networkService, dialogService, "large");
        large.X = 900;
        large.Width = 600;
        large.Height = 400;
        GroupViewModel left = CreateGroup(networkService, dialogService, "left");
        left.X = 100;
        GroupViewModel right = CreateGroup(networkService, dialogService, "right");
        right.X = 500;

        sheet.AddGroup(large);
        sheet.AddGroup(left);
        sheet.AddGroup(right);
        sheet.UpdateGroupLayering();

        Assert.True(large.ZIndex < left.ZIndex);
        Assert.True(left.ZIndex < right.ZIndex);

        left.X = 700;

        Assert.True(right.ZIndex < left.ZIndex);
    }

    [Fact]
    public async Task FailedNetworkMutationsPreserveVisualMembershipTransactionally()
    {
        INetworkService networkService =
            DispatchProxy.Create<INetworkService, FailingNetworkMutationProxy>();
        using IDockerService dockerService =
            DispatchProxy.Create<IDockerService, TrackingDockerServiceProxy>();
        IDialogService dialogService =
            DispatchProxy.Create<IDialogService, LenientDialogServiceProxy>();
        using var sheet = new SheetViewModel(
            "Context",
            new ConnectionProfile
            {
                Type = EndpointType.DockerContext,
                DockerEndpoint = "npipe://test"
            },
            dockerService,
            dialogService);

        var addGroup = CreateGroup(networkService, dialogService, "add-net");
        var addNode = CreateNode(dockerService, dialogService, "add-container");
        sheet.AddGroup(addGroup);
        sheet.Nodes.Add(addNode);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            addGroup.AddNodeAsync(addNode));
        Assert.DoesNotContain(addNode, addGroup.ContainedNodes);

        var removeGroup = CreateGroup(networkService, dialogService, "remove-net");
        var removeNode = CreateNode(dockerService, dialogService, "remove-container");
        sheet.AddGroup(removeGroup);
        sheet.Nodes.Add(removeNode);
        await removeGroup.AddNodeAsync(removeNode, isRestoring: true);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            removeGroup.RemoveNodeAsync(removeNode));
        Assert.Contains(removeNode, removeGroup.ContainedNodes);
        var proxy = (FailingNetworkMutationProxy)(object)networkService;
        Assert.Equal(new[] { "id-add-net", "id-remove-net" }, proxy.NetworkIds);
    }

    private static GroupViewModel CreateGroup(
        INetworkService networkService,
        IDialogService dialogService,
        string name) =>
        new(0, 0, 300, 200, networkService, dialogService, name, GroupType.Network)
        {
            RuntimeResourceId = $"id-{name}",
            IsDockerConnected = true,
            ResourceOwnership = DiagramResourceOwnership.ExternalReference
        };

    private static NodeViewModel CreateNode(
        IDockerService dockerService,
        IDialogService dialogService,
        string id) =>
        new(dockerService, dockerService, dialogService)
        {
            Name = id,
            Type = NodeType.Container,
            ContainerId = id,
            ResourceOwnership = DiagramResourceOwnership.ExternalReference
        };
}

public class FailingNetworkMutationProxy : DispatchProxy
{
    public List<string> NetworkIds { get; } = [];

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        switch (targetMethod?.Name)
        {
            case nameof(INetworkService.ConnectNetworkAsync):
            case nameof(INetworkService.DisconnectNetworkAsync):
                NetworkIds.Add((string)args![0]!);
                return Task.FromException(new InvalidOperationException("network mutation failed"));
            default:
                throw new NotSupportedException($"Unexpected network service call: {targetMethod?.Name}");
        }
    }
}
