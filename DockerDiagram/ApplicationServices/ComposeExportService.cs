using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using DockerDiagram.Common;
using DockerDiagram.Contracts;
using DockerDiagram.Infrastructure;
using DockerDiagram.Models;
using DockerDiagram.ViewModels;

namespace DockerDiagram.ApplicationServices
{
    /// <summary>
    /// 현재 시트의 Docker 구성을 Compose YAML로 내보냅니다.
    /// </summary>
    public static partial class ComposeExportService
    {
        /// <summary>
        /// 저장 위치를 선택하고 시트 데이터를 Compose YAML 파일로 저장합니다.
        /// </summary>
        public static void ExportToCompose(SheetViewModel sheet, IDialogService dialogService)
        {
            if (sheet == null)
            {
                dialogService.ShowMessage("내보낼 Compose 서비스가 없습니다.");
                return;
            }

            try
            {
                ReadServiceDefinitions(sheet, ComposeYamlHelper.ToMutableRootMap(sheet.ComposeRawYaml));
                string? filePath = dialogService.ShowSaveFileDialog(
                    "Docker Compose File (*.yml)|*.yml|All Files (*.*)|*.*",
                    ".yml",
                    "docker-compose.yml",
                    "Export to Docker Compose");
                if (string.IsNullOrWhiteSpace(filePath)) return;

                string yamlContent = BuildYaml(sheet, out List<string> skippedDependencies,
                    out bool needsSourcePathCheck, filePath);
                File.WriteAllText(filePath, yamlContent, Encoding.UTF8);
                string notice = skippedDependencies.Count == 0 ? string.Empty
                    : "\n\n순환 시작 의존성에서 제외된 선\n" + string.Join("\n", skippedDependencies);
                if (needsSourcePathCheck)
                    notice += "\n\n원본 위치를 확정할 수 없는 파일이나 빌드 경로가 있습니다. Compose 적용 전에 경로를 확인하세요.";
                dialogService.ShowInfo($"파일이 생성되었습니다.\n{filePath}{notice}", "Compose 내보내기");
            }
            catch (Exception ex)
            {
                dialogService.ShowMessage($"내보내기 실패: {ex.Message}");
            }
        }

        /// <summary>
        /// 시트의 데이터(노드, 연결선, 그룹)를 분석하여 ComposeFileModel 객체로 매핑한 뒤, YAML 문자열로 직렬화합니다.
        /// </summary>
        private static string GenerateYaml(SheetViewModel sheet) => BuildYaml(sheet, out _, out _);

