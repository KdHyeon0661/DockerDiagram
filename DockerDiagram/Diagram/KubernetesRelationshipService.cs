using DockerDiagram.Models;
using DockerDiagram.ViewModels;
using Newtonsoft.Json.Linq;

namespace DockerDiagram.Diagram
{
    public sealed class KubernetesRelationshipService
    {
        public static void RefreshRelationships(SheetViewModel sheet, bool rebuildDesignLinks = false)
        {
            if (sheet.RuntimeKind != RuntimeKind.Kubernetes)
                return;

            if (rebuildDesignLinks)
            {
                foreach (ConnectorViewModel connector in sheet.Connectors.Where(connector =>
                    (connector.RelationType is RelationType.KubernetesOwner or RelationType.KubernetesSelector or
                        RelationType.KubernetesVolumeClaim or RelationType.KubernetesConfigReference or RelationType.KubernetesSecretReference) &&
                    (IsDesignNode(connector.Source) || IsDesignNode(connector.Target))).ToArray())
                {
                    sheet.Connectors.Remove(connector);
                }
            }

            var kubernetesNodes = sheet.Nodes
                .Where(node => node.IsKubernetesResource)
                .ToList();
            if (kubernetesNodes.Count < 2)
                return;

            var metadata = kubernetesNodes
                .Select(node => new KubernetesNodeMetadata(node, TryParseJson(node.KubernetesPodJsonText)))
                .ToArray();
            var nodesByName = metadata.ToLookup(node => node.Name, StringComparer.Ordinal);
            var podsByNamespace = metadata.Where(node => node.Kind is "Pod" or "Deployment" or "ReplicaSet")
                .ToLookup(node => node.Namespace, StringComparer.Ordinal);

            var matchingLinks = new HashSet<(NodeViewModel Source, NodeViewModel Target, RelationType Relation)>();
            foreach (var source in metadata)
            {
                AddOwnerRelationships(sheet, source, nodesByName, matchingLinks);
                AddServiceSelectorRelationships(sheet, source, podsByNamespace, matchingLinks);
                AddReferenceRelationships(sheet, source, nodesByName, source.PersistentVolumeClaims,
                    RelationType.KubernetesVolumeClaim, "PVC", "PersistentVolumeClaim");
                AddReferenceRelationships(sheet, source, nodesByName, source.ConfigMaps,
                    RelationType.KubernetesConfigReference, "ConfigMap");
                AddReferenceRelationships(sheet, source, nodesByName, source.Secrets,
                    RelationType.KubernetesSecretReference, "Secret");
            }

            var nodesWithMetadata = metadata.Where(item => item.HasMetadata).Select(item => item.Node).ToHashSet();
            foreach (ConnectorViewModel connector in sheet.Connectors.ToArray())
            {
                if (connector.Source is not NodeViewModel source || connector.Target is not NodeViewModel target)
                    continue;

                bool canReconcile = connector.RelationType switch
                {
                    RelationType.KubernetesOwner => nodesWithMetadata.Contains(target),
                    RelationType.KubernetesSelector => nodesWithMetadata.Contains(source) && nodesWithMetadata.Contains(target),
                    _ => false
                };
                if (canReconcile && !matchingLinks.Contains((source, target, connector.RelationType)))
                    sheet.Connectors.Remove(connector);
            }

            var nodes = kubernetesNodes.ToHashSet();
            var connectorsByNode = new Dictionary<NodeViewModel, List<ConnectorViewModel>>();
            foreach (ConnectorViewModel connector in sheet.Connectors)
            {
                IndexEndpoint(connector.Source, connector);
                if (!ReferenceEquals(connector.Source, connector.Target))
                    IndexEndpoint(connector.Target, connector);
            }

            foreach (NodeViewModel node in kubernetesNodes)
                node.RefreshConnections(connectorsByNode.GetValueOrDefault(node) ?? []);

            void IndexEndpoint(IConnectableItem endpoint, ConnectorViewModel connector)
            {
                if (endpoint is not NodeViewModel node || !nodes.Contains(node)) return;
                if (!connectorsByNode.TryGetValue(node, out var connections))
                    connectorsByNode.Add(node, connections = []);
                connections.Add(connector);
            }
        }

