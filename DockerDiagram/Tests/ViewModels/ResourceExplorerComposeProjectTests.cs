using System.Reflection;
using DockerDiagram.ApplicationServices;
using DockerDiagram.Models;
using DockerDiagram.ViewModels;

namespace DockerDiagram.Tests;

public sealed class ResourceExplorerComposeProjectTests
{
    [Fact]
    public void ComposeProjectPaletteHidesPlacedProjectAndRestoresItAfterRemoval()
    {
        using var context = new SynchronizationTestContext();
        SheetViewModel sheet = Assert.IsType<SheetViewModel>(context.Main.ActiveSheet);
        var project = new DockerComposeProject
        {
            Name = "webstack",
            Source = "Template",
            Containers =
            [
                new DockerContainer
                {
                    Id = "frontend-id",
                    Name = "frontend",
                    ComposeProjectName = "webstack",
                    ProjectSource = "Template"
                }
            ]
        };
        SetRawComposeProjects(context.Main.Explorer, project);

        context.Main.Explorer.UpdateAvailableItems();
        Assert.Same(project, Assert.Single(context.Main.Explorer.ComposeProjects));

        NodeViewModel placedNode = DiagramNodeFactory.CreateContainer(
            context.DockerService,
            context.DockerService,
            context.DialogService);
        placedNode.Name = "frontend";
        placedNode.ComposeProjectIdentity = project.IdentityKey;
        placedNode.ComposeProjectName = project.Name;
        sheet.Nodes.Add(placedNode);

        Assert.Empty(context.Main.Explorer.ComposeProjects);

        sheet.Nodes.Remove(placedNode);

        Assert.Same(project, Assert.Single(context.Main.Explorer.ComposeProjects));

        NodeViewModel legacyTemplateNode = DiagramNodeFactory.CreateContainer(
            context.DockerService,
            context.DockerService,
            context.DialogService);
        legacyTemplateNode.Name = "legacy-frontend";
        legacyTemplateNode.ComposeProjectName = project.Name;
        sheet.Nodes.Add(legacyTemplateNode);

        Assert.Empty(context.Main.Explorer.ComposeProjects);
    }

    private static void SetRawComposeProjects(
        ResourceExplorerViewModel explorer,
        params DockerComposeProject[] projects)
    {
        FieldInfo field = typeof(ResourceExplorerViewModel).GetField(
            "_rawComposeProjects",
            BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("Compose project cache field was not found.");
        field.SetValue(explorer, projects.ToList());
    }

    [Fact]
    public void InspectorShowsProjectOfTheSelectedResource()
    {
        using var context = new SynchronizationTestContext();
        SheetViewModel sheet = Assert.IsType<SheetViewModel>(context.Main.ActiveSheet);
        string firstIdentity = DockerComposeProject.CreateIdentityKey("Compose", "webstack", @"C:\one", @"C:\one\compose.yaml");
        string secondIdentity = DockerComposeProject.CreateIdentityKey("Compose", "webstack-2", @"C:\two", @"C:\two\compose.yaml");
        InspectorViewModel inspector = context.Main.Inspector;

        var group = new GroupViewModel(100, 160, 320, 240, context.DockerService, context.DialogService, "frontend", GroupType.Network)
        {
            ComposeProjectIdentity = firstIdentity
        };
        sheet.AddGroup(group);
        inspector.SelectedElement = group;
        Assert.True(inspector.HasSelectedComposeProject);
        Assert.Equal("Compose 프로젝트 · webstack", inspector.SelectedComposeProjectCaption);

        var node = DiagramNodeFactory.CreateContainer(context.DockerService, context.DockerService, context.DialogService);
        sheet.Nodes.Add(node);
        inspector.SelectedElement = node;
        Assert.False(inspector.HasSelectedComposeProject);

        node.ComposeProjectIdentity = secondIdentity;
        Assert.True(inspector.HasSelectedComposeProject);
        Assert.Equal("Compose 프로젝트 · webstack-2", inspector.SelectedComposeProjectCaption);

        sheet.Title = "Compose (another.yaml)";
        sheet.ComposeRawYaml = "services: {}";
        group.ComposeLayoutInstanceId = node.ComposeLayoutInstanceId = "shared-layout";
        node.ComposeProjectIdentity = string.Empty;
        Assert.False(inspector.HasSelectedComposeProject);

        inspector.ClearSelection();
        Assert.False(inspector.HasSelectedComposeProject);
    }
}