        private static string BuildYaml(SheetViewModel sheet, out List<string> skippedDependencies,
            out bool needsSourcePathCheck, string? exportPath = null)
        {
            // 1. import 원본이 있으면 그 구조를 바탕으로 시작해, 아직 UI가 직접 편집하지 않는 Compose 필드를 보존합니다.
            var composeRoot = ComposeYamlHelper.ToMutableRootMap(sheet.ComposeRawYaml);
            var serviceDefinitions = ReadServiceDefinitions(sheet, composeRoot);
            string? destination = exportPath == null ? null : Path.GetDirectoryName(Path.GetFullPath(exportPath));
            string? sourcePrefix = destination != null && !string.IsNullOrWhiteSpace(sheet.ComposeSourceDirectory)
                ? Path.GetRelativePath(destination, sheet.ComposeSourceDirectory).Replace('\\', '/')
                : null;
            bool unresolvedPath = false;
            var inheritedComposeFiles = new Dictionary<string, Dictionary<object, object>?>(StringComparer.OrdinalIgnoreCase);

            string RebasePath(string path)
            {
                if (destination == null || sourcePrefix == "." || !IsRelativeComposePath(path))
                    return path;
                if (sourcePrefix == null || path.StartsWith('$'))
                {
                    unresolvedPath |= !string.IsNullOrWhiteSpace(sheet.ComposeRawYaml);
                    return path;
                }

                string prefix = sourcePrefix == ".." || sourcePrefix.StartsWith("../", StringComparison.Ordinal) ||
                    Path.IsPathRooted(sourcePrefix)
                    ? sourcePrefix
                    : "./" + sourcePrefix;
                return prefix.TrimEnd('/').Replace("$", "$$", StringComparison.Ordinal) + "/" + path.Replace('\\', '/');
            }

            var nodeIdToServiceName = new Dictionary<string, string>();
            var usedServiceNames = new HashSet<string>();
            var containerNodes = serviceDefinitions.Keys.ToList();
            var localServiceNames = ComposeYamlHelper.ToListOrMappingKeys(ComposeYamlHelper.GetValue(composeRoot, "services"))
                .ToHashSet(StringComparer.Ordinal);
            var includes = ComposeYamlHelper.GetValue(composeRoot, "include") as List<object>;

            // 서비스 이름 확정 (중복 방지 매핑)
            foreach (var node in containerNodes)
            {
                string baseName = !string.IsNullOrWhiteSpace(node.ComposeServiceName)
                    ? node.ComposeServiceName
                    : SanitizeServiceName(node.Name);
                string uniqueName = EnsureUniqueName(baseName, usedServiceNames);

                usedServiceNames.Add(uniqueName);
                nodeIdToServiceName[node.Id] = uniqueName;
                localServiceNames.Add(baseName);
                localServiceNames.Add(uniqueName);
            }

            skippedDependencies = [];
            var dependenciesByService = BuildServiceDependencies(sheet, containerNodes, skippedDependencies);

            var existingVolumes = ComposeYamlHelper.GetMapping(ComposeYamlHelper.GetValue(composeRoot, "volumes")) ?? [];
            var volumeMap = new Dictionary<object, object>();
            var volumeKeysByName = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (NodeViewModel volume in sheet.Nodes.Where(node => node.Type == NodeType.Volume &&
                         !ContainerMountParser.IsBindSource(node.Name)))
            {
                string key = volume.Name;
                existingVolumes.TryGetValue(FindExistingKey(existingVolumes, key) ?? key, out object? definition);
                volumeMap[key] = BuildVolumeDefinition(volume, ComposeYamlHelper.GetMapping(definition));
                volumeKeysByName.TryAdd(volume.EffectiveVolumeName, key);
            }

            string ReferenceVolume(string name)
            {
                if (volumeKeysByName.TryGetValue(name, out string? key)) return key;
                if (volumeMap.ContainsKey(name) && existingVolumes.ContainsKey(name)) return name;

                foreach (var (originalKey, originalValue) in existingVolumes)
                {
                    if (originalKey is not string alias || volumeMap.ContainsKey(alias)) continue;
                    var definition = ComposeYamlHelper.GetMapping(originalValue);
                    string? dockerName = definition == null ? null : ComposeYamlHelper.GetValue(definition, "name") as string;
                    if (alias != name && dockerName != name) continue;
                    volumeMap[alias] = originalValue;
                    volumeKeysByName.Add(name, alias);
                    return alias;
                }

                key = EnsureUniqueName(name, volumeMap.Keys.OfType<string>().ToHashSet(StringComparer.Ordinal));
                volumeMap[key] = new Dictionary<object, object> { ["external"] = true, ["name"] = name };
                volumeKeysByName.Add(name, key);
                return key;
            }

            // 2. Services 생성
            var services = new Dictionary<object, object>();
            foreach (var (node, service) in serviceDefinitions)
            {
                string serviceName = nodeIdToServiceName[node.Id];

                WriteServiceRestartPolicy(service, node.RestartPolicy);
                WriteServicePorts(service, node.PortBindings);
                WriteContainerFields(service, node);

                WriteServiceEnvironment(service, node.EnvironmentVariables);
                unresolvedPath |= RebaseServiceFiles(service, RebasePath, composeRoot,
                    sheet.ComposeSourceDirectory, inheritedComposeFiles);

                var connectedVolumes = DockerGroupConnections.ResolveComposeMounts(sheet, node, ReferenceVolume)
                    .Select(mount => BuildComposeMountDefinition(mount, RebasePath)).ToList();
                // 마운트는 UI/런타임에서 편집할 수 있으므로 원본 YAML보다 현재 다이어그램 상태가 우선입니다.
                // tmpfs도 volumes long syntax로 통합해 두 키에 같은 대상이 중복되지 않게 합니다.
                RemoveComposeKey(service, "volumes");
                RemoveComposeKey(service, "tmpfs");
                if (connectedVolumes.Count > 0)
                    ComposeYamlHelper.SetValue(service, "volumes", connectedVolumes);

                // 의존성(depends_on) 정보 세팅
                WriteServiceDependencies(service, dependenciesByService[node], nodeIdToServiceName,
                    localServiceNames, includes is { Count: > 0 });

                WriteServiceNetworks(service, GetConnectedNetworks(node, sheet), node.ContainerNetworkMode);

                services[serviceName] = service;
            }

            if (services.Count > 0)
                composeRoot["services"] = services;
            else
                RemoveComposeKey(composeRoot, "services");
            if (includes != null)
                RebaseIncludes(includes, RebasePath);
            foreach (string key in new[] { "configs", "secrets" })
            {
                var definitions = ComposeYamlHelper.GetMapping(ComposeYamlHelper.GetValue(composeRoot, key));
                if (definitions != null)
                {
                    foreach (object definition in definitions.Values)
                    {
                        if (definition is Dictionary<object, object> fileDefinition)
                            RebasePathField(fileDefinition, "file", RebasePath);
                    }
                }
            }

            // 3. Networks 생성. 원본 네트워크 설정(driver/options/ipam/labels 등)은 보존하고, 새 그룹만 추가합니다.
            var networkGroups = sheet.Groups.Where(g => g.Type == GroupType.Network).ToList();
            var existingNetworks = ComposeYamlHelper.GetMapping(ComposeYamlHelper.GetValue(composeRoot, "networks"))
                ?? [];
            if (networkGroups.Count != 0)
            {
                var networks = new Dictionary<object, object>();

                foreach (var netGroup in networkGroups)
                {
                    var networkKey = FindExistingKey(existingNetworks, netGroup.Title) ?? netGroup.Title;
                    existingNetworks.TryGetValue(networkKey, out object? existingNetworkDefinition);
                    networks[networkKey] = BuildNetworkDefinition(
                        netGroup,
                        containerNodes,
                        ComposeYamlHelper.GetMapping(existingNetworkDefinition));
                }

                composeRoot["networks"] = networks;
            }
            else
            {
                RemoveComposeKey(composeRoot, "networks");
            }

            if (volumeMap.Count > 0)
                composeRoot["volumes"] = volumeMap;
            else
                RemoveComposeKey(composeRoot, "volumes");

            needsSourcePathCheck = unresolvedPath;
            return ComposeYamlHelper.SerializeObject(composeRoot);
        }