        private static void AddOwnerRelationships(
            SheetViewModel sheet,
            KubernetesNodeMetadata source,
            ILookup<string, KubernetesNodeMetadata> nodesByName,
            HashSet<(NodeViewModel Source, NodeViewModel Target, RelationType Relation)> matchingLinks)
        {
            foreach (var owner in source.OwnerReferences)
            {
                var ownerNode = nodesByName[owner.Name].FirstOrDefault(candidate =>
                    candidate.Kind.Equals(owner.Kind, StringComparison.Ordinal) &&
                    candidate.Uid.Equals(owner.Uid, StringComparison.Ordinal) &&
                    IsSameNamespaceOrClusterScoped(candidate, source));

                if (ownerNode == null)
                    continue;

                matchingLinks.Add((ownerNode.Node, source.Node, RelationType.KubernetesOwner));
                sheet.TryAddDirectedConnection(
                    ownerNode.Node,
                    source.Node,
                    RelationType.KubernetesOwner);
            }
        }

        private static void AddServiceSelectorRelationships(
            SheetViewModel sheet,
            KubernetesNodeMetadata source,
            ILookup<string, KubernetesNodeMetadata> podsByNamespace,
            HashSet<(NodeViewModel Source, NodeViewModel Target, RelationType Relation)> matchingLinks)
        {
            if (!source.Kind.Equals("Service", StringComparison.OrdinalIgnoreCase) ||
                source.SelectorLabels.Count == 0)
            {
                return;
            }

            string? selectorLabel = null;
            foreach (var pod in podsByNamespace[source.Namespace])
            {
                bool matches = source.SelectorLabels.All(selector =>
                    pod.Labels.TryGetValue(selector.Key, out string? value) &&
                    value.Equals(selector.Value, StringComparison.Ordinal));

                if (!matches)
                    continue;

                selectorLabel ??= string.Join(", ", source.SelectorLabels.Select(label => $"{label.Key}={label.Value}"));
                matchingLinks.Add((source.Node, pod.Node, RelationType.KubernetesSelector));
                sheet.TryAddDirectedConnection(
                    source.Node,
                    pod.Node,
                    RelationType.KubernetesSelector,
                    ipAddress: selectorLabel);
            }
        }

        private static bool IsDesignNode(IConnectableItem item) =>
            item is NodeViewModel node && node.KubernetesDesignYaml.Length > 0;

        private static void AddReferenceRelationships(
            SheetViewModel sheet,
            KubernetesNodeMetadata source,
            ILookup<string, KubernetesNodeMetadata> nodesByName,
            IEnumerable<string> references,
            RelationType relation,
            params string[] kinds)
        {
            foreach (string name in references.Distinct(StringComparer.Ordinal))
            {
                var target = nodesByName[name].FirstOrDefault(candidate =>
                    kinds.Contains(candidate.Kind, StringComparer.Ordinal) &&
                    candidate.Namespace.Equals(source.Namespace, StringComparison.Ordinal));
                if (target != null)
                    sheet.TryAddDirectedConnection(source.Node, target.Node, relation, mountPath: name);
            }
        }

        private static JObject? TryParseJson(string json)
        {
            if (string.IsNullOrWhiteSpace(json))
                return null;

            try
            {
                return JObject.Parse(json);
            }
            catch
            {
                return null;
            }
        }

        private static bool IsSameNamespaceOrClusterScoped(KubernetesNodeMetadata owner, KubernetesNodeMetadata child)
        {
            return string.IsNullOrWhiteSpace(owner.Namespace) ||
                   string.IsNullOrWhiteSpace(child.Namespace) ||
                   owner.Namespace.Equals(child.Namespace, StringComparison.Ordinal);
        }

