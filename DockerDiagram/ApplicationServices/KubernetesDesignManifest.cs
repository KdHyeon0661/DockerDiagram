using System.IO;
using DockerDiagram.Infrastructure;
using Newtonsoft.Json.Linq;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;
using YamlDotNet.Serialization;

namespace DockerDiagram.ApplicationServices;

internal sealed record KubernetesDesignManifest(string Kind, string ApiVersion, string Resource, string Namespace,
    string Name, string Yaml, JObject Json)
{
    private static readonly IDeserializer Deserializer = new DeserializerBuilder()
        .WithAttemptingUnquotedStringTypeDeserialization()
        .WithDuplicateKeyChecking()
        .Build();

    private static readonly Dictionary<string, (string Version, string Resource, string Body)> Templates = new(StringComparer.Ordinal)
    {
        ["Deployment"] = ("apps/v1", "deployments.apps", """
            spec:
              replicas: 1
              selector:
                matchLabels:
                  app: web
              template:
                metadata:
                  labels:
                    app: web
                spec:
                  containers:
                    - name: web
                      image: nginx:alpine
                      ports:
                        - containerPort: 80
            """),
        ["Pod"] = ("v1", "pods", """
            spec:
              containers:
                - name: web
                  image: nginx:alpine
            """),
        ["Service"] = ("v1", "services", """
            spec:
              selector:
                app: web
              ports:
                - port: 80
                  targetPort: 80
            """),
        ["PersistentVolumeClaim"] = ("v1", "persistentvolumeclaims", """
            spec:
              accessModes:
                - ReadWriteOnce
              resources:
                requests:
                  storage: 1Gi
            """),
        ["ConfigMap"] = ("v1", "configmaps", "data: {}"),
        ["Secret"] = ("v1", "secrets", "type: Opaque\nstringData: {}"),
        ["Ingress"] = ("networking.k8s.io/v1", "ingresses.networking.k8s.io", """
            spec:
              rules:
                - host: web.example.test
                  http:
                    paths:
                      - path: /
                        pathType: Prefix
                        backend:
                          service:
                            name: web
                            port:
                              number: 80
            """)
    };

    public static IReadOnlyList<string> Kinds { get; } = Templates.Keys.ToArray();
    public string DisplayName => $"{Kind} · {Namespace}/{Name}";
    public int ApplyOrder => Kind switch
    {
        "ConfigMap" or "Secret" or "PersistentVolumeClaim" => 0,
        "Deployment" or "Pod" => 1,
        "Service" => 2,
        _ => 3
    };

    public static string CreateTemplate(string kind, string ns, string name)
    {
        var template = Templates[kind];
        string metadata = kind == "Pod" ? "\n  labels:\n    app: web" : "";
        return $"apiVersion: {template.Version}\nkind: {kind}\nmetadata:\n  name: {name}\n  namespace: {ns}{metadata}\n{template.Body}\n";
    }

    public static KubernetesDesignManifest Parse(string yaml, string defaultNamespace)
    {
        if (string.IsNullOrWhiteSpace(yaml))
            throw new InvalidDataException("Kubernetes 리소스 YAML을 입력하세요.");

        JObject root;
        try
        {
            var parser = new Parser(new StringReader(yaml));
            object? document = Deserializer.Deserialize<object>(parser);
            if (parser.Current is not null and not StreamEnd)
                throw new InvalidDataException("캔버스 항목 하나에 리소스 하나를 입력하세요.");
            root = document == null ? new JObject() : JObject.FromObject(document);
        }
        catch (Exception ex) when (ex is YamlException or ArgumentException or Newtonsoft.Json.JsonException)
        {
            // Invalid Secret YAML can be included in parser exception messages.
            throw new InvalidDataException("YAML을 해석하지 못했습니다. 들여쓰기, 값 형식 또는 중복 키를 확인하세요.");
        }

        string kind = root["kind"]?.Value<string>() ?? "";
        string version = root["apiVersion"]?.Value<string>() ?? "";
        if (!Templates.TryGetValue(kind, out var type) || type.Version != version)
            throw new InvalidDataException("지원하는 리소스 종류와 API 버전을 선택하세요.");

        if (root["metadata"] is not JObject metadata)
            throw new InvalidDataException("metadata.name을 입력하세요.");
        string name = metadata["name"]?.Value<string>() ?? "";
        string ns = metadata["namespace"]?.Value<string>() ?? defaultNamespace;
        if (!DockerApiService.IsKubernetesIdentifier(name) || !DockerApiService.IsKubernetesIdentifier(ns))
            throw new InvalidDataException("metadata.name 또는 namespace가 올바르지 않습니다.");

        if (root["status"] != null || metadata["uid"] != null || metadata["resourceVersion"] != null ||
            metadata["managedFields"] != null || metadata["generateName"] != null)
            throw new InvalidDataException("설계 YAML에는 status, UID, resourceVersion, managedFields 또는 generateName을 사용할 수 없습니다.");

        metadata["namespace"] = ns;
        if (kind == "Secret" && root.TryGetValue("stringData", out JToken? plain))
        {
            if (plain is not JObject values || values.Properties().Any(value => value.Value.Type != JTokenType.String) ||
                (root["data"] != null && root["data"] is not JObject))
                throw new InvalidDataException("Secret의 stringData와 data는 문자열 값으로 구성된 맵이어야 합니다.");

            JObject data = root["data"] as JObject ?? new JObject();
            foreach (JProperty item in values.Properties())
                data[item.Name] = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(item.Value.Value<string>()!));
            root.Remove("stringData");
            root["data"] = data;
        }
        return new(kind, version, type.Resource, ns, name, yaml.Trim(), root);
    }
}