        // --- 헬퍼 메서드들 ---
        private static Dictionary<NodeViewModel, Dictionary<object, object>> ReadServiceDefinitions(
            SheetViewModel sheet, Dictionary<object, object> composeRoot)
        {
            var definitions = new Dictionary<NodeViewModel, Dictionary<object, object>>();
            var missingImages = new List<string>();
            foreach (NodeViewModel node in sheet.Nodes.Where(node => node.Type == NodeType.Container))
            {
                var service = ComposeYamlHelper.ToMutableServiceMap(node.ComposeRawServiceYaml);
                bool hasBuild = HasDefinition(ComposeYamlHelper.GetValue(service, "build"));
                bool hasExtends = HasDefinition(ComposeYamlHelper.GetValue(service, "extends"));
                string? originalImage = ComposeYamlHelper.GetValue(service, "image") as string;
                string image = node.ImageName.Trim();

                if (image.Length == 0)
                    RemoveComposeKey(service, "image");
                else if (!(hasBuild && image.StartsWith("build:", StringComparison.OrdinalIgnoreCase)) &&
                         !(image == "unknown-image" && string.IsNullOrWhiteSpace(originalImage) &&
                           !string.IsNullOrWhiteSpace(node.ComposeRawServiceYaml)))
                    ComposeYamlHelper.SetValue(service, "image", image);

                if (!hasBuild && !hasExtends &&
                    string.IsNullOrWhiteSpace(ComposeYamlHelper.GetValue(service, "image") as string))
                    missingImages.Add(string.IsNullOrWhiteSpace(node.Name) ? node.ComposeServiceName : node.Name);
                definitions.Add(node, service);
            }

            if (definitions.Count == 0 &&
                ComposeYamlHelper.GetValue(composeRoot, "include") is not ICollection<object> { Count: > 0 })
                throw new InvalidOperationException("내보낼 Compose 서비스가 없습니다.");
            if (missingImages.Count > 0)
                throw new InvalidOperationException("다음 서비스의 이미지가 비어 있습니다.\n" +
                    string.Join("\n", missingImages.Select(name => string.IsNullOrWhiteSpace(name) ? "• 이름 없는 서비스" : $"• {name}")));
            return definitions;
        }

        private static bool HasDefinition(object? value) =>
            value is Dictionary<object, object> || value is string text && !string.IsNullOrWhiteSpace(text);

        private static void WriteContainerFields(Dictionary<object, object> service, NodeViewModel node)
        {
            if (ComposeYamlHelper.HasKey(service, "container_name") && !string.IsNullOrWhiteSpace(node.Name))
                ComposeYamlHelper.SetValue(service, "container_name", node.Name);

            object? originalCommand = ComposeYamlHelper.GetValue(service, "command");
            // 이전 버전에서 문자열 따옴표가 사라져 저장된 명령 배열도 문자열로 복원합니다.
            bool legacyArguments = originalCommand is List<object> arguments && arguments.Any(item => item is not string);
            if (legacyArguments || !string.Equals(node.ContainerCommand,
                    ComposeYamlHelper.ReadContainerCommand(originalCommand), StringComparison.Ordinal))
            {
                ComposeYamlHelper.SetValue(service, "command", DockerApiService.ParseCommandArguments(node.ContainerCommand));
            }

            if (node.ContainerTty != ComposeYamlHelper.ReadContainerTty(service))
                ComposeYamlHelper.SetValue(service, "tty", node.ContainerTty);
        }