        private sealed class KubernetesNodeMetadata
        {
            public KubernetesNodeMetadata(NodeViewModel node, JObject? raw)
            {
                Node = node;
                Kind = string.IsNullOrWhiteSpace(node.KubernetesKind) ? "Pod" : node.KubernetesKind;
                Namespace = node.KubernetesNamespace;
                Name = node.KubernetesResourceName;
                Uid = raw?["metadata"]?["uid"]?.Value<string>() ?? node.ContainerId;
                HasMetadata = raw?["metadata"] is JObject;
                JToken? template = raw?["spec"]?["template"];
                JToken? spec = template?["spec"] ?? raw?["spec"];
                Labels = ReadStringMap((template?["metadata"]?["labels"] ?? raw?["metadata"]?["labels"]) as JObject);
                SelectorLabels = ReadStringMap(raw?["spec"]?["selector"] as JObject);
                OwnerReferences = ReadOwnerReferences(raw);
                PersistentVolumeClaims = VolumeReferences(spec, "persistentVolumeClaim", "claimName");
                ConfigMaps = VolumeReferences(spec, "configMap", "name")
                    .Concat(ContainerReferences(spec, "configMap"));
                Secrets = VolumeReferences(spec, "secret", "secretName")
                    .Concat(ContainerReferences(spec, "secret"))
                    .Concat(ReadNames(spec?["imagePullSecrets"]?.Select(item => item["name"])));

            }

            public NodeViewModel Node { get; }
            public string Kind { get; }
            public string Namespace { get; }
            public string Name { get; }
            public string Uid { get; }
            public bool HasMetadata { get; }
            public Dictionary<string, string> Labels { get; }
            public Dictionary<string, string> SelectorLabels { get; }
            public List<KubernetesOwnerReference> OwnerReferences { get; }
            public IEnumerable<string> PersistentVolumeClaims { get; }
            public IEnumerable<string> ConfigMaps { get; }
            public IEnumerable<string> Secrets { get; }

            private static Dictionary<string, string> ReadStringMap(JObject? source)
            {
                return source?.Properties()
                    .Where(property => property.Value.Type != JTokenType.Null)
                    .ToDictionary(
                        property => property.Name,
                        property => property.Value.ToString(),
                        StringComparer.Ordinal)
                    ?? new Dictionary<string, string>(StringComparer.Ordinal);
            }

            private static List<KubernetesOwnerReference> ReadOwnerReferences(JObject? raw)
            {
                return raw?["metadata"]?["ownerReferences"]?
                    .OfType<JObject>()
                    .Select(owner => new KubernetesOwnerReference(
                        owner["kind"]?.ToString() ?? string.Empty,
                        owner["name"]?.ToString() ?? string.Empty,
                        owner["uid"]?.ToString() ?? string.Empty))
                    .Where(owner => !string.IsNullOrWhiteSpace(owner.Kind) &&
                                    !string.IsNullOrWhiteSpace(owner.Name) &&
                                    !string.IsNullOrWhiteSpace(owner.Uid))
                    .ToList()
                    ?? [];
            }

            private static IEnumerable<string> VolumeReferences(JToken? spec, string kind, string key) =>
                ReadNames(spec?["volumes"]?.Select(volume => volume[kind]?[key]));

            private static IEnumerable<string> ContainerReferences(JToken? spec, string prefix)
            {
                var containers = (spec?["containers"]?.OfType<JObject>() ?? [])
                    .Concat(spec?["initContainers"]?.OfType<JObject>() ?? []);
                foreach (JObject container in containers)
                {
                    foreach (string name in ReadNames(container["envFrom"]?.Select(value => value[$"{prefix}Ref"]?["name"])))
                        yield return name;
                    foreach (string name in ReadNames(container["env"]?.Select(value => value["valueFrom"]?[$"{prefix}KeyRef"]?["name"])))
                        yield return name;
                }
            }

            private static IEnumerable<string> ReadNames(IEnumerable<JToken?>? values) =>
                (values ?? []).OfType<JValue>().Select(value => value.ToString())
                    .Where(value => !string.IsNullOrWhiteSpace(value));
        }

        private sealed record KubernetesOwnerReference(string Kind, string Name, string Uid);
    }
}
