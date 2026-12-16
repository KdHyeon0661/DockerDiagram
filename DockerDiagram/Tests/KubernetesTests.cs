using System.Text;
using DockerDiagram.ApplicationServices;
using DockerDiagram.Contracts;
using DockerDiagram.Diagram;
using DockerDiagram.Infrastructure;
using DockerDiagram.Models;
using DockerDiagram.ViewModels;
using Newtonsoft.Json.Linq;

namespace DockerDiagram.Tests;

public sealed class KubernetesTests
{
    [Fact]
    public void WorkspaceIdentityIncludesServerAndNamespace()
    {
        var primary = new ConnectionProfile
        {
            RuntimeKind = RuntimeKind.Kubernetes, KubernetesContextName = "kind-tests",
            KubernetesServer = "https://localhost:6443", KubernetesNamespace = "studio"
        };
        var candidate = primary.CopyForRuntime("clone", RuntimeKind.Kubernetes);
        Assert.True(ConnectionProfile.IsSameConnection(primary, candidate));
        candidate.KubernetesNamespace = "default";
        Assert.False(ConnectionProfile.IsSameConnection(primary, candidate));
        candidate.KubernetesNamespace = "studio";
        candidate.KubernetesServer = "https://localhost:6444";
        Assert.False(ConnectionProfile.IsSameConnection(primary, candidate));
    }

