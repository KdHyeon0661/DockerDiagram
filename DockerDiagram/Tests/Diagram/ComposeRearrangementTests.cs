using System.Reflection;
using DockerDiagram.Contracts;
using DockerDiagram.Diagram;
using DockerDiagram.Infrastructure;
using DockerDiagram.Models;
using DockerDiagram.ViewModels;

namespace DockerDiagram.Tests;

public sealed class ComposeRearrangementTests
{
    [Fact]
    public async Task RearrangePreservesDependencyAndUsesItsDirectionForPlacement()
    {
        using IDockerService docker = DispatchProxy.Create<IDockerService, TrackingDockerServiceProxy>();
        IDialogService dialog = DispatchProxy.Create<IDialogService, LenientDialogServiceProxy>();
        using var factory = new DockerServiceFactory(_ => docker);
        using var main = new MainViewModel(docker, dialog, factory);
        SheetViewModel sheet = main.ActiveSheet!;
        using var app = new NodeViewModel(docker, docker, dialog)
        {
            Name = "app",
            Type = NodeType.Container,
            ComposeLayoutInstanceId = "stack",
            X = 600
        };
        using var db = new NodeViewModel(docker, docker, dialog)
        {
            Name = "db",
            Type = NodeType.Container,
            ComposeLayoutInstanceId = "stack",
            X = 100
        };
        sheet.Nodes.Add(app);
        sheet.Nodes.Add(db);
        var dependency = new ConnectorViewModel(app, db, PortDirection.Right, PortDirection.Left, dialog)
        {
            RelationType = RelationType.Dependency
        };
        sheet.Connectors.Add(dependency);
        sheet.SelectedNode = app;

        await main.RearrangeSelectedComposeAsync(new ComposeLayoutOptions());

        Assert.Same(dependency, Assert.Single(sheet.Connectors));
        Assert.Same(app, dependency.Source);
        Assert.Same(db, dependency.Target);
        Assert.True(app.X < db.X);
    }
}