        private static void WriteServiceRestartPolicy(Dictionary<object, object> service, string? policy)
        {
            string original = ComposeYamlHelper.GetValue(service, "restart")?.ToString() ?? "no";
            string current = string.IsNullOrWhiteSpace(policy) ? "no" : policy;
            if (string.Equals(original, current, StringComparison.Ordinal))
                return;
            if (current == "no")
                RemoveComposeKey(service, "restart");
            else
                ComposeYamlHelper.SetValue(service, "restart", current);
        }

        private static void WriteServicePorts(Dictionary<object, object> service, IReadOnlyList<string>? ports)
        {
            object? original = ComposeYamlHelper.GetValue(service, "ports");
            IReadOnlyList<string> current = ports ?? [];
            if (current.SequenceEqual(ComposeYamlHelper.ToPortBindingList(original), StringComparer.Ordinal))
                return;
            if (current.Count == 0)
            {
                RemoveComposeKey(service, "ports");
                return;
            }

            // 편집 후에도 남은 포트의 long syntax 설정을 보존합니다.
            var originalEntries = original as List<object> ?? [];
            var originalByPort = originalEntries.Where(entry => entry != null)
                .Select(entry => (Entry: entry, Port: ComposeYamlHelper.ToPortBindingList(entry).FirstOrDefault()))
                .Where(item => item.Port != null)
                .GroupBy(item => item.Port!, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => new Queue<object>(group.Select(item => item.Entry)),
                    StringComparer.Ordinal);
            ComposeYamlHelper.SetValue(service, "ports", current.Select(port =>
                originalByPort.TryGetValue(port, out Queue<object>? matches) && matches.TryDequeue(out object? entry)
                    ? entry
                    : port).ToList());
        }

        private static bool IsRelativeComposePath(string path) =>
            !string.IsNullOrWhiteSpace(path) &&
            !Path.IsPathRooted(path) &&
            !path.StartsWith('~') &&
            !path.Contains("://", StringComparison.Ordinal) &&
            !path.StartsWith("git@", StringComparison.Ordinal) &&
            !path.StartsWith("service:", StringComparison.Ordinal);

        private static bool RebaseServiceFiles(Dictionary<object, object> service, Func<string, string> rebase,
            Dictionary<object, object> root, string sourceDirectory,
            Dictionary<string, Dictionary<object, object>?> inheritedFiles)
        {
            object? build = ComposeYamlHelper.GetValue(service, "build");
            var buildMap = ComposeYamlHelper.GetMapping(build);
            bool unresolvedBuildContext = false;
            if (build is string)
                RebasePathField(service, "build", rebase);
            else if (ComposeYamlHelper.GetValue(buildMap, "context") is string { Length: > 0 })
                RebasePathField(buildMap!, "context", rebase);
            else if (buildMap != null || ComposeYamlHelper.HasKey(service, "extends"))
            {
                string originalContext = rebase(".");
                if (originalContext != ".")
                {
                    BuildContext context = FindBuildContext(service, root, sourceDirectory, inheritedFiles);
                    unresolvedBuildContext = context == BuildContext.Unresolved;
                    if (context == BuildContext.Default)
                    {
                        buildMap ??= [];
                        ComposeYamlHelper.SetValue(buildMap, "context", originalContext);
                        ComposeYamlHelper.SetValue(service, "build", buildMap);
                    }
                }
            }

            if (ComposeYamlHelper.GetValue(service, "extends") is Dictionary<object, object> extends)
                RebasePathField(extends, "file", rebase);
            foreach (string key in new[] { "env_file", "label_file" })
            {
                if (ComposeYamlHelper.GetValue(service, key) is List<object> list)
                {
                    for (int i = 0; i < list.Count; i++)
                    {
                        if (list[i] is string path)
                            list[i] = rebase(path);
                        else if (list[i] is Dictionary<object, object> entry)
                            RebasePathField(entry, "path", rebase);
                    }
                }
                else
                {
                    RebasePathField(service, key, rebase);
                }
            }

            return unresolvedBuildContext;
        }

        private enum BuildContext { NoBuild, Default, Explicit, Unresolved }