    [Fact]
    public async Task OfflineWorkspaceDoesNotFallBackToKubectlCurrentContextAsync()
    {
        using var engine = new DockerApiService(new ConnectionProfile
            { RuntimeKind = RuntimeKind.Kubernetes });
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            engine.GetKubernetesInventoryAsync(CancellationToken.None));
        Assert.Contains("컨텍스트", error.Message);
    }

    [Fact]
    public void BindingOfflineWorkspaceUpdatesEverySheetAndRejectsRebinding()
    {
        using var context = new TestSheet(RuntimeKind.Kubernetes);
        using var next = new TestSheet(RuntimeKind.Kubernetes);
        using var unrelated = new TestSheet(RuntimeKind.Kubernetes);
        var workspace = new ConnectionWorkspaceViewModel(new ConnectionProfile { RuntimeKind = RuntimeKind.Kubernetes }, context.Engine);
        workspace.Sheets.Add(context.Sheet);
        workspace.Sheets.Add(next.Sheet);
        var connected = new ConnectionProfile
        {
            Name = "verification",
            KubernetesContextName = "kind-tests", KubernetesServer = "https://localhost:6432", KubernetesNamespace = "staging"
        };
        workspace.BindKubernetesTarget(connected);
        Assert.All(workspace.Sheets, sheet =>
        {
            Assert.Equal("kind-tests", sheet.Profile.KubernetesContextName);
            Assert.Equal("staging", sheet.Profile.KubernetesNamespace);
            Assert.Equal("https://localhost:6432", sheet.Profile.KubernetesServer);
        });
        Assert.False(unrelated.Sheet.Profile.HasKubernetesTarget);
        Assert.Throws<InvalidOperationException>(() => workspace.BindKubernetesTarget(connected));
    }

    [Fact]
    public void PodInventoryMapsUidAndContainerReadiness()
    {
        JObject input = JObject.Parse("""
            {"metadata":{"name":"api","namespace":"staging","uid":"pod-one"},
             "spec":{"containers":[{"image":"api:v1"},{"image":"metrics:v3"}]},
             "status":{"phase":"Running","containerStatuses":[{"ready":true,"restartCount":2},{"ready":false,"restartCount":1}]}}
            """);
        var pods = TestAccess.Call<List<DockerContainer>>(typeof(DockerApiService), "MapKubernetesPods", null,
            (object)new[] { input });
        var pod = Assert.Single(pods);
        Assert.Equal("pod-one", pod.Id);
        Assert.Equal("staging/api", pod.Name);
        Assert.Equal("1/2", pod.KubernetesReady);
        Assert.Equal(3, pod.KubernetesRestarts);
    }

    [Fact]
    public async Task FallbackInventoryKeepsSuccessfulResourcesAndReusesTheNodeLookupAsync()
    {
        var node = new DockerKubernetesNode { Id = "existing-node-query" };
        var deployment = new DockerContainer { Id = "deployment-1" };
        var fallback = TestDouble.Create<IKubernetesService>((method, _) => method.Name switch
        {
            nameof(IKubernetesService.GetKubernetesPodsAsync) => Task.FromException<List<DockerContainer>>(new IOException("pods forbidden")),
            nameof(IKubernetesService.GetKubernetesDeploymentsAsync) => Task.FromResult(new List<DockerContainer> { deployment }),
            nameof(IKubernetesService.GetKubernetesNodesAsync) => throw new InvalidOperationException("Node lookup was already started"),
            _ => Task.FromResult(new List<DockerContainer>())
        });
        var inventory = await KubernetesRuntimeInventory.ReadIndividuallyAsync(fallback, default,
            Task.FromResult(new List<DockerKubernetesNode> { node }));
        Assert.Equal(new[] { "Pods" }, inventory.FailedSections);
        Assert.Same(deployment, Assert.Single(inventory.Deployments));
        Assert.Same(node, Assert.Single(inventory.Nodes));
    }

    [Fact]
    public async Task FallbackInventoryDoesNotQueryAfterCancellationAsync()
    {
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            KubernetesRuntimeInventory.ReadIndividuallyAsync(TestDouble.Create<IKubernetesService>(), new CancellationToken(true)));
    }

    [Fact]
    public void OwnerLinkUsesUidAndNeverLinksAReplacementWithTheSameName()
    {
        using var diagram = new TestSheet(RuntimeKind.Kubernetes);
        var wrong = Node(diagram, "ReplicaSet", "team", "api", """{"metadata":{"uid":"other"}}""");
        var owner = Node(diagram, "ReplicaSet", "team", "api", """{"metadata":{"uid":"expected"}}""");
        var pod = Node(diagram, "Pod", "team", "pod-1",
            """{"metadata":{"ownerReferences":[{"kind":"ReplicaSet","name":"api","uid":"expected"}]}}""");
        KubernetesRelationshipService.RefreshRelationships(diagram.Sheet);
        var link = Assert.Single(diagram.Sheet.Connectors);
        Assert.Equal(RelationType.KubernetesOwner, link.RelationType);
        Assert.Same(owner, link.Source);
        Assert.NotSame(wrong, link.Source);
        Assert.Same(pod, link.Target);
    }

    [Fact]
    public void ServiceSelectorOnlyConnectsToMatchingPodsInItsNamespace()
    {
        using var diagram = new TestSheet(RuntimeKind.Kubernetes);
        var service = Node(diagram, "Service", "team", "gateway", """{"metadata":{},"spec":{"selector":{"app":"gateway","tier":"edge"}}}""");
        var expected = Node(diagram, "Pod", "team", "api", """{"metadata":{"labels":{"app":"gateway","tier":"edge"}}}""");
        Node(diagram, "Pod", "another-team", "api", """{"metadata":{"labels":{"app":"gateway","tier":"edge"}}}""");
        Node(diagram, "Pod", "team", "old-api", """{"metadata":{"labels":{"app":"gateway","tier":"core"}}}""");
        KubernetesRelationshipService.RefreshRelationships(diagram.Sheet);
        var edge = Assert.Single(diagram.Sheet.Connectors);
        Assert.Same(service, edge.Source);
        Assert.Same(expected, edge.Target);
        Assert.Equal(RelationType.KubernetesSelector, edge.RelationType);
    }

    [Fact]
    public void VolumeAndSecretReferencesRespectResourceKindAndNamespace()
    {
        using var diagram = new TestSheet(RuntimeKind.Kubernetes);
        var pod = Node(diagram, "Pod", "team", "batch", """
            {"metadata":{},"spec":{"volumes":[{"persistentVolumeClaim":{"claimName":"disk"}},{"secret":{"secretName":"disk"}}]}}
            """);
        var claim = Node(diagram, "PersistentVolumeClaim", "team", "disk", "{}");
        var secret = Node(diagram, "Secret", "team", "disk", "{}");
        Node(diagram, "Secret", "other", "disk", "{}");
        KubernetesRelationshipService.RefreshRelationships(diagram.Sheet);
        var edges = diagram.Sheet.ConnectorsFor(pod);
        Assert.Equal(2, edges.Count);
        Assert.Same(claim, Assert.Single(edges, item => item.RelationType == RelationType.KubernetesVolumeClaim).Target);
        Assert.Same(secret, Assert.Single(edges, item => item.RelationType == RelationType.KubernetesSecretReference).Target);
    }

    [Fact]
    public void ManifestDefaultsToTheWorkspacesNamespace()
    {
        var manifest = KubernetesDesignManifest.Parse("""
            apiVersion: v1
            kind: Service
            metadata: {name: customer-api}
            """, "test-space");
        Assert.Equal("services", manifest.Resource);
        Assert.Equal("test-space", manifest.Namespace);
        Assert.Equal("test-space", manifest.Json["metadata"]?["namespace"]?.ToString());
    }

    [Fact]
    public void ManifestCannotForgeRuntimeIdentityOrContainMultipleDocuments()
    {
        const string yaml = "apiVersion: v1\nkind: Pod\nmetadata: {name: web}";
        Assert.Throws<InvalidDataException>(() => KubernetesDesignManifest.Parse(yaml + "\n---\n" + yaml, "team"));
        Assert.Throws<InvalidDataException>(() => KubernetesDesignManifest.Parse(yaml.Replace("name: web", "name: web, uid: fake"), "team"));
        Assert.Throws<InvalidDataException>(() => KubernetesDesignManifest.Parse(yaml.Replace("name: web", "name: BAD NAME"), "team"));
    }

    [Fact]
    public void SecretStringDataIsNormalizedIntoBase64Data()
    {
        var manifest = KubernetesDesignManifest.Parse("""
            apiVersion: v1
            kind: Secret
            metadata: {name: credentials}
            stringData: {token: 'fixture secret'}
            """, "team");
        Assert.Null(manifest.Json["stringData"]);
        string encoded = manifest.Json["data"]!["token"]!.ToString();
        Assert.Equal("fixture secret", Encoding.UTF8.GetString(Convert.FromBase64String(encoded)));
    }

    [Fact]
    public void ManifestComparisonIgnoresReadOnlyStatusAndKeyOrder()
    {
        var before = JObject.Parse("""{"metadata":{"uid":"1","resourceVersion":"1"},"spec":{"x":1,"y":2},"status":{"phase":"stale"}}""");
        var after = JObject.Parse("""{"metadata":{"uid":"1","resourceVersion":"2"},"spec":{"y":2,"x":1},"status":{"phase":"live"}}""");
        var result = TestAccess.Call<string[]>(typeof(DockerApiService), "ChangedFields", null, before, after);
        Assert.Empty(result);
        after["spec"]!["x"] = 5;
        Assert.NotEmpty(TestAccess.Call<string[]>(typeof(DockerApiService), "ChangedFields", null, before, after));
    }

    [Fact]
    public void ManifestPatchFirstChecksUidAndVersionBeforeChangingFields()
    {
        var current = JObject.Parse("""{"metadata":{"uid":"before","resourceVersion":"10","annotations":{"team/app":"old"}}}""");
        var desired = JObject.Parse("""{"metadata":{"annotations":{"team/app":"new"}}}""");
        var patch = TestAccess.Call<JArray>(typeof(DockerApiService), "BuildConditionalManifestPatch", null,
            current, desired, "before", "10");
        Assert.Collection(patch,
            first => Assert.True(JToken.DeepEquals(first, JObject.Parse("""{"op":"test","path":"/metadata/uid","value":"before"}"""))),
            second => Assert.True(JToken.DeepEquals(second, JObject.Parse("""{"op":"test","path":"/metadata/resourceVersion","value":"10"}"""))),
            update =>
            {
                Assert.Equal("replace", update["op"]?.ToString());
                Assert.Equal("/metadata/annotations/team~1app", update["path"]?.ToString());
                Assert.Equal("new", update["value"]?.ToString());
            });
    }

    [Fact]
    public async Task PortForwardAndDeleteValidateBeforeStartingKubectlAsync()
    {
        using var engine = new DockerApiService(new ConnectionProfile
            { RuntimeKind = RuntimeKind.Kubernetes });
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            engine.OpenKubernetesPortForward("service", "team", "api", 0, 80));
        Assert.Throws<ArgumentException>(() =>
            engine.OpenKubernetesPortForward("service", "malformed/namespace", "api", 8000, 80));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            engine.DeleteKubernetesResourceAsync("service", "team", "api", ""));
        Assert.Contains("UID", error.Message);
    }


    private static NodeViewModel Node(TestSheet diagram, string kind, string ns, string name, string json)
    {
        NodeViewModel node = diagram.Container(ns + "/" + name, diagram.Sheet.Nodes.Count * 220);
        node.KubernetesKind = kind;
        node.KubernetesNamespace = ns;
        node.KubernetesPodJsonText = json;
        return node;
    }
}