internal enum KubernetesDesignAction { Create, Update, NoChange }

internal sealed record KubernetesDesignPlanItem(KubernetesDesignManifest Manifest,
    KubernetesDesignAction Action, string? Uid, string? ResourceVersion, IReadOnlyList<string> ChangedFields);

internal sealed record KubernetesDesignApplyResult(IReadOnlyList<(KubernetesDesignManifest Manifest, string Uid)> Applied,
    string? Error);

public sealed class KubernetesManifestReview
{
    internal KubernetesManifestReview(string sourceName, string context, string server, string defaultNamespace,
        string yaml, IReadOnlyList<KubernetesManifestChange> changes)
    {
        SourceName = sourceName;
        Context = context;
        Server = server;
        DefaultNamespace = defaultNamespace;
        Yaml = yaml;
        Changes = changes;
    }

    internal string SourceName { get; }
    internal string Context { get; }
    internal string Server { get; }
    internal string DefaultNamespace { get; }
    internal string Yaml { get; }
    internal IReadOnlyList<KubernetesManifestChange> Changes { get; }
    public bool HasChanges => Changes.Any(item => item.Action != KubernetesDesignAction.NoChange);

    public string Summary => string.Join(Environment.NewLine,
        new[] { SourceName, $"{Context} · {Server}", $"기본 namespace · {DefaultNamespace}", string.Empty }
            .Concat(Changes.Select(item =>
            {
                string action = item.Action switch
                {
                    KubernetesDesignAction.Create => "생성",
                    KubernetesDesignAction.Update => $"변경 ({string.Join(", ", item.ChangedFields)})",
                    _ => "변경 없음"
                };
                return $"{item.Resource.DisplayName} · {action}";
            })));
}

internal sealed record KubernetesManifestResource(string ApiGroup, string Kind, string Namespace, string Name)
{
    public string DisplayName
    {
        get
        {
            string name = Namespace.Length == 0 ? $"{Name} (클러스터 범위)" : $"{Namespace}/{Name}";
            return $"{(ApiGroup.Length == 0 ? Kind : $"{Kind}.{ApiGroup}")} · {name}";
        }
    }
}

internal sealed record KubernetesManifestChange(KubernetesManifestResource Resource, KubernetesDesignAction Action,
    string? Uid, string? ResourceVersion, IReadOnlyList<string> ChangedFields, string? ProposedVersion = null);
