using System.IO;
using System.IO.Pipes;
using System.Text;
using DockerDiagram.ApplicationServices;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using YamlDotNet.RepresentationModel;

namespace DockerDiagram.Infrastructure;

public partial class DockerApiService
{
    private static readonly string[] RuntimeMetadataFields =
    [
        "uid", "resourceVersion", "generation", "creationTimestamp", "managedFields",
        "deletionTimestamp", "deletionGracePeriodSeconds", "selfLink"
    ];

    internal async Task<IReadOnlyList<KubernetesDesignPlanItem>> BuildKubernetesDesignPlanAsync(
        IReadOnlyList<KubernetesDesignManifest> manifests, CancellationToken token)
    {
        KubernetesTarget target = await VerifyKubernetesTargetAsync(token, recheck: true);
        var plan = new List<KubernetesDesignPlanItem>(manifests.Count);
        foreach (KubernetesDesignManifest manifest in manifests.OrderBy(item => item.ApplyOrder))
        {
            string live = await RunKubectlProcessAsync(TargetArguments(target,
                ["get", manifest.Resource, manifest.Name, "-n", manifest.Namespace, "--ignore-not-found", "-o", "json"]),
                null, token);
            JObject? current = string.IsNullOrWhiteSpace(live) ? null : JObject.Parse(live);

            string[] args = current == null
                ? ["create", "--field-manager=dockerdiagram", "--dry-run=server", "-o", "json", "-f", "-"]
                : ["apply", "--server-side", "--field-manager=dockerdiagram", "--dry-run=server", "-o", "json", "-f", "-"];
            JObject proposed = JObject.Parse(await RunKubernetesDesignCommandAsync(target, manifest, args, manifest.Json, token));
            string? uid = current?["metadata"]?["uid"]?.Value<string>();
            string? version = current?["metadata"]?["resourceVersion"]?.Value<string>();
            if (current != null && (string.IsNullOrWhiteSpace(uid) || string.IsNullOrWhiteSpace(version)))
                throw new InvalidDataException($"{manifest.DisplayName}의 UID 또는 resourceVersion을 확인할 수 없습니다.");

            string[] fields = current == null ? [] : ChangedFields(current, proposed);
            var action = current == null ? KubernetesDesignAction.Create :
                fields.Length > 0 ? KubernetesDesignAction.Update : KubernetesDesignAction.NoChange;
            plan.Add(new(manifest, action, uid, version, fields));
        }
        return plan;
    }

    internal async Task<KubernetesDesignApplyResult> ApplyKubernetesDesignPlanAsync(
        IReadOnlyList<KubernetesDesignPlanItem> approved, CancellationToken token)
    {
        var applied = new List<(KubernetesDesignManifest, string)>();
        var fresh = await BuildKubernetesDesignPlanAsync(approved.Select(item => item.Manifest).ToArray(), token);
        if (approved.Count != fresh.Count || approved.Where((item, index) =>
            item.Manifest != fresh[index].Manifest || item.Action != fresh[index].Action ||
            item.Uid != fresh[index].Uid || item.ResourceVersion != fresh[index].ResourceVersion ||
            !item.ChangedFields.SequenceEqual(fresh[index].ChangedFields, StringComparer.Ordinal)).Any())
        {
            return new(applied, "확인한 뒤 Kubernetes 리소스가 바뀌었습니다. 다시 비교하세요.");
        }

        KubernetesTarget target = await VerifyKubernetesTargetAsync(token, recheck: true);
        foreach (KubernetesDesignPlanItem item in fresh)
        {
            if (token.IsCancellationRequested)
                return new(applied, "적용이 취소되었습니다.");

            if (item.Action == KubernetesDesignAction.NoChange)
            {
                applied.Add((item.Manifest, item.Uid!));
                continue;
            }

            try
            {
                JObject json = (JObject)item.Manifest.Json.DeepClone();
                string[] args = ["create", "--field-manager=dockerdiagram", "-o", "json", "-f", "-"];
                if (item.Action == KubernetesDesignAction.Update)
                {
                    json["metadata"]!["uid"] = item.Uid;
                    json["metadata"]!["resourceVersion"] = item.ResourceVersion;
                    args = ["apply", "--server-side", "--field-manager=dockerdiagram", "-o", "json", "-f", "-"];
                }

                JObject result = JObject.Parse(await RunKubernetesDesignCommandAsync(
                    target, item.Manifest, args, json, CancellationToken.None));
                string? uid = result["metadata"]?["uid"]?.Value<string>();
                if (string.IsNullOrWhiteSpace(uid))
                    throw new InvalidDataException("적용 응답에서 UID를 확인할 수 없습니다.");
                applied.Add((item.Manifest, uid));
            }
            catch (Exception ex)
            {
                return new(applied, $"{item.Manifest.DisplayName} 적용을 확인하지 못했습니다. 다시 비교하세요.\n{ex.Message}");
            }
        }

        return new(applied, null);
    }

