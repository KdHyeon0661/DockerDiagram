using System.Reflection;
using DockerDiagram.ApplicationServices;
using DockerDiagram.Models;
using DockerDiagram.ViewModels;

namespace DockerDiagram.Tests;

public sealed class ResourceExplorerComposeProjectTests
{
    [Fact]
    public void ComposePaletteKeepsRowsStableAndShowsOnlyUnplacedResources()
    {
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
                    },
                    new DockerContainer { Id = "backend-id", Name = "backend" }
                ]
            };
            SetRawComposeProjects(context.Main.Explorer, project);

            context.Main.Explorer.UpdateAvailableItems();
            Assert.Equal(2, Assert.Single(context.Main.Explorer.ComposeProjects).ResourceCount);

            NodeViewModel placedNode = DiagramNodeFactory.CreateContainer(
                context.DockerService,
                context.DockerService,
                context.DialogService);
            placedNode.Name = "frontend";
            placedNode.ContainerId = "frontend-id";
            placedNode.ComposeProjectIdentity = project.IdentityKey;
            placedNode.ComposeProjectName = project.Name;
            sheet.Nodes.Add(placedNode);

            context.Main.SheetManager.AddSheet();
            SetRawComposeProjects(context.Main.Explorer, project);
            context.Main.Explorer.UpdateAvailableItems();
            Assert.Equal("backend-id", Assert.Single(Assert.Single(context.Main.Explorer.ComposeProjects).Containers).Id);
            context.Main.ActiveSheet!.PlaceNodeAt(project.Containers[1], 200, 200);
            Assert.Empty(context.Main.Explorer.ComposeProjects);

            sheet.Nodes.Remove(placedNode);
            context.Main.Explorer.UpdateAvailableItems();
            Assert.Equal("frontend-id", Assert.Single(Assert.Single(context.Main.Explorer.ComposeProjects).Containers).Id);
        }

        {
            using var context = new SynchronizationTestContext();
            ResourceExplorerViewModel explorer = context.Main.Explorer;
            DockerContainer Container(string id, string state) => new()
            {
                Id = id, Name = id, State = state, ComposeProjectName = "webstack", ProjectSource = "Compose"
            };
            var first = new DockerRuntimeInventory
            {
                Containers = [Container("frontend", "running"), Container("backend", "running")],
                Volumes = [new DockerVolume { Id = "data", Name = "data", ComposeProjectName = "webstack", ProjectSource = "Compose" }]
            };
            explorer.ShowDockerInventory(first, "first");
            DockerComposeProject row = Assert.Single(explorer.ComposeProjects);
            row.IsDetailsExpanded = true;
            DockerContainer backend = Assert.IsType<DockerContainer>(row.Containers.Single(item => item.Id == "backend"));
            int collectionChanges = 0;
            explorer.ComposeProjects.CollectionChanged += (_, _) => collectionChanges++;
            var propertyChanges = new List<string?>();
            row.PropertyChanged += (_, args) => propertyChanges.Add(args.PropertyName);

            var stateChanged = first with { Containers = [Container("frontend", "running"), Container("backend", "exited")] };
            explorer.ShowDockerInventory(stateChanged, "updated");
            Assert.Same(row, Assert.Single(explorer.ComposeProjects));
            Assert.Equal("exited", backend.State);
            Assert.True(row.IsDetailsExpanded);
            Assert.Empty(propertyChanges);

            row.IsDetailsExpanded = false;
            explorer.ShowDockerInventory(stateChanged with { Containers = [Container("backend", "exited")] }, "one removed");
            Assert.Same(row, Assert.Single(explorer.ComposeProjects));
            Assert.False(row.IsDetailsExpanded);
            Assert.Equal("backend", Assert.Single(row.Containers).Id);
            Assert.Equal(2, row.ResourceCount);
            Assert.Contains(nameof(DockerComposeProject.Containers), propertyChanges);
            Assert.Contains(nameof(DockerComposeProject.ResourceCount), propertyChanges);
            Assert.Equal(0, collectionChanges);
        }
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