        private static BuildContext FindBuildContext(Dictionary<object, object> service,
            Dictionary<object, object> root, string directory,
            Dictionary<string, Dictionary<object, object>?> inheritedFiles)
        {
            var visited = new HashSet<Dictionary<object, object>>();
            bool hasBuild = false;
            while (visited.Add(service))
            {
                object? build = ComposeYamlHelper.GetValue(service, "build");
                var buildMap = ComposeYamlHelper.GetMapping(build);
                if (build is string { Length: > 0 } ||
                    ComposeYamlHelper.GetValue(buildMap, "context") is string { Length: > 0 })
                    return BuildContext.Explicit;
                hasBuild |= buildMap != null;

                object? extends = ComposeYamlHelper.GetValue(service, "extends");
                if (extends == null)
                    return hasBuild ? BuildContext.Default : BuildContext.NoBuild;

                var extendsMap = ComposeYamlHelper.GetMapping(extends);
                string? serviceName = extends as string ?? ComposeYamlHelper.GetValue(extendsMap, "service") as string;
                if (string.IsNullOrWhiteSpace(serviceName) || serviceName.Contains('$'))
                    return BuildContext.Unresolved;

                if (ComposeYamlHelper.GetValue(extendsMap, "file") is string { Length: > 0 } file)
                {
                    if (file.Contains('$') || file.Contains("://", StringComparison.Ordinal) || file.StartsWith('~'))
                        return BuildContext.Unresolved;

                    try
                    {
                        string path = Path.GetFullPath(file, directory);
                        if (!inheritedFiles.TryGetValue(path, out var fileRoot))
                        {
                            fileRoot = ComposeYamlHelper.ParseMapping(File.ReadAllText(path));
                            inheritedFiles[path] = fileRoot;
                        }
                        if (fileRoot == null)
                            return BuildContext.Unresolved;
                        directory = Path.GetDirectoryName(path)!;
                        root = fileRoot;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
                    {
                        return BuildContext.Unresolved;
                    }
                }

                var inheritedService = ComposeYamlHelper.GetServiceMap(root, serviceName);
                if (inheritedService == null)
                    return BuildContext.Unresolved;
                service = inheritedService;
            }
            return BuildContext.Unresolved;
        }

        private static void RebasePathField(Dictionary<object, object> map, string key, Func<string, string> rebase)
        {
            if (ComposeYamlHelper.GetValue(map, key) is string path)
                ComposeYamlHelper.SetValue(map, key, rebase(path));
        }

        private static void RebaseIncludes(List<object> includes, Func<string, string> rebase)
        {
            for (int index = 0; index < includes.Count; index++)
            {
                if (includes[index] is string path)
                    includes[index] = rebase(path);
                else if (includes[index] is Dictionary<object, object> include)
                {
                    foreach (string key in new[] { "path", "project_directory", "env_file" })
                    {
                        if (ComposeYamlHelper.GetValue(include, key) is List<object> paths)
                        {
                            for (int pathIndex = 0; pathIndex < paths.Count; pathIndex++)
                                if (paths[pathIndex] is string includePath)
                                    paths[pathIndex] = rebase(includePath);
                        }
                        else
                        {
                            RebasePathField(include, key, rebase);
                        }
                    }
                }
            }
        }

        private static Dictionary<NodeViewModel, List<NodeViewModel>> BuildServiceDependencies(
            SheetViewModel sheet, List<NodeViewModel> containers, List<string> skippedDependencies)
        {
            var dependencies = containers.ToDictionary(node => node, _ => new List<NodeViewModel>());
            var visited = new HashSet<NodeViewModel>();
            var visiting = new HashSet<NodeViewModel>();
            foreach (NodeViewModel node in containers)
                Visit(node);
            return dependencies;

            void Visit(NodeViewModel source)
            {
                if (!visited.Add(source))
                    return;
                visiting.Add(source);
                foreach (NodeViewModel target in DockerGroupConnections.DependencyTargets(sheet, source))
                {
                    if (!dependencies.ContainsKey(target))
                        continue;
                    if (visiting.Contains(target))
                    {
                        skippedDependencies.Add($"{source.Name} → {target.Name}");
                        continue;
                    }
                    dependencies[source].Add(target);
                    Visit(target);
                }
                visiting.Remove(source);
            }
        }

        private static void WriteServiceDependencies(
            Dictionary<object, object> service, List<NodeViewModel> targets, Dictionary<string, string> serviceNames,
            HashSet<string> localServiceNames, bool hasIncludes)
        {
            object? originalValue = ComposeYamlHelper.GetValue(service, "depends_on");
            var original = ComposeYamlHelper.GetMapping(originalValue);
            RemoveComposeKey(service, "depends_on");

            if (original != null)
            {
                // Targets from include files and optional missing services have no diagram connector.
                var dependencies = original.Where(entry => entry.Key is string name && !localServiceNames.Contains(name) &&
                    (hasIncludes || IsOptionalDependency(entry.Value))).ToDictionary(entry => entry.Key, entry => entry.Value);
                foreach (NodeViewModel target in targets)
                {
                    string name = serviceNames[target.Id];
                    object? originalSettings = ComposeYamlHelper.GetValue(original, target.ComposeServiceName)
                        ?? ComposeYamlHelper.GetValue(original, name);
                    dependencies[name] = originalSettings ??
                        new Dictionary<object, object> { ["condition"] = "service_started" };
                }
                if (dependencies.Count > 0)
                    ComposeYamlHelper.SetValue(service, "depends_on", dependencies);
            }
            else
            {
                var dependencies = targets.Select(target => serviceNames[target.Id])
                    .Concat(hasIncludes
                        ? ComposeYamlHelper.ToListOrMappingKeys(originalValue).Where(name => !localServiceNames.Contains(name))
                        : [])
                    .Distinct(StringComparer.Ordinal)
                    .ToList();
                if (dependencies.Count > 0)
                    ComposeYamlHelper.SetValue(service, "depends_on", dependencies);
            }
        }

        private static bool IsOptionalDependency(object? settings) =>
            bool.TryParse(ComposeYamlHelper.GetValue(ComposeYamlHelper.GetMapping(settings), "required")?.ToString(),
                out bool required) && !required;

        /// <summary>
        /// 도커 컴포즈의 서비스 이름 규칙에 맞게 특수문자를 언더바(_)로 치환합니다.
        /// </summary>
        private static string SanitizeServiceName(string rawName)
        {
            if (string.IsNullOrWhiteSpace(rawName)) return "service";
            string s = rawName.ToLowerInvariant();
            s = InvalidServiceNameCharacterRegex().Replace(s, "_");
            s = s.Trim('_');
            return string.IsNullOrEmpty(s) ? "service" : s;
        }

        /// <summary>
        /// 중복된 서비스 이름이 있을 경우 뒤에 숫자를 붙여 고유한 이름으로 만듭니다.
        /// </summary>
        private static string EnsureUniqueName(string name, HashSet<string> usedNames)
        {
            if (!usedNames.Contains(name)) return name;
            int count = 1;
            while (usedNames.Contains($"{name}_{count}")) count++;
            return $"{name}_{count}";
        }

        /// <summary>
        /// 주어진 문자열이 유효한 형태의 IPv4 주소인지 검사합니다.
        /// </summary>
        private static bool IsValidIp(string? ip) => !string.IsNullOrWhiteSpace(ip) && ip.Count(c => c == '.') == 3;

        private static object? FindExistingKey(Dictionary<object, object> map, string key)
        {
            return map.Keys.FirstOrDefault(existingKey =>
                string.Equals(existingKey?.ToString(), key, StringComparison.Ordinal));
        }

        private static Dictionary<object, object> BuildNetworkDefinition(
            GroupViewModel netGroup,
            List<NodeViewModel> containerNodes,
            Dictionary<object, object>? existingDefinition)
        {
            var netObj = ComposeYamlHelper.ParseMapping(netGroup.ComposeRawNetworkYaml)
                         ?? (existingDefinition != null
                             ? new Dictionary<object, object>(existingDefinition)
                             : []);

            if (netGroup.External)
            {
                netObj.Clear();
                netObj["external"] = true;
                if (!string.IsNullOrWhiteSpace(netGroup.ComposeNetworkName))
                    netObj["name"] = netGroup.ComposeNetworkName;
                return netObj;
            }

            RemoveComposeKey(netObj, "external");

            netObj["driver"] = string.IsNullOrWhiteSpace(netGroup.Driver) ? "bridge" : netGroup.Driver;
            SetBoolValue(netObj, "internal", netGroup.Internal);
            SetBoolValue(netObj, "attachable", netGroup.Attachable);
            SetBoolValue(netObj, "enable_ipv6", netGroup.EnableIPv6);
            SetStringValue(netObj, "name", netGroup.ComposeNetworkName);
            SetDictionaryValue(netObj, "labels", netGroup.Labels);
            SetDictionaryValue(netObj, "driver_opts", netGroup.DriverOptions);

            string? generatedSubnet = GetSubnetIfRequired(netGroup, containerNodes);
            string? subnet = string.IsNullOrWhiteSpace(netGroup.Subnet) ? generatedSubnet : netGroup.Subnet;

            if (!string.IsNullOrWhiteSpace(subnet) ||
                !string.IsNullOrWhiteSpace(netGroup.Gateway) ||
                !string.IsNullOrWhiteSpace(netGroup.IpRange) ||
                netGroup.AuxAddresses.Count > 0)
            {
                var ipam = ComposeYamlHelper.GetMapping(ComposeYamlHelper.GetValue(netObj, "ipam")) != null
                    ? new Dictionary<object, object>(ComposeYamlHelper.GetMapping(ComposeYamlHelper.GetValue(netObj, "ipam"))!)
                    : [];

                var configList = ToMutableConfigList(ComposeYamlHelper.GetValue(ipam, "config"));
                var firstConfig = configList.Count > 0 && ComposeYamlHelper.GetMapping(configList[0]) != null
                    ? new Dictionary<object, object>(ComposeYamlHelper.GetMapping(configList[0])!)
                    : [];

                SetStringValue(firstConfig, "subnet", subnet);
                SetStringValue(firstConfig, "gateway", netGroup.Gateway);
                SetStringValue(firstConfig, "ip_range", netGroup.IpRange);
                SetDictionaryValue(firstConfig, "aux_addresses", netGroup.AuxAddresses);

                if (configList.Count == 0) configList.Add(firstConfig);
                else configList[0] = firstConfig;

                ipam["config"] = configList;
                netObj["ipam"] = ipam;
            }

            return netObj;
        }

        private static List<object> ToMutableConfigList(object? configValue)
        {
            if (configValue is IEnumerable<object> objectEnumerable)
                return objectEnumerable.ToList();

            if (configValue is System.Collections.IEnumerable enumerable)
                return enumerable.Cast<object>().ToList();

            return [];
        }

        private static void SetBoolValue(Dictionary<object, object> map, string key, bool value)
        {
            if (value) map[key] = true;
            else RemoveComposeKey(map, key);
        }

        private static void SetStringValue(Dictionary<object, object> map, string key, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value)) map[key] = value;
            else RemoveComposeKey(map, key);
        }