    public async Task<KubernetesManifestReview> ReviewKubernetesManifestAsync(string manifestPath)
    {
        string yaml = await File.ReadAllTextAsync(manifestPath);
        if (string.IsNullOrWhiteSpace(yaml))
            throw new InvalidDataException("Kubernetes manifest가 비어 있습니다.");

        CancellationToken token = CancellationToken.None;
        KubernetesTarget target = await VerifyKubernetesTargetAsync(token, recheck: true);
        IReadOnlyList<ManifestOperation> operations = await ReadManifestOperationsAsync(target, yaml, token);
        return new KubernetesManifestReview(Path.GetFileName(manifestPath), target.Context, target.Server,
            target.Namespace, yaml, operations.Select(operation => operation.Change).ToArray());
    }

    public async Task ApplyKubernetesManifestAsync(KubernetesManifestReview review)
    {
        ArgumentNullException.ThrowIfNull(review);
        if (!review.HasChanges)
            return;

        CancellationToken token = CancellationToken.None;
        KubernetesTarget target = await VerifyKubernetesTargetAsync(token, recheck: true);
        if (target != new KubernetesTarget(review.Context, review.Server, review.DefaultNamespace))
            throw new InvalidOperationException("검토한 Kubernetes 연결 대상이 변경되었습니다. 다시 비교하세요.");

        IReadOnlyList<ManifestOperation> operations = await ReadManifestOperationsAsync(target, review.Yaml, token);
        var fresh = operations.Select(operation => operation.Change).ToArray();
        if (review.Changes.Count != fresh.Length ||
            review.Changes.Zip(fresh).Any(pair => pair.First.Resource != pair.Second.Resource ||
                pair.First.Action != pair.Second.Action || pair.First.Uid != pair.Second.Uid ||
                pair.First.ResourceVersion != pair.Second.ResourceVersion ||
                pair.First.ProposedVersion != pair.Second.ProposedVersion ||
                !pair.First.ChangedFields.SequenceEqual(pair.Second.ChangedFields, StringComparer.Ordinal)))
            throw new InvalidOperationException("비교 이후 Kubernetes 리소스가 바뀌었습니다. 다시 비교하세요.");

        int applied = 0;
        foreach (ManifestOperation operation in operations.Where(item => item.Change.Action != KubernetesDesignAction.NoChange))
        {
            string error = $"{operation.Change.Resource.DisplayName} 적용을 완료하지 못했습니다. 완료된 {applied}개 항목을 확인한 뒤 다시 비교하세요.";
            if (operation.Patch is { } patch)
                await RunManifestPatchAsync(target, operation.Payload, patch, dryRun: false, token, error);
            else
                await RunManifestCommandAsync(target, operation.Payload, token, error,
                    "create", "--save-config", "--field-manager=kubectl-client-side-apply", "-f", "-");
            applied++;
        }
    }

    private sealed record ManifestOperation(KubernetesManifestChange Change, string Payload, JArray? Patch = null);

