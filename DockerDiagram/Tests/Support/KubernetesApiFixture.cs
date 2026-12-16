using Newtonsoft.Json.Linq;
using static DockerDiagram.Tests.ScriptedDockerApiServer;

namespace DockerDiagram.Tests;

internal sealed class KubernetesApiFixture : IAsyncDisposable
{
    public const string Context = "dockerdiagram-fixture";
    public const string UnselectedContext = "unselected-fixture";
    public const string Namespace = "fixture";

    private const string ConfigMaps = "/api/v1/configmaps";
    private const string NamespacedConfigMaps = "/api/v1/namespaces/" + Namespace + "/configmaps";
    private readonly ScenarioDirectory _files = new();
    private readonly ScriptedDockerApiServer _server;
    private readonly Dictionary<string, JObject> _stored = new(StringComparer.Ordinal);

    public KubernetesApiFixture()
    {
        _server = new ScriptedDockerApiServer(Respond);
        Server = new UriBuilder(_server.DockerEndpoint) { Scheme = "http" }.Uri.AbsoluteUri.TrimEnd('/');
        ConfigFile = _files.Write("kubeconfig.json", new JObject
        {
            ["apiVersion"] = "v1",
            ["kind"] = "Config",
            ["current-context"] = UnselectedContext,
            ["clusters"] = new JArray(
                new JObject { ["name"] = Context, ["cluster"] = new JObject { ["server"] = Server } },
                new JObject { ["name"] = UnselectedContext, ["cluster"] = new JObject { ["server"] = "http://127.0.0.1:1" } }),
            ["contexts"] = new JArray(
                new JObject { ["name"] = Context, ["context"] = new JObject { ["cluster"] = Context, ["user"] = Context, ["namespace"] = Namespace } },
                new JObject { ["name"] = UnselectedContext,
                    ["context"] = new JObject { ["cluster"] = UnselectedContext, ["user"] = Context, ["namespace"] = "unselected" } }),
            ["users"] = new JArray(new JObject { ["name"] = Context, ["user"] = new JObject() })
        }.ToString());
    }

    public string ConfigFile { get; }
    public string Server { get; }

    public void AssertDryRun()
    {
        var create = Assert.Single(_server.Requests, request => request.Method == "POST");
        Assert.Contains("dryRun=All", create.RawTarget.Split('?', 2).ElementAtOrDefault(1)?.Split('&') ?? []);
        Assert.Equal(2, _server.Requests.Count(request => request.Method == "GET" &&
            request.RawTarget.Split('?', 2)[0] == ConfigMaps));
        Assert.Empty(_stored);
    }

    public async ValueTask DisposeAsync()
    {
        try { await _server.DisposeAsync(); }
        finally { _files.Dispose(); }
    }

    private Response Respond(Request request)
    {
        string[] uri = request.RawTarget.Split('?', 2);
        string path = uri[0];
        if (request.Method == "POST" && path == NamespacedConfigMaps)
        {
            var creation = JObject.Parse(request.Body);
            var metadata = (JObject)creation["metadata"]!;
            string name = metadata.Value<string>("name")!;
            metadata["namespace"] = Namespace;
            metadata["uid"] = Guid.NewGuid().ToString();
            if (uri.Length != 2 || !uri[1].Split('&').Contains("dryRun=All"))
                _stored.Add(name, creation);
            return Json(creation.ToString(), 201);
        }

        if (request.Method == "GET")
        {
            switch (path)
            {
                case "/api":
                    return Json("""{"kind":"APIVersions","apiVersion":"v1","versions":["v1"]}""");
                case "/apis":
                    return Json("""{"kind":"APIGroupList","apiVersion":"v1","groups":[]}""");
                case "/api/v1":
                    return Json("""
                        {"kind":"APIResourceList","apiVersion":"v1","groupVersion":"v1",
                         "resources":[{"name":"configmaps","singularName":"configmap","namespaced":true,
                                       "kind":"ConfigMap","verbs":["get","list","create","delete","patch"]}]}
                        """);
                case "/openapi/v3":
                    return Json("""{"paths":{"api/v1":{"serverRelativeURL":"/openapi/v3/api/v1"}}}""");
                case "/openapi/v3/api/v1":
                    return Json(OpenApiSchema);
                case ConfigMaps:
                case NamespacedConfigMaps:
                    return Json(new JObject
                    {
                        ["apiVersion"] = "v1",
                        ["kind"] = "ConfigMapList",
                        ["items"] = new JArray(_stored.Values)
                    }.ToString());
            }
        }

        if (path.StartsWith(NamespacedConfigMaps + "/", StringComparison.Ordinal))
        {
            string name = path[(NamespacedConfigMaps.Length + 1)..];
            if (_stored.TryGetValue(name, out var item))
            {
                if (request.Method == "GET") return Json(item.ToString());
                if (request.Method == "DELETE" &&
                    JObject.Parse(request.Body)["preconditions"]?["uid"]?.ToString() ==
                    item["metadata"]?["uid"]?.ToString())
                {
                    _stored.Remove(name);
                    return Json("""{"apiVersion":"v1","kind":"Status","status":"Success"}""");
                }
            }
        }

        return Json("""{"kind":"Status","apiVersion":"v1","status":"Failure","reason":"NotFound","message":"not found","code":404}""", 404);
    }

    private const string OpenApiSchema = """
        {"openapi":"3.0.0","info":{"title":"DockerDiagram fixture","version":"1"},
         "paths":{
           "/api/v1/namespaces/{namespace}/configmaps":{"post":{
             "x-kubernetes-group-version-kind":{"group":"","version":"v1","kind":"ConfigMap"},
             "parameters":[{"name":"fieldValidation","in":"query","schema":{"type":"string"}}],
             "responses":{"200":{"description":"OK"}}}},
           "/api/v1/namespaces/{namespace}/configmaps/{name}":{"patch":{
             "x-kubernetes-group-version-kind":{"group":"","version":"v1","kind":"ConfigMap"},
             "parameters":[{"name":"fieldValidation","in":"query","schema":{"type":"string"}}],
             "responses":{"200":{"description":"OK"}}}}}}
        """;
}