        private static void SetDictionaryValue(Dictionary<object, object> map, string key, Dictionary<string, string> value)
        {
            if (value.Count > 0)
                map[key] = new Dictionary<object, object>(value.ToDictionary(kv => (object)kv.Key, kv => (object)kv.Value));
            else
                RemoveComposeKey(map, key);
        }

        private static Dictionary<object, object> BuildVolumeDefinition(NodeViewModel volumeNode, Dictionary<object, object>? existingDefinition)
        {
            var volObj = ComposeYamlHelper.ParseMapping(volumeNode.ComposeRawVolumeYaml)
                         ?? (existingDefinition != null
                             ? new Dictionary<object, object>(existingDefinition)
                             : []);

            if (volumeNode.VolumeExternal)
            {
                volObj["external"] = true;
                if (!string.IsNullOrWhiteSpace(volumeNode.DockerVolumeName) &&
                    !string.Equals(volumeNode.DockerVolumeName, volumeNode.Name, StringComparison.Ordinal))
                {
                    volObj["name"] = volumeNode.DockerVolumeName;
                }
                else
                {
                    RemoveComposeKey(volObj, "name");
                }
                return volObj;
            }

            RemoveComposeKey(volObj, "external");
            SetStringValue(volObj, "name",
                !string.IsNullOrWhiteSpace(volumeNode.DockerVolumeName) &&
                !string.Equals(volumeNode.DockerVolumeName, volumeNode.Name, StringComparison.Ordinal)
                    ? volumeNode.DockerVolumeName
                    : string.Empty);
            SetStringValue(volObj, "driver", volumeNode.Driver == "-" ? string.Empty : volumeNode.Driver);
            SetDictionaryValue(volObj, "labels", volumeNode.VolumeLabels);
            SetDictionaryValue(volObj, "driver_opts", volumeNode.VolumeDriverOptions);

            return volObj;
        }

