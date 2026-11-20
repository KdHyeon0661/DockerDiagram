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
    }

    private static GroupViewModel CreateGroup(
        INetworkService networkService,
        IDialogService dialogService,
        string name) =>
        new(0, 0, 300, 200, networkService, dialogService, name, GroupType.Network)
        {
            IsDockerConnected = true
        };

    private static NodeViewModel CreateNode(
        IDockerService dockerService,
        IDialogService dialogService,
        string id) =>
        new(dockerService, dockerService, dialogService)
        {
            Name = id,
            Type = NodeType.Container,
            ContainerId = id
        };
}

public class FailingNetworkMutationProxy : DispatchProxy
{
    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
        targetMethod?.Name switch
        {
            nameof(INetworkService.ConnectNetworkAsync) => Task.FromException(
                new InvalidOperationException("connect failed")),
            nameof(INetworkService.DisconnectNetworkAsync) => Task.FromException(
                new InvalidOperationException("disconnect failed")),
            _ => throw new NotSupportedException(
                $"Unexpected network service call: {targetMethod?.Name}")
        };
}