    private static async Task<IReadOnlyList<ManifestOperation>> ReadManifestOperationsAsync(
        KubernetesTarget target, string yaml, CancellationToken token)
    {
        var stream = new YamlStream();
        try
        {
            stream.Load(new StringReader(yaml));
        }
        catch (YamlDotNet.Core.YamlException)
        {
            throw new InvalidDataException("Kubernetes manifest의 YAML 형식을 확인하세요.");
        }

        var operations = new List<ManifestOperation>();
        var resources = new HashSet<KubernetesManifestResource>();
        foreach (YamlMappingNode document in stream.Documents.SelectMany(document => ManifestDocuments(document.RootNode)))
        {
            string input = WriteManifestDocument(document);
            string liveJson = await RunManifestCommandAsync(target, input, token,
                "Kubernetes의 현재 리소스를 조회할 수 없습니다. YAML 형식, 리소스 종류, 조회 권한을 확인하세요.",
                "get", "--ignore-not-found", "-o", "json", "-f", "-");
            JObject? before = ReadLiveManifestResponse(liveJson);
            string[] dryRunArgs = before == null
                ? ["create", "--save-config", "--field-manager=kubectl-client-side-apply", "--dry-run=server", "-o", "json", "-f", "-"]
                : ["apply", "--dry-run=server", "-o", "json", "-f", "-"];
            JObject after = ParseManifestResponse(await RunManifestCommandAsync(target, input, token,
                "Kubernetes 서버가 미리 적용을 완료하지 못했습니다. 리소스 상태, YAML 형식과 적용 권한을 확인하세요.",
                dryRunArgs));

            KubernetesManifestResource resource = ManifestResource(after);
            if (!resources.Add(resource))
                throw new InvalidDataException($"{resource.DisplayName} 리소스가 manifest에 중복되어 있습니다.");

            if (before == null)
            {
                // 서버에서 결정한 네임스페이스로 실제 생성 요청도 고정합니다.
                if (resource.Namespace.Length > 0 && document.Children.TryGetValue("metadata", out YamlNode? node) &&
                    node is YamlMappingNode metadata)
                    metadata.Children[new YamlScalarNode("namespace")] = new YamlScalarNode(resource.Namespace);
                operations.Add(new(new(resource, KubernetesDesignAction.Create, null, null, []),
                    WriteManifestDocument(document)));
                continue;
            }

            string? uid = before["metadata"]?["uid"]?.Value<string>();
            string? version = before["metadata"]?["resourceVersion"]?.Value<string>();
            if (string.IsNullOrWhiteSpace(uid) || string.IsNullOrWhiteSpace(version) ||
                ManifestResource(before) != resource ||
                after["metadata"]?["uid"]?.Value<string>() != uid ||
                after["metadata"]?["resourceVersion"]?.Value<string>() != version)
                throw new InvalidOperationException($"{resource.DisplayName} 조회 중 리소스가 변경되었습니다. 다시 비교하세요.");

            JArray patch = BuildConditionalManifestPatch(before, after, uid, version);
            if (patch.Count == 2)
            {
                operations.Add(new(new(resource, KubernetesDesignAction.NoChange, uid, version, []), string.Empty));
                continue;
            }

            if (resource.Namespace.Length > 0 && document.Children.TryGetValue("metadata", out YamlNode? updateNode) &&
                updateNode is YamlMappingNode updateMetadata)
            {
                updateMetadata.Children[new YamlScalarNode("namespace")] = new YamlScalarNode(resource.Namespace);
                input = WriteManifestDocument(document);
            }
            JObject preview = ParseManifestResponse(await RunManifestPatchAsync(target, input, patch, dryRun: true, token,
                $"{resource.DisplayName} 조건부 갱신을 검토하지 못했습니다. 리소스 상태와 patch 권한을 확인하세요."));
            if (ManifestResource(preview) != resource ||
                preview["metadata"]?["uid"]?.Value<string>() != uid ||
                preview["metadata"]?["resourceVersion"]?.Value<string>() != version)
                throw new InvalidOperationException($"{resource.DisplayName} 조회 중 리소스가 변경되었습니다. 다시 비교하세요.");

            string[] fields = ChangedFields(before, preview);
            string fingerprint = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                Encoding.UTF8.GetBytes(Canonical(Normalize(preview))!.ToString(Formatting.None))));
            operations.Add(new(new(resource, KubernetesDesignAction.Update, uid, version, fields, fingerprint),
                input, patch));
        }

        if (operations.Count == 0)
            throw new InvalidDataException("Kubernetes manifest에 적용할 리소스가 없습니다.");
        return operations;
    }

    private static JArray BuildConditionalManifestPatch(JObject before, JObject after, string uid, string version)
    {
        var patch = new JArray
        {
            new JObject { ["op"] = "test", ["path"] = "/metadata/uid", ["value"] = uid },
            new JObject { ["op"] = "test", ["path"] = "/metadata/resourceVersion", ["value"] = version }
        };
        JObject current = Normalize(before);
        JObject desired = Normalize(after);
        current.Remove("apiVersion");
        current.Remove("kind");
        desired.Remove("apiVersion");
        desired.Remove("kind");
        AppendManifestPatch(patch, current, desired, string.Empty);
        return patch;
    }

    private static void AppendManifestPatch(JArray patch, JObject before, JObject after, string parentPath)
    {
        foreach (string key in before.Properties().Select(property => property.Name)
                     .Union(after.Properties().Select(property => property.Name), StringComparer.Ordinal))
        {
            JToken? current = before[key];
            JToken? desired = after[key];
            if (JToken.DeepEquals(current, desired))
                continue;

            string path = parentPath + "/" + key.Replace("~", "~0", StringComparison.Ordinal)
                .Replace("/", "~1", StringComparison.Ordinal);
            if (current is JObject currentMap && desired is JObject desiredMap)
            {
                AppendManifestPatch(patch, currentMap, desiredMap, path);
                continue;
            }

            var operation = new JObject
            {
                ["op"] = desired == null ? "remove" : current == null ? "add" : "replace",
                ["path"] = path
            };
            if (desired != null)
                operation["value"] = desired.DeepClone();
            patch.Add(operation);
        }
    }

    private static async Task<string> RunManifestPatchAsync(KubernetesTarget target, string yaml, JArray patch,
        bool dryRun, CancellationToken token, string error)
    {
        string pipeName = "DockerDiagram-kubectl-" + Guid.NewGuid().ToString("N");
        using var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using var pipeCancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        string[] args = ["patch", "-f", "-", "--type=json", "--patch-file", @"\\.\pipe\" + pipeName,
            "--field-manager=kubectl-client-side-apply", "-o", "json"];
        if (dryRun)
            args = [.. args, "--dry-run=server"];

        // 패치에는 Secret 값이 있을 수 있어 현재 사용자 전용 파이프로 전달합니다.
        Task sendPatch = SendManifestPatchAsync(pipe, patch, pipeCancellation.Token);
        Task<string> kubectl = RunManifestCommandAsync(target, yaml, token, error, args);
        if (await Task.WhenAny(sendPatch, kubectl) == kubectl)
            await pipeCancellation.CancelAsync();
        try
        {
            await sendPatch;
        }
        catch (OperationCanceledException) when (pipeCancellation.IsCancellationRequested)
        {
        }
        return await kubectl;
    }

    private static async Task SendManifestPatchAsync(NamedPipeServerStream pipe, JArray patch, CancellationToken token)
    {
        using (pipe)
        {
            await pipe.WaitForConnectionAsync(token);
            await pipe.WriteAsync(Encoding.UTF8.GetBytes(patch.ToString(Formatting.None)), token);
        }
    }

    private static IEnumerable<YamlMappingNode> ManifestDocuments(YamlNode node)
    {
        if (node is YamlScalarNode { Value: null or "" })
            yield break;
        if (node is not YamlMappingNode mapping)
            throw new InvalidDataException("Kubernetes manifest의 리소스는 YAML 매핑이어야 합니다.");
        if (mapping.Children.TryGetValue("kind", out YamlNode? kind) &&
            kind is YamlScalarNode { Value: "List" } &&
            mapping.Children.TryGetValue("items", out YamlNode? items) && items is YamlSequenceNode sequence)
        {
            foreach (YamlMappingNode item in sequence.Children.SelectMany(ManifestDocuments))
                yield return item;
        }
        else
        {
            yield return mapping;
        }
    }

    private static string WriteManifestDocument(YamlMappingNode node)
    {
        using var writer = new StringWriter();
        new YamlStream(new YamlDocument(node)).Save(writer, assignAnchors: false);
        return writer.ToString();
    }

    private static JObject ParseManifestResponse(string content)
    {
        using var reader = new JsonTextReader(new StringReader(content)) { DateParseHandling = DateParseHandling.None };
        return JObject.Load(reader);
    }

    private static JObject? ReadLiveManifestResponse(string content)
    {
        if (string.IsNullOrWhiteSpace(content))
            return null;

        JObject response = ParseManifestResponse(content);
        if (response["kind"]?.Value<string>() != "List")
            return response;

        return response["items"] switch
        {
            JArray { Count: 0 } => null,
            JArray { Count: 1 } items when items[0] is JObject item => item,
            _ => throw new InvalidDataException("Kubernetes의 단일 리소스 조회 응답 형식을 확인할 수 없습니다.")
        };
    }

    private static KubernetesManifestResource ManifestResource(JObject resource)
    {
        string? kind = resource["kind"]?.Value<string>();
        string? name = resource["metadata"]?["name"]?.Value<string>();
        string? apiVersion = resource["apiVersion"]?.Value<string>();
        if (string.IsNullOrWhiteSpace(kind) || string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(apiVersion))
            throw new InvalidDataException("Kubernetes 응답에서 리소스 종류, 이름 또는 API 버전을 확인할 수 없습니다.");

        int separator = apiVersion.IndexOf('/');
        return new KubernetesManifestResource(separator < 0 ? string.Empty : apiVersion[..separator],
            kind, resource["metadata"]?["namespace"]?.Value<string>() ?? string.Empty, name);
    }

    private static async Task<string> RunManifestCommandAsync(
        KubernetesTarget target, string yaml, CancellationToken token, string errorMessage, params string[] args)
    {
        try
        {
            return await RunKubectlProcessAsync(TargetArguments(target, args), yaml, token);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // kubectl 오류에는 Secret을 포함한 입력 YAML 내용이 나타날 수 있습니다.
            throw new InvalidOperationException(errorMessage);
        }
    }

    private static async Task<string> RunKubernetesDesignCommandAsync(KubernetesTarget target,
        KubernetesDesignManifest manifest, string[] args, JObject json, CancellationToken token)
    {
        try
        {
            return await RunKubectlProcessAsync(TargetArguments(target, args), json.ToString(Formatting.None), token);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && manifest.Kind == "Secret")
        {
            throw new InvalidOperationException($"{manifest.DisplayName} 요청이 거절되었습니다. Secret의 YAML 형식과 권한을 확인하세요.");
        }
    }

    private static string[] ChangedFields(JObject current, JObject proposed)
    {
        JObject before = Normalize(current);
        JObject after = Normalize(proposed);
        return before.Properties().Select(property => property.Name).Union(after.Properties().Select(property => property.Name))
            .Where(key => !JToken.DeepEquals(Canonical(before[key]), Canonical(after[key])))
            .Order(StringComparer.Ordinal)
            .ToArray();
    }

    private static JObject Normalize(JObject input)
    {
        JObject json = (JObject)input.DeepClone();
        json.Remove("status");
        if (json["metadata"] is JObject metadata)
        {
            foreach (string field in RuntimeMetadataFields)
                metadata.Remove(field);
        }
        return json;
    }

    private static JToken? Canonical(JToken? value) => value switch
    {
        JObject obj => new JObject(obj.Properties().OrderBy(p => p.Name, StringComparer.Ordinal)
            .Select(p => new JProperty(p.Name, Canonical(p.Value)))),
        JArray array => new JArray(array.Select(Canonical)),
        _ => value?.DeepClone()
    };
}