        private static void RemoveComposeKey(Dictionary<object, object> map, string key)
        {
            var existingKey = FindExistingKey(map, key);
            if (existingKey != null) map.Remove(existingKey);
        }

        private static object BuildComposeMountDefinition(ContainerMountSpec mount, Func<string, string> rebase)
        {
            if (mount.Kind == MountKind.Bind)
            {
                mount = mount.Clone();
                mount.Source = rebase(mount.Source);
            }
            bool requiresLongSyntax = mount.Kind == MountKind.Tmpfs ||
                                      (mount.Kind == MountKind.Volume && mount.VolumeNoCopy) ||
                                      (mount.Kind == MountKind.Bind &&
                                       !string.Equals(mount.BindPropagation, "rprivate", StringComparison.OrdinalIgnoreCase));
            if (!requiresLongSyntax)
                return mount.ToLegacyString();

            var result = new Dictionary<object, object>
            {
                ["type"] = mount.Kind.ToString().ToLowerInvariant(),
                ["target"] = mount.Target
            };
            if (!string.IsNullOrWhiteSpace(mount.Source)) result["source"] = mount.Source;
            if (mount.ReadOnly) result["read_only"] = true;

            if (mount.Kind == MountKind.Bind)
            {
                result["bind"] = new Dictionary<object, object>
                {
                    ["propagation"] = mount.BindPropagation
                };
            }
            else if (mount.Kind == MountKind.Volume)
            {
                result["volume"] = new Dictionary<object, object>
                {
                    ["nocopy"] = mount.VolumeNoCopy
                };
            }
            else
            {
                var options = new Dictionary<object, object>
                {
                    ["mode"] = Convert.ToString(mount.TmpfsMode, 8)
                };
                if (mount.TmpfsSizeBytes > 0) options["size"] = mount.TmpfsSizeBytes;
                result["tmpfs"] = options;
            }
            return result;
        }

        private static void WriteServiceEnvironment(Dictionary<object, object> service, List<string>? environment)
        {
            List<string> current = environment ?? [];
            object? original = ComposeYamlHelper.GetValue(service, "environment");
            if (current.SequenceEqual(ComposeYamlHelper.ToEnvironmentList(original), StringComparer.Ordinal))
                return;

            RemoveComposeKey(service, "environment");
            if (current.Count > 0)
                service["environment"] = current;
        }

        private static void WriteServiceNetworks(Dictionary<object, object> service, List<NetworkInfo> connectedNetworks,
            string networkMode)
        {
            var original = ComposeYamlHelper.GetMapping(ComposeYamlHelper.GetValue(service, "networks"));
            RemoveComposeKey(service, "networks");
            if (connectedNetworks.Count == 0)
            {
                if (!string.IsNullOrWhiteSpace(networkMode) &&
                    (ComposeYamlHelper.HasKey(service, "network_mode") || DockerNetworkSafety.DisallowsEndpointOptions(networkMode) ||
                     networkMode.StartsWith("container:", StringComparison.Ordinal) || networkMode.StartsWith("service:", StringComparison.Ordinal)))
                    ComposeYamlHelper.SetValue(service, "network_mode", networkMode);
                return;
            }
            if (!string.IsNullOrWhiteSpace(networkMode) && !networkMode.StartsWith("container:", StringComparison.Ordinal))
                RemoveComposeKey(service, "network_mode");
            if (!string.IsNullOrWhiteSpace(ComposeYamlHelper.GetValue(service, "network_mode")?.ToString()))
                return;

            var networks = new Dictionary<object, object>();
            bool hasEndpointOptions = false;
            foreach (NetworkInfo network in connectedNetworks)
            {
                var existing = ComposeYamlHelper.GetMapping(ComposeYamlHelper.GetValue(original, network.Name));
                var endpoint = existing == null ? [] : new Dictionary<object, object>(existing);
                ContainerNetworkOptions? options = network.Options;
                SetStringValue(endpoint, "ipv4_address", options != null && IsValidIp(options.StaticIPv4)
                    ? options.StaticIPv4 : string.Empty);
                SetStringValue(endpoint, "ipv6_address", options?.StaticIPv6 ?? string.Empty);
                RemoveComposeKey(endpoint, "aliases");
                if (options?.Aliases.Count > 0)
                    endpoint["aliases"] = options.Aliases;
                SetDictionaryValue(endpoint, "driver_opts", options?.DriverOptions ?? []);

                networks[network.Name] = endpoint;
                hasEndpointOptions |= endpoint.Count > 0;
            }

            service["networks"] = hasEndpointOptions ? networks : networks.Keys.ToList();
        }

        private sealed record NetworkInfo(string Name, ContainerNetworkOptions? Options);

        /// <summary>
        /// 특정 컨테이너가 속해있는 네트워크 그룹 목록과 각각의 할당된 IP를 찾아 반환합니다.
        /// </summary>
        private static List<NetworkInfo> GetConnectedNetworks(NodeViewModel container, SheetViewModel sheet)
        {
            var list = new List<NetworkInfo>();
            var networkGroups = sheet.Groups.Where(g => g.Type == GroupType.Network);

            foreach (var group in networkGroups)
            {
                if (group.ContainedNodes.Contains(container))
                {
                    list.Add(new NetworkInfo(group.Title, container.GetNetworkOptions(group)));
                }
            }
            return list;
        }

        /// <summary>
        /// 특정 네트워크 안에 정적 IP를 가진 컨테이너가 있다면, 해당 IP를 분석하여 자동으로 서브넷(Subnet) 대역을 계산해 반환합니다.
        /// </summary>
        private static string? GetSubnetIfRequired(GroupViewModel group, List<NodeViewModel> containers)
        {
            foreach (var container in containers)
            {
                var options = container.GetNetworkOptions(group);
                if (options != null && IsValidIp(options.StaticIPv4))
                {
                    var parts = options.StaticIPv4.Split('.');
                    if (parts.Length == 4) return $"{parts[0]}.{parts[1]}.{parts[2]}.0/24";
                }
            }
            return null;
        }

        [GeneratedRegex("[^a-z0-9_]")]
        private static partial Regex InvalidServiceNameCharacterRegex();

        [GeneratedRegex("[^a-zA-Z0-9_]")]
        private static partial Regex InvalidEnvironmentNameCharacterRegex();
    }
}
