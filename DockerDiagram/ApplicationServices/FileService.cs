using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using System.Threading.Tasks;
using DockerDiagram.Common;
using DockerDiagram.Contracts;
using DockerDiagram.Diagram;
using DockerDiagram.Infrastructure;
using DockerDiagram.Models;
using DockerDiagram.ViewModels;

namespace DockerDiagram.ApplicationServices
{
    public readonly record struct DiagramSaveResult(bool Success, string? ErrorMessage)
    {
        public bool HasConflict { get; private init; }
        internal string? FileHash { get; init; }
        public static DiagramSaveResult Succeeded() => new(true, null);
        public static DiagramSaveResult Failed(string errorMessage) => new(false, errorMessage);
        internal static DiagramSaveResult Conflict() =>
            Failed("파일이 다른 곳에서 변경되었거나 삭제되었습니다. 작업을 보존하려면 다른 이름으로 저장해 주세요.")
            with { HasConflict = true };

        public string GetUserMessage(string path)
        {
            string detail = string.IsNullOrWhiteSpace(ErrorMessage)
                ? "알 수 없는 저장 오류가 발생했습니다."
                : ErrorMessage;

            return $"파일을 저장하지 못했습니다.\n경로: {path}\n원인: {detail}";
        }
    }

    internal sealed record DiagramFileBaseline(string Path, string? Hash)
    {
        internal bool MatchesPath(string path) => string.Equals(Path, path, StringComparison.OrdinalIgnoreCase);
    }

    public readonly record struct DiagramRecoverySaveResult(
        DiagramSaveResult SaveResult,
        string? RecoveryPath);

    public sealed record DiagramRecoveryCandidate(
        string RecoveryPath,
        DateTime CapturedAtUtc,
        string OriginalFilePath);

    /// <summary>
    /// 다이어그램(Sheet)의 상태를 파일(.vdm)로 저장하거나 반대로 불러오는(Load) 정적 서비스 클래스입니다.
    /// 저장된 SSH 시트는 원격 프로필의 미연결 상태로 불러옵니다.
    /// </summary>
    public static class FileService
    {
        private static readonly ConcurrentDictionary<string, object> SaveLocks =
            new(StringComparer.OrdinalIgnoreCase);
        private static readonly string RecoveryDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DockerDiagram",
            "Recovery");
        private static string SessionRecoveryDirectory => Path.Combine(RecoveryDirectory, "Sessions");
        private static readonly DateTime EditorProcessStartedAtUtc = GetEditorProcessStartTime();
        private static readonly JsonSerializerOptions IndentedJsonOptions = new()
        {
            WriteIndented = true
        };

        private static readonly JsonSerializerOptions PortablePayloadOptions = new()
        {
            AllowDuplicateProperties = false,
            TypeInfoResolver = new DefaultJsonTypeInfoResolver
            {
                Modifiers =
                {
                    type =>
                    {
                        foreach (JsonPropertyInfo property in type.Properties)
                        {
                            if (property.PropertyType == typeof(long) || property.PropertyType == typeof(ulong))
                                property.NumberHandling = JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString;
                        }
                    }
                }
            }
        };

        public static string MakeSafeFileName(string value, string fallbackName)
        {
            foreach (var invalidChar in Path.GetInvalidFileNameChars())
            {
                value = value.Replace(invalidChar, '_');
            }

            return string.IsNullOrWhiteSpace(value) ? fallbackName : value;
        }

        /// <summary>
        /// 사용자에게 다이얼로그를 띄워 파일 경로를 지정받은 뒤, 현재 화면의 다이어그램을 파일로 저장합니다.
        /// </summary>
        public static string? SaveDiagramAs(MainViewModel mainVm, IDialogService dialogService)
            => SaveDiagramAsCoreAsync(mainVm, dialogService, background: false).GetAwaiter().GetResult();

        internal static Task<string?> SaveDiagramAsAsync(MainViewModel mainVm, IDialogService dialogService)
            => SaveDiagramAsCoreAsync(mainVm, dialogService, background: true);

        private static async Task<string?> SaveDiagramAsCoreAsync(
            MainViewModel mainVm, IDialogService dialogService, bool background)
        {
            string defaultFileName = !string.IsNullOrEmpty(mainVm.CurrentFilePath)
                ? Path.GetFileName(mainVm.CurrentFilePath)
                : "MyDockerLayout";

            string? selectedFileName = dialogService.ShowSaveFileDialog(
                "Docker Diagram (*.vdm)|*.vdm",
                ".vdm",
                defaultFileName,
                "Save Diagram As");

            if (string.IsNullOrEmpty(selectedFileName))
                return null;

            DiagramSaveResult result = await SaveProjectAsync(mainVm, selectedFileName, background, saveAs: true);
            if (result.Success)
            {
                dialogService.ShowInfo($"저장되었습니다.\n{selectedFileName}", "완료");
                return selectedFileName;
            }

            dialogService.ShowError(result.GetUserMessage(selectedFileName), "저장 실패");
            return null;
        }

        /// <summary>
        /// 다이얼로그 없이 기존에 저장된 경로에 즉시 덮어쓰기 저장을 수행합니다. (빠른 저장)
        /// </summary>
        public static DiagramSaveResult QuickSaveWithResult(MainViewModel mainVm, string path)
            => SaveProjectAsync(mainVm, path, background: false).GetAwaiter().GetResult();

        internal static Task<DiagramSaveResult> QuickSaveWithResultAsync(MainViewModel mainVm, string path, bool rememberPath = true)
            => SaveProjectAsync(mainVm, path, background: true, rememberPath: rememberPath);

        internal static async Task<DiagramSaveResult> ExportPortableProjectAsync(
            MainViewModel mainVm, string path, string password)
        {
            try
            {
                DiagramFile snapshot = CreateSaveSnapshot(mainVm, portable: true);
                PreparePortableProject(snapshot);
                return await Task.Run(() =>
                {
                    string fullPath = Path.GetFullPath(path);
                    if (!fullPath.EndsWith(".vdm.json", StringComparison.OrdinalIgnoreCase))
                        return DiagramSaveResult.Failed("내보내기 파일의 확장자는 .vdm.json이어야 합니다.");
                    string? baseline = ReadFileHash(fullPath);
                    ValidatePortableProject(snapshot);
                    byte[] payload = JsonSerializer.SerializeToUtf8Bytes(snapshot, PortablePayloadOptions);
                    try
                    {
                        string encrypted = PortableProjectEncryption.Encrypt(payload, password);
                        return WithProjectWriteLock(fullPath, () =>
                            WriteFileAtomically(fullPath, encrypted, new DiagramFileBaseline(fullPath, baseline)));
                    }
                    finally
                    {
                        CryptographicOperations.ZeroMemory(payload);
                    }
                });
            }
            catch (Exception ex)
            {
                AppLog.Error("암호화 프로젝트 내보내기 실패", ex);
                return DiagramSaveResult.Failed(ex.Message);
            }
        }

        internal static Task<bool> ImportPortableProjectAsync(
            MainViewModel mainVm, string path, string password, IDialogService dialogService,
            long approvedModificationVersion) =>
            LoadDiagramCoreAsync(mainVm, path, dialogService, approvedModificationVersion, restoreRecovery: false, password);

        private static async Task<DiagramFile> ReadPortableProjectAsync(string path, string password)
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.Asynchronous);
            long length = stream.Length;
            if (length <= 0 || length > PortableProjectEncryption.MaximumFileBytes)
                throw new InvalidDataException("암호화 프로젝트 파일 크기가 지원 범위를 벗어났습니다.");

            byte[] encrypted = new byte[(int)length];
            await stream.ReadExactlyAsync(encrypted).ConfigureAwait(false);
            if (stream.ReadByte() != -1)
                throw new InvalidDataException("파일을 읽는 동안 크기가 변경되었습니다.");

            return await Task.Run(() =>
            {
                byte[] payload = PortableProjectEncryption.Decrypt(encrypted, password);
                try
                {
                    DiagramFile project = DeserializeDiagram(new UTF8Encoding(false, true).GetString(payload), portable: true);
                    ValidatePortableProject(project);
                    PreparePortableProject(project);
                    return project;
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(payload);
                }
            }).ConfigureAwait(false);
        }

        public static async Task<DiagramRecoverySaveResult> SaveRecoverySnapshotAsync(
            MainViewModel mainVm,
            CancellationToken cancellationToken = default)
        {
            try
            {
                SheetManagerViewModel manager = mainVm.SheetManager;
                var revision = new DiagramEditRevision(manager.EditSessionId, manager.ModificationVersion);
                DiagramFile snapshot = CreateSaveSnapshot(mainVm);
                snapshot.EditRevision = revision;
                snapshot.RecoveredRevisions = CopyRecoveredRevisions(manager.RecoveredRevisions);
                string originalFilePath = string.IsNullOrWhiteSpace(mainVm.CurrentFilePath)
                    ? string.Empty
                    : Path.GetFullPath(mainVm.CurrentFilePath);
                DiagramFileBaseline? baseline = manager.FileBaseline;
                snapshot.Recovery = new DiagramRecoveryMetadata
                {
                    CapturedAtUtc = DateTime.UtcNow,
                    OriginalFilePath = originalFilePath,
                    OriginalFileHash = baseline?.MatchesPath(originalFilePath) == true ? baseline.Hash : null,
                    EditorProcessId = Environment.ProcessId,
                    EditorProcessStartedAtUtc = EditorProcessStartedAtUtc
                };

                string recoveryDirectory = SessionRecoveryDirectory;
                string recoveryPath = Path.Combine(recoveryDirectory, $"session-{revision.SessionId:N}.recovery.vdm");

                Directory.CreateDirectory(recoveryDirectory);
                DiagramSaveResult result = await Task.Run(
                    () => PersistSnapshot(recoveryPath, snapshot),
                    cancellationToken);
                return new DiagramRecoverySaveResult(
                    result,
                    result.Success ? recoveryPath : null);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return new DiagramRecoverySaveResult(
                    DiagramSaveResult.Failed("복구 저장이 취소되었습니다."),
                    null);
            }
            catch (Exception ex)
            {
                AppLog.Error("프로젝트 복구 스냅샷 저장 실패", ex);
                return new DiagramRecoverySaveResult(
                    DiagramSaveResult.Failed(ex.Message),
                    null);
            }
        }

        public static IReadOnlyList<DiagramRecoveryCandidate> GetRecoveryCandidates()
        {
            string[] recoveryFiles;
            try
            {
                if (!Directory.Exists(RecoveryDirectory))
                    return [];

                recoveryFiles = Directory.GetFiles(
                    RecoveryDirectory,
                    "*.recovery.vdm",
                    SearchOption.TopDirectoryOnly);
                string sessionDirectory = SessionRecoveryDirectory;
                if (Directory.Exists(sessionDirectory))
                    recoveryFiles = [.. recoveryFiles, .. Directory.GetFiles(sessionDirectory, "*.recovery.vdm")];
            }
            catch (Exception ex)
            {
                AppLog.Warning("프로젝트 복구 폴더를 확인하지 못했습니다.", ex);
                return [];
            }

            var candidates = new List<(DiagramRecoveryCandidate Candidate, DiagramEditRevision? Revision, List<DiagramEditRevision>? History)>();
            foreach (string recoveryPath in recoveryFiles)
            {
                try
                {
                    DiagramFile fileData = DeserializeAndValidateDiagram(
                        File.ReadAllText(recoveryPath));
                    DiagramRecoveryMetadata? metadata = fileData.Recovery;
                    if (metadata == null || IsRecoveryEditorRunning(metadata))
                        continue;

                    string originalPath = metadata.OriginalFilePath ?? string.Empty;
                    if (HasSavedRecoveryRevision(originalPath, fileData.EditRevision))
                    {
                        DeleteRecoveryFile(recoveryPath);
                        DeleteRecoveredRevisions(fileData.RecoveredRevisions ?? []);
                        continue;
                    }

                    candidates.Add((new DiagramRecoveryCandidate(recoveryPath, metadata.CapturedAtUtc, originalPath),
                        fileData.EditRevision, fileData.RecoveredRevisions));
                }
                catch (Exception ex)
                {
                    AppLog.Warning($"복구 파일 검사 실패: {recoveryPath}", ex);
                }
            }

            return candidates
                .Where(item => item.Revision == null || !candidates.Any(newer =>
                    newer.Candidate.CapturedAtUtc > item.Candidate.CapturedAtUtc &&
                    IncludesRevision(newer.History, item.Revision)))
                .Select(item => item.Candidate)
                .OrderByDescending(candidate => candidate.CapturedAtUtc)
                .ToList();
        }

        private static List<DiagramEditRevision>? CopyRecoveredRevisions(IReadOnlyList<DiagramEditRevision> history) =>
            history.Count == 0 ? null : [.. history];

        private static bool IncludesRevision(IEnumerable<DiagramEditRevision>? history, DiagramEditRevision revision) =>
            revision.SessionId != Guid.Empty && history?.Any(item =>
                item.SessionId == revision.SessionId && item.Revision >= revision.Revision) == true;

        private static List<DiagramEditRevision> GetRecoveredRevisions(DiagramFile file)
        {
            var history = file.RecoveredRevisions ?? [];
            return history.Concat(file.EditRevision == null ? [] : [file.EditRevision])
                .Where(item => item.SessionId != Guid.Empty && item.Revision >= 0)
                .GroupBy(item => item.SessionId)
                .Select(group => group.MaxBy(item => item.Revision)!)
                .ToList();
        }

        internal static void DeleteRecoveredRevisions(IReadOnlyList<DiagramEditRevision> history)
        {
            foreach (DiagramEditRevision revision in history)
            {
                if (revision.SessionId == Guid.Empty) continue;
                string path = Path.Combine(SessionRecoveryDirectory, $"session-{revision.SessionId:N}.recovery.vdm");
                object saveLock = SaveLocks.GetOrAdd(path, _ => new object());
                lock (saveLock)
                {
                    try
                    {
                        if (File.Exists(path) &&
                            DeserializeAndValidateDiagram(File.ReadAllText(path)).EditRevision is { } actual &&
                            actual.SessionId == revision.SessionId && actual.Revision <= revision.Revision)
                        {
                            File.Delete(path);
                        }
                    }
                    catch (Exception ex)
                    {
                        AppLog.Warning("이전 프로젝트 복구본 정리 실패", ex);
                    }
                }
            }
        }

        public static void DeleteRecoveryFile(string? recoveryPath)
        {
            if (!IsManagedRecoveryPath(recoveryPath))
                return;

            string fullPath = Path.GetFullPath(recoveryPath!);
            object saveLock = SaveLocks.GetOrAdd(fullPath, _ => new object());
            lock (saveLock)
            {
                try
                {
                    if (File.Exists(fullPath))
                        File.Delete(fullPath);

                }
                catch (Exception ex)
                {
                    AppLog.Warning($"복구 파일 삭제 실패: {fullPath}", ex);
                }
            }
        }

        internal static void DiscardRecoveryCandidate(string path)
        {
            if (!IsManagedRecoveryPath(path)) return;
            try
            {
                var file = DeserializeAndValidateDiagram(File.ReadAllText(path));
                DeleteRecoveredRevisions(file.RecoveredRevisions ?? []);
                DeleteRecoveryFile(path);
            }
            catch (Exception ex)
            {
                AppLog.Warning("프로젝트 복구본 폐기 실패", ex);
            }
        }

        public static void ClearLastFilePath()
        {
            try
            {
                Properties.Settings.Default.LastFilePath = string.Empty;
                Properties.Settings.Default.Save();
            }
            catch (Exception ex)
            {
                AppLog.Warning("최근 프로젝트 경로 초기화 실패", ex);
            }
        }

        private static DateTime GetEditorProcessStartTime()
        {
            using Process process = Process.GetCurrentProcess();
            return process.StartTime.ToUniversalTime();
        }

        private static bool IsRecoveryEditorRunning(DiagramRecoveryMetadata metadata)
        {
            if (metadata.EditorProcessId is not { } processId ||
                metadata.EditorProcessStartedAtUtc is not { } startedAt)
                return false;

            try
            {
                using Process process = Process.GetProcessById(processId);
                return !process.HasExited && process.StartTime.ToUniversalTime() == startedAt;
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                return false;
            }
            catch (System.ComponentModel.Win32Exception)
            {
                return true;
            }
        }

        private static bool HasSavedRecoveryRevision(string originalPath, DiagramEditRevision? recoveryRevision)
        {
            if (recoveryRevision == null || recoveryRevision.SessionId == Guid.Empty || !File.Exists(originalPath))
                return false;

            try
            {
                DiagramFile original = DeserializeAndValidateDiagram(File.ReadAllText(originalPath));
                ValidateConnectorEndpoints(original);
                return original.Recovery == null &&
                    (IncludesRevision(original.RecoveredRevisions, recoveryRevision) ||
                     (original.EditRevision is { } savedRevision &&
                      savedRevision.SessionId == recoveryRevision.SessionId && savedRevision.Revision >= recoveryRevision.Revision));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
            {
                return false;
            }
        }

        private static bool IsManagedRecoveryPath(string? recoveryPath)
        {
            if (string.IsNullOrWhiteSpace(recoveryPath))
                return false;

            string fullPath = Path.GetFullPath(recoveryPath);
            string? folder = Path.GetDirectoryName(fullPath);
            return fullPath.EndsWith(".recovery.vdm", StringComparison.OrdinalIgnoreCase) &&
                   (string.Equals(folder, RecoveryDirectory, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(folder, SessionRecoveryDirectory, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>
        /// 실제 데이터 매핑 및 JSON 직렬화를 수행하여 지정된 경로에 파일을 쓰는 내부(Internal) 메서드입니다.
        /// </summary>
        private static async Task<DiagramSaveResult> SaveProjectAsync(
            MainViewModel mainVm, string filePath, bool background, bool saveAs = false, bool rememberPath = true)
        {
            if (string.IsNullOrWhiteSpace(filePath))
                return DiagramSaveResult.Failed("저장 경로가 비어 있습니다.");

            try
            {
                string fullPath = Path.GetFullPath(filePath);
                SheetManagerViewModel manager = mainVm.SheetManager;
                DiagramFileBaseline? baseline = manager.FileBaseline;
                bool isCurrentFile = !string.IsNullOrWhiteSpace(mainVm.CurrentFilePath) &&
                    string.Equals(Path.GetFullPath(mainVm.CurrentFilePath), fullPath, StringComparison.OrdinalIgnoreCase);
                DiagramFileBaseline expected;
                if (baseline?.MatchesPath(fullPath) == true)
                {
                    expected = baseline;
                }
                else
                {
                    string? selectedHash = null;
                    if (saveAs && !isCurrentFile)
                        selectedHash = background ? await Task.Run(() => ReadFileHash(fullPath)) : ReadFileHash(fullPath);
                    expected = new DiagramFileBaseline(fullPath, selectedHash);
                }

                var revision = new DiagramEditRevision(manager.EditSessionId, manager.ModificationVersion);
                DiagramFile fileData = CreateSaveSnapshot(mainVm);
                fileData.EditRevision = revision;
                fileData.RecoveredRevisions = CopyRecoveredRevisions(manager.RecoveredRevisions);

                DiagramSaveResult PersistProject()
                {
                    DiagramSaveResult saveResult = PersistSnapshot(fullPath, fileData, expected);
                    if (saveResult.Success)
                    {
                        if (rememberPath)
                            SaveLastFilePath(fullPath);
                        DeleteRecoveredRevisions(fileData.RecoveredRevisions ?? []);
                    }
                    return saveResult;
                }

                DiagramSaveResult result = background ? await Task.Run(PersistProject) : PersistProject();
                if (result.Success && manager.EditSessionId == revision.SessionId)
                {
                    manager.FileBaseline = new DiagramFileBaseline(fullPath, result.FileHash);
                    manager.MarkSavedIfCurrent(revision.Revision);
                }
                return result;
            }
            catch (Exception ex)
            {
                AppLog.Error("다이어그램 저장 실패", ex);
                return DiagramSaveResult.Failed(ex.Message);
            }
        }

        private static DiagramFile CreateSaveSnapshot(MainViewModel mainVm, bool portable = false)
        {
            var fileData = new DiagramFile();
            var allSheets = mainVm.SheetManager.Workspaces
                .SelectMany(workspace => workspace.Sheets.Select(sheet => (workspace.Profile, Sheet: sheet)))
                .ToList();
            if (mainVm.ActiveSheet != null)
                fileData.ActiveSheetIndex = Math.Max(0, allSheets.FindIndex(item => ReferenceEquals(item.Sheet, mainVm.ActiveSheet)));

            foreach (var (workspaceProfile, sheet) in allSheets)
                fileData.Sheets.Add(CaptureSheetData(sheet, workspaceProfile, portable));
            return fileData;
        }

        internal static SheetData CaptureSheetData(SheetViewModel sheetVm, ConnectionProfile workspaceProfile, bool portable)
        {
            Func<string?, string> encode = portable ? value => value ?? string.Empty : UserDataProtection.Protect;
            var sheetData = new SheetData
            {
                Title = sheetVm.Title,
                Profile = workspaceProfile.CopyForRuntime(workspaceProfile.ProfileId, sheetVm.RuntimeKind),
                WorkspaceId = workspaceProfile.ProfileId,
                RuntimeKind = sheetVm.RuntimeKind,
                SynchronizationMetadataVersion = SheetData.CurrentSynchronizationMetadataVersion,
                SheetId = sheetVm.SheetId,
                SyncParticipation = sheetVm.SyncParticipation,
                SyncCondition = sheetVm.SyncCondition,
                DesiredRevision = sheetVm.DesiredRevision,
                AppliedRevision = sheetVm.AppliedRevision,
                LastSyncVerifiedAtUtc = sheetVm.LastSyncVerifiedAtUtc,
                HasEverApplied = sheetVm.HasEverApplied,
                ResourceBindings = sheetVm.ResourceBindings
                    .Select(binding => CloneResourceBinding(binding, encode))
                    .ToList(),
                SyncIssues = sheetVm.SyncIssues
                    .Select(issue => CloneSyncIssue(issue, encode))
                    .ToList(),
                OfflineChangedBindingIds = sheetVm.OfflineChangedBindingIds
                    .OrderBy(id => id, StringComparer.Ordinal)
                    .ToList(),
                MapWidth = sheetVm.MapWidth,
                MapHeight = sheetVm.MapHeight,
                Scale = sheetVm.Scale,
                HasViewportCenter = sheetVm.HasViewportCenter,
                ViewportCenterX = sheetVm.ViewportCenterX,
                ViewportCenterY = sheetVm.ViewportCenterY,
                ComposeRawYaml = encode(sheetVm.ComposeRawYaml),
                ComposeSourceDirectory = encode(sheetVm.ComposeSourceDirectory)
            };

            // 시트 안의 모든 노드 정보 수집
            foreach (var nodeVm in sheetVm.Nodes)
            {
                sheetData.Nodes.Add(new NodeData
                {
                    Id = nodeVm.Id,
                    DockerId = nodeVm.ContainerId,
                    Name = nodeVm.Name,
                    ImageName = nodeVm.ImageName,
                    ImageDigest = nodeVm.ImageDigest,
                    Driver = nodeVm.Driver,
                    HostPath = nodeVm.HostPath,
                    PortInfo = nodeVm.PortInfo,
                    Type = nodeVm.Type,
                    RuntimeKind = nodeVm.RuntimeKind,
                    ResourceKind = nodeVm.ResourceKind,
                    BindingState = nodeVm.BindingState,
                    SyncBindingId = nodeVm.SyncBindingId,
                    ResourceOwnership = nodeVm.ResourceOwnership,
                    ResourceSyncState = nodeVm.ResourceSyncState,
                    RuntimeResourceId = string.IsNullOrWhiteSpace(nodeVm.RuntimeResourceId)
                        ? nodeVm.ContainerId
                        : nodeVm.RuntimeResourceId,
                    OwnershipLabel = nodeVm.OwnershipLabel,
                    LastAppliedFingerprint = nodeVm.LastAppliedFingerprint,
                    LastSyncVerifiedAtUtc = nodeVm.LastSyncVerifiedAtUtc,
                    HasEverApplied = nodeVm.HasEverApplied,
                    LastSyncError = encode(nodeVm.LastSyncError),
                    X = nodeVm.X,
                    Y = nodeVm.Y,
                    Width = nodeVm.Width,
                    Height = nodeVm.Height,
                    PortBindings = nodeVm.PortBindings?.ToList() ?? [],
                    EnvironmentVariables = nodeVm.EnvironmentVariables.Select(encode).ToList(),
                    MountSpecifications = nodeVm.MountSpecifications.Select(mount => mount.Clone()).ToList(),
                    ContainerCommand = encode(nodeVm.ContainerCommand),
                    ContainerTty = nodeVm.ContainerTty,
                    ContainerMemoryMb = nodeVm.ContainerMemoryMb,
                    ContainerCpuCount = nodeVm.ContainerCpuCount,
                    ContainerNetworkMode = nodeVm.ContainerNetworkMode,
                    NetworkStaticIps = new Dictionary<string, string>(nodeVm.NetworkIpMap),
                    NetworkOptions = nodeVm.NetworkOptionsMap.ToDictionary(kv => kv.Key, kv => kv.Value.Clone()),
                    DockerVolumeName = nodeVm.DockerVolumeName,
                    VolumeRuntimeVersion = nodeVm.VolumeRuntimeVersion,
                    VolumeExternal = nodeVm.VolumeExternal,
                    VolumeLabels = new Dictionary<string, string>(nodeVm.VolumeLabels),
                    VolumeDriverOptions = MapOptions(nodeVm.VolumeDriverOptions, encode),
                    VolumeDriverOptionsProtected = !portable,
                    RestartPolicy = nodeVm.RestartPolicy ?? "no",
                    ComposeProjectName = nodeVm.ComposeProjectName,
                    ComposeProjectIdentity = nodeVm.ComposeProjectIdentity,
                    ComposeServiceName = nodeVm.ComposeServiceName,
                    ComposeContainerNumber = nodeVm.ComposeContainerNumber,
                    ComposeLayoutInstanceId = nodeVm.ComposeLayoutInstanceId,
                    ComposePlacementWarning = nodeVm.ComposePlacementWarning,
                    ComposeRawServiceYaml = encode(nodeVm.ComposeRawServiceYaml),
                    ComposeContainerFieldsInitialized = !string.IsNullOrWhiteSpace(nodeVm.ComposeRawServiceYaml),
                    ComposeRawVolumeYaml = encode(nodeVm.ComposeRawVolumeYaml),
                    IsSwarmService = nodeVm.IsSwarmService,
                    SwarmMode = nodeVm.SwarmMode,
                    SwarmDesiredReplicas = nodeVm.SwarmDesiredReplicas,
                    SwarmRunningReplicas = nodeVm.SwarmRunningReplicas,
                    SwarmDiagramManagesPublishedPorts = nodeVm.SwarmDiagramManagesPublishedPorts,
                    SwarmDiagramManagesMounts = nodeVm.SwarmDiagramManagesMounts,
                    SwarmDiagramManagesNetworks = nodeVm.SwarmDiagramManagesNetworks,
                    SwarmDiagramManagesSecrets = nodeVm.SwarmDiagramManagesSecrets,
                    SwarmDiagramManagesConfigs = nodeVm.SwarmDiagramManagesConfigs,
                    IsSwarmDiagramDirty = nodeVm.IsSwarmDiagramDirty,
                    SwarmServiceDesignJson = encode(nodeVm.SwarmServiceDesignJson),
                    SwarmDesignManagesPlacement = nodeVm.SwarmDesignManagesPlacement,
                    IsAutoGeneratedSwarmTopologyNode = nodeVm.IsAutoGeneratedSwarmTopologyNode,
                    IsKubernetesPod = nodeVm.IsKubernetesPod,
                    KubernetesKind = nodeVm.KubernetesKind,
                    KubernetesApiResource = nodeVm.KubernetesApiResource,
                    KubernetesApiVersion = nodeVm.KubernetesApiVersion,
                    KubernetesNamespace = nodeVm.KubernetesNamespace,
                    KubernetesNodeName = nodeVm.KubernetesNodeName,
                    KubernetesReady = nodeVm.KubernetesReady,
                    KubernetesRestarts = nodeVm.KubernetesRestarts,
                    KubernetesDesiredReplicas = nodeVm.KubernetesDesiredReplicas,
                    KubernetesReadyReplicas = nodeVm.KubernetesReadyReplicas,
                    KubernetesPodIp = nodeVm.KubernetesPodIp,
                    KubernetesPodDescribeText = encode(nodeVm.KubernetesPodDescribeText),
                    KubernetesPodYamlText = encode(nodeVm.KubernetesPodYamlText),
                    KubernetesPodJsonText = encode(nodeVm.KubernetesPodJsonText),
                    KubernetesDesignYaml = encode(nodeVm.KubernetesDesignYaml)
                });
            }

            // 시트 안의 모든 연결선 정보 수집
            foreach (var connVm in sheetVm.Connectors)
            {
                sheetData.Connections.Add(new ConnectionData
                {
                    Id = connVm.Id,
                    SourceNodeId = connVm.Source.Id,
                    TargetNodeId = connVm.Target.Id,
                    SourceDir = connVm.SourceDir,
                    TargetDir = connVm.TargetDir,
                    RelationType = connVm.RelationType,
                    IsBidirectional = connVm.IsBidirectional,
                    SourceDataLabel = connVm.SourceDataLabel,
                    TargetDataLabel = connVm.TargetDataLabel,
                    MountPath = connVm.MountPath,
                    MountKind = connVm.MountKind,
                    MountReadOnly = connVm.MountReadOnly,
                    MountOptions = connVm.MountOptions,
                    IpAddress = connVm.IpAddress,
                    PublishedPort = connVm.PublishedPort,
                    TargetPort = connVm.TargetPort,
                    Protocol = connVm.Protocol,
                    PublishMode = connVm.PublishMode,
                    SwarmReferenceTarget = connVm.SwarmReferenceTarget,
                    SwarmReferenceUid = connVm.SwarmReferenceUid,
                    SwarmReferenceGid = connVm.SwarmReferenceGid,
                    SwarmReferenceMode = connVm.SwarmReferenceMode
                });
            }

            // 시트 안의 모든 그룹 정보 수집
            foreach (var group in sheetVm.Groups)
            {
                var gData = new GroupData
                {
                    Id = group.Id,
                    Title = group.Title,
                    X = group.X,
                    Y = group.Y,
                    Width = group.Width,
                    Height = group.Height,
                    Type = group.Type,
                    RuntimeKind = group.RuntimeKind,
                    ResourceKind = group.ResourceKind,
                    BindingState = group.BindingState,
                    SyncBindingId = group.SyncBindingId,
                    ResourceOwnership = group.ResourceOwnership,
                    ResourceSyncState = group.ResourceSyncState,
                    RuntimeResourceId = group.RuntimeResourceId,
                    OwnershipLabel = group.OwnershipLabel,
                    LastAppliedFingerprint = group.LastAppliedFingerprint,
                    LastSyncVerifiedAtUtc = group.LastSyncVerifiedAtUtc,
                    HasEverApplied = group.HasEverApplied,
                    LastSyncError = encode(group.LastSyncError),
                    Driver = group.Driver,
                    Subnet = group.Subnet,
                    Gateway = group.Gateway,
                    IpRange = group.IpRange,
                    Internal = group.Internal,
                    Attachable = group.Attachable,
                    EnableIPv6 = group.EnableIPv6,
                    External = group.External,
                    ComposeNetworkName = group.ComposeNetworkName,
                    ComposeProjectName = group.ComposeProjectName,
                    ComposeProjectIdentity = group.ComposeProjectIdentity,
                    ComposeLayoutInstanceId = group.ComposeLayoutInstanceId,
                    ComposeRawNetworkYaml = encode(group.ComposeRawNetworkYaml),
                    Labels = new Dictionary<string, string>(group.Labels),
                    DriverOptions = new Dictionary<string, string>(group.DriverOptions),
                    AuxAddresses = new Dictionary<string, string>(group.AuxAddresses)
                };
                gData.ContainedNodeIds = group.ContainedNodes.Select(n => n.Id).ToList();
                sheetData.Groups.Add(gData);
            }

            return sheetData;
        }

        private static Dictionary<string, string> MapOptions(Dictionary<string, string>? values, Func<string?, string> transform) =>
            values?.ToDictionary(item => item.Key, item => transform(item.Value)) ?? [];

        private static DiagramResourceBinding CloneResourceBinding(
            DiagramResourceBinding source,
            Func<string?, string> transformMessage)
        {
            DiagramResourceBinding copy = source.Clone();
            copy.LastError = transformMessage(source.LastError);
            return copy;
        }

        private static DiagramSyncIssue CloneSyncIssue(
            DiagramSyncIssue source,
            Func<string?, string> transformMessage) => new()
        {
            IssueId = source.IssueId,
            Kind = source.Kind,
            LocalResourceId = source.LocalResourceId,
            BindingId = source.BindingId,
            Message = transformMessage(source.Message),
            DetectedAtUtc = source.DetectedAtUtc
        };

        private static DiagramSaveResult PersistSnapshot(
            string filePath, DiagramFile fileData, DiagramFileBaseline? expected = null)
        {
            string jsonString = JsonSerializer.Serialize(fileData, IndentedJsonOptions);
            string fullPath = Path.GetFullPath(filePath);
            if (expected != null)
                return WithProjectWriteLock(fullPath, () => WriteValidatedFileAtomically(fullPath, jsonString, expected));

            object saveLock = SaveLocks.GetOrAdd(fullPath, _ => new object());
            lock (saveLock)
            {
                return WriteValidatedFileAtomically(fullPath, jsonString);
            }
        }

        private static DiagramSaveResult WithProjectWriteLock(string fullPath, Func<DiagramSaveResult> write)
        {
            string lockKey = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(fullPath.ToUpperInvariant())));
            using var fileMutex = new Mutex(initiallyOwned: false, $@"Global\DockerDiagram-Save-{lockKey}");
            try
            {
                fileMutex.WaitOne();
            }
            catch (AbandonedMutexException)
            {
                // 이전 편집기가 종료된 뒤 잠금을 인계받았습니다.
            }

            try
            {
                return write();
            }
            finally
            {
                fileMutex.ReleaseMutex();
            }
        }

        private static string? ReadFileHash(string path)
        {
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                return Convert.ToHexString(SHA256.HashData(stream));
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                return null;
            }
        }

        internal static DiagramSaveResult WriteValidatedFileAtomically(
            string filePath, string json, DiagramFileBaseline? expected = null) =>
            WriteFileAtomically(filePath, json, expected,
                bytes => ValidateConnectorEndpoints(DeserializeAndValidateDiagram(Encoding.UTF8.GetString(bytes))));

        private static DiagramSaveResult WriteFileAtomically(
            string filePath, string content, DiagramFileBaseline? expected, Action<byte[]>? validate = null)
        {
            string? temporaryPath = null;

            try
            {
                string fullPath = Path.GetFullPath(filePath);
                string? directory = Path.GetDirectoryName(fullPath);
                if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
                    return DiagramSaveResult.Failed("저장할 폴더가 존재하지 않습니다.");

                temporaryPath = Path.Combine(
                    directory,
                    $".{Path.GetFileName(fullPath)}.{Guid.NewGuid():N}.tmp");

                using (var stream = new FileStream(
                    temporaryPath,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None,
                    bufferSize: 4096,
                    FileOptions.WriteThrough))
                using (var writer = new StreamWriter(stream, new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false)))
                {
                    writer.Write(content);
                    writer.Flush();
                    stream.Flush(flushToDisk: true);
                }

                byte[] writtenBytes = File.ReadAllBytes(temporaryPath);
                validate?.Invoke(writtenBytes);

                bool destinationExists;
                if (expected != null)
                {
                    string? currentHash = ReadFileHash(fullPath);
                    if (!string.Equals(currentHash, expected.Hash, StringComparison.Ordinal))
                        return DiagramSaveResult.Conflict();
                    destinationExists = currentHash != null;
                }
                else
                {
                    destinationExists = File.Exists(fullPath);
                }
                if (destinationExists)
                {
                    File.Replace(temporaryPath, fullPath, null, ignoreMetadataErrors: true);
                }
                else
                {
                    try
                    {
                        File.Move(temporaryPath, fullPath);
                    }
                    catch (IOException) when (expected != null && File.Exists(fullPath))
                    {
                        return DiagramSaveResult.Conflict();
                    }
                }

                temporaryPath = null;

                return DiagramSaveResult.Succeeded() with { FileHash = Convert.ToHexString(SHA256.HashData(writtenBytes)) };
            }
            catch (Exception ex)
            {
                AppLog.Error("원자적 다이어그램 파일 저장 실패", ex);
                return DiagramSaveResult.Failed(ex.Message);
            }
            finally
            {
                if (!string.IsNullOrEmpty(temporaryPath))
                {
                    try
                    {
                        if (File.Exists(temporaryPath))
                            File.Delete(temporaryPath);
                    }
                    catch (Exception cleanupException)
                    {
                        AppLog.Warning(
                            $"임시 저장 파일 정리 실패: {temporaryPath}",
                            cleanupException);
                    }
                }
            }
        }

        /// <summary>
        /// 사용자에게 다이얼로그를 띄워 저장된 다이어그램 파일(.vdm)을 선택받고, 화면에 복원합니다.
        /// </summary>
        public static async Task<string?> LoadDiagramWithDialogAsync(
            MainViewModel mainVm,
            IContainerService containerService,
            IVolumeService volumeService,
            INetworkService networkService,
            IDialogService dialogService,
            long? approvedModificationVersion = null)
        {
            string? selectedFileName = dialogService.ShowOpenFileDialog(
                "Docker Diagram (*.vdm)|*.vdm|JSON File (*.json)|*.json",
                "Load Diagram");

            if (!string.IsNullOrEmpty(selectedFileName))
            {
                bool success = await LoadDiagramFromPathAsync(
                    mainVm, selectedFileName, containerService, volumeService, networkService, dialogService,
                    approvedModificationVersion);

                if (success)
                {
                    SaveLastFilePath(selectedFileName);
                    return selectedFileName;
                }
            }
            return null; // 불러오기 취소 또는 실패 시
        }

        /// <summary>
        /// 지정된 경로의 다이어그램 파일(.vdm)을 읽어 C# 모델로 역직렬화하고, 
        /// 의존성 순서(노드 -> 그룹 -> 선)에 맞게 뷰모델을 생성하여 화면을 복원합니다.
        /// </summary>
        public static Task<bool> LoadDiagramFromPathAsync(MainViewModel mainVm, string filePath, IContainerService containerService,
                                                         IVolumeService volumeService, INetworkService networkService, IDialogService dialogService,
                                                         long? approvedModificationVersion = null, bool restoreRecovery = false) =>
            LoadDiagramCoreAsync(mainVm, filePath, dialogService, approvedModificationVersion, restoreRecovery);

        private static async Task<bool> LoadDiagramCoreAsync(MainViewModel mainVm, string filePath,
            IDialogService dialogService, long? approvedModificationVersion, bool restoreRecovery, string? password = null)
        {
            bool portable = password != null;
            Func<string?, string> decode = portable ? value => value ?? string.Empty : UserDataProtection.Unprotect;
            var stagedSheets = new List<SheetViewModel>();
            var stagedConnections = new List<StagedConnection>();
            int skippedConnections;

            try
            {
                if (!File.Exists(filePath)) return false;

                string fullPath = Path.GetFullPath(filePath);
                DiagramFile fileData;
                DiagramFileBaseline? baseline = null;
                if (password != null)
                {
                    fileData = await ReadPortableProjectAsync(fullPath, password);
                }
                else
                {
                    byte[] fileBytes = await File.ReadAllBytesAsync(fullPath);
                    using var reader = new StreamReader(new MemoryStream(fileBytes));
                    fileData = DeserializeAndValidateDiagram(reader.ReadToEnd());
                    if (restoreRecovery)
                    {
                        DiagramRecoveryMetadata recovery = fileData.Recovery ??
                            throw new InvalidDataException("복구 파일의 저장 정보를 읽을 수 없습니다.");
                        if (!string.IsNullOrWhiteSpace(recovery.OriginalFilePath) &&
                            !string.IsNullOrWhiteSpace(recovery.OriginalFileHash))
                        {
                            baseline = new DiagramFileBaseline(Path.GetFullPath(recovery.OriginalFilePath), recovery.OriginalFileHash);
                        }
                    }
                    else
                    {
                        baseline = new DiagramFileBaseline(fullPath, Convert.ToHexString(SHA256.HashData(fileBytes)));
                    }
                }

                skippedConnections = ValidateConnectorEndpoints(fileData, skipMissing: !portable);

                foreach (var sheetData in fileData.Sheets)
                {
                    ConnectionProfile loadedProfile = sheetData.Profile ?? new ConnectionProfile { Name = "Local PC", Type = EndpointType.Local };
                    loadedProfile.RuntimeKind = sheetData.RuntimeKind;
                    loadedProfile.SshTunnel = null;

                    StagedConnection? shared = string.IsNullOrWhiteSpace(sheetData.WorkspaceId)
                        ? stagedConnections.FirstOrDefault(connection =>
                            SheetManagerViewModel.IsSameProfile(connection.Profile, loadedProfile))
                        : stagedConnections.FirstOrDefault(connection =>
                            string.Equals(connection.Profile.ProfileId, sheetData.WorkspaceId, StringComparison.Ordinal));
                    if (!string.IsNullOrWhiteSpace(sheetData.WorkspaceId))
                        loadedProfile.ProfileId = sheetData.WorkspaceId;

                    if (shared != null)
                    {
                        if (!ConnectionProfile.IsSameConnection(shared.Profile, loadedProfile))
                            throw new InvalidDataException($"'{sheetData.Title}' 시트의 워크스페이스 연결 설정이 서로 다릅니다.");

                        loadedProfile = shared.Profile;
                    }
                    else
                    {
                        shared = CreateStagedConnection(mainVm, loadedProfile);
                        stagedConnections.Add(shared);
                    }

                    IDockerService targetDockerService = shared.DockerService;

                    // 복원된 프로필과 워크스페이스 단위 Docker 서비스로 시트 생성
                    var sheetVm = new SheetViewModel(sheetData.Title, loadedProfile, targetDockerService, dialogService, sheetData.RuntimeKind);
                    stagedSheets.Add(sheetVm);
                    await RestoreSheetDataAsync(sheetVm, sheetData, dialogService, decode, restoreLegacyRelationships: !portable);
                }

                if (approvedModificationVersion is { } revision &&
                    revision != mainVm.SheetManager.ModificationVersion)
                {
                    throw new InvalidOperationException("파일을 여는 동안 새 변경 사항이 생겨 현재 프로젝트를 유지했습니다.");
                }

                // 모든 시트를 메모리에서 성공적으로 만든 뒤에만 현재 작업을 교체합니다.
                mainVm.SheetManager.ClearAllWorkspaces();
                foreach (SheetViewModel stagedSheet in stagedSheets)
                    mainVm.SheetManager.AddExistingSheet(stagedSheet, activate: false, preserveWorkspaceId: true);

                // 저장할 때 보고 있던 탭(ActiveSheet)으로 다시 포커스 이동
                if (stagedSheets.Count > 0)
                {
                    int activeIndex = fileData.ActiveSheetIndex >= 0 && fileData.ActiveSheetIndex < stagedSheets.Count
                        ? fileData.ActiveSheetIndex
                        : 0;
                    mainVm.ActiveSheet = stagedSheets[activeIndex];
                }
                else
                {
                    mainVm.SheetManager.AddSheet(markModified: false);
                }

                mainVm.SheetManager.BeginFileSession(baseline, restoreRecovery ? GetRecoveredRevisions(fileData) : null);
            }
            catch (Exception ex)
            {
                foreach (SheetViewModel stagedSheet in stagedSheets)
                    stagedSheet.Dispose();

                foreach (StagedConnection connection in stagedConnections.Where(item => item.OwnsService)
                             .GroupBy(item => item.DockerService, ReferenceEqualityComparer.Instance)
                             .Select(group => group.First()))
                {
                    if (!mainVm.SheetManager.Workspaces.Any(workspace =>
                            ReferenceEquals(workspace.DockerService, connection.DockerService)) &&
                        !mainVm.DockerServiceFactory.Release(connection.DockerService))
                        connection.DockerService.Dispose();
                }

                dialogService.ShowMessage($"파일 불러오기 실패 ({filePath}):\n{ex.Message}");
                return false;
            }

            if (skippedConnections > 0)
                dialogService.ShowInfo($"끝점을 찾을 수 없는 연결선 {skippedConnections}개를 제외하고 프로젝트를 열었습니다.",
                    "프로젝트 불러오기");
            return true;
        }

        internal static async Task RestoreSheetDataAsync(
            SheetViewModel sheetVm,
            SheetData sheetData,
            IDialogService dialogService,
            Func<string?, string> decode,
            bool restoreLegacyRelationships)
        {
            sheetVm.SheetId = sheetData.SheetId;
            sheetVm.SyncParticipation = sheetData.SyncParticipation;
            sheetVm.SyncCondition = sheetData.SyncCondition;
            sheetVm.DesiredRevision = sheetData.DesiredRevision;
            sheetVm.AppliedRevision = sheetData.AppliedRevision;
            sheetVm.LastSyncVerifiedAtUtc = sheetData.LastSyncVerifiedAtUtc;
            sheetVm.HasEverApplied = sheetData.HasEverApplied;
            foreach (DiagramResourceBinding binding in sheetData.ResourceBindings ?? [])
                sheetVm.ResourceBindings.Add(CloneResourceBinding(binding, decode));
            foreach (DiagramSyncIssue issue in sheetData.SyncIssues ?? [])
                sheetVm.SyncIssues.Add(CloneSyncIssue(issue, decode));
            foreach (string bindingId in sheetData.OfflineChangedBindingIds ?? [])
            {
                if (!string.IsNullOrWhiteSpace(bindingId))
                    sheetVm.OfflineChangedBindingIds.Add(bindingId);
            }
            sheetVm.MapWidth = sheetData.MapWidth;
            sheetVm.MapHeight = sheetData.MapHeight;
            sheetVm.Scale = sheetData.Scale;
            sheetVm.HasViewportCenter = sheetData.HasViewportCenter;
            sheetVm.ViewportCenterX = sheetData.ViewportCenterX;
            sheetVm.ViewportCenterY = sheetData.ViewportCenterY;
            sheetVm.ComposeRawYaml = decode(sheetData.ComposeRawYaml);
            sheetVm.ComposeSourceDirectory = decode(sheetData.ComposeSourceDirectory);
            var originalComposeRoot = new Lazy<Dictionary<object, object>?>(
                () => ComposeYamlHelper.ParseMapping(sheetVm.ComposeRawYaml));

            var itemMap = new Dictionary<string, IConnectableItem>(); // 노드와 선을 엮기 위한 임시 딕셔너리

            var currentContainerSvc = (IContainerService)sheetVm.DockerService;
            var currentVolumeSvc = (IVolumeService)sheetVm.DockerService;
            var currentNetworkSvc = (INetworkService)sheetVm.DockerService;

            // ==========================================
            // 의존성 복원 단계 1: 노드 (가장 먼저 생성)
            // ==========================================
            foreach (var nodeData in sheetData.Nodes)
            {
                string legacyStorageSource = !string.IsNullOrWhiteSpace(nodeData.HostPath)
                    ? nodeData.HostPath
                    : !string.IsNullOrWhiteSpace(nodeData.DockerVolumeName)
                        ? nodeData.DockerVolumeName
                        : nodeData.Name;
                bool migrateLegacyBind = nodeData.Type == NodeType.Volume &&
                                         ContainerMountParser.LooksLikeBindSource(legacyStorageSource);
                NodeType loadedNodeType = migrateLegacyBind ? NodeType.HostPath : nodeData.Type;
                RuntimeResourceKind loadedResourceKind = migrateLegacyBind
                    ? RuntimeResourceKind.HostPathReference
                    : nodeData.ResourceKind;

                var nodeVm = DiagramNodeFactory.CreateForRestore(
                    currentContainerSvc,
                    currentVolumeSvc,
                    dialogService,
                    loadedNodeType);
                NodeViewModel node = nodeVm;
                if (!string.IsNullOrWhiteSpace(nodeData.Id))
                    node.Id = nodeData.Id;
                node.ContainerId = nodeData.DockerId;
                node.Name = nodeData.Name;
                node.ImageName = nodeData.ImageName ?? string.Empty;
                node.ImageDigest = nodeData.ImageDigest ?? string.Empty;
                node.Driver = loadedNodeType == NodeType.Volume
                    ? string.IsNullOrWhiteSpace(nodeData.Driver)
                        ? nodeData.ImageName ?? string.Empty
                        : nodeData.Driver
                    : nodeData.Driver ?? string.Empty;
                node.HostPath = migrateLegacyBind ? legacyStorageSource : nodeData.HostPath ?? string.Empty;
                node.PortInfo = nodeData.PortInfo ?? string.Empty;
                node.RuntimeKind = loadedResourceKind == RuntimeResourceKind.Unspecified
                    ? sheetData.RuntimeKind
                    : nodeData.RuntimeKind;
                node.ResourceKind = loadedResourceKind;
                node.BindingState = nodeData.BindingState;
                node.SyncBindingId = nodeData.SyncBindingId;
                node.ResourceOwnership = nodeData.ResourceOwnership;
                node.ResourceSyncState = nodeData.ResourceSyncState;
                node.RuntimeResourceId = nodeData.RuntimeResourceId ?? string.Empty;
                node.OwnershipLabel = nodeData.OwnershipLabel ?? string.Empty;
                node.LastAppliedFingerprint = nodeData.LastAppliedFingerprint ?? string.Empty;
                node.LastSyncVerifiedAtUtc = nodeData.LastSyncVerifiedAtUtc;
                node.HasEverApplied = nodeData.HasEverApplied;
                node.LastSyncError = decode(nodeData.LastSyncError);
                node.X = nodeData.X;
                node.Y = nodeData.Y;
                node.Width = nodeData.Width;
                node.Height = nodeData.Height;
                node.PortBindings = nodeData.PortBindings ?? [];
                node.EnvironmentVariables = nodeData.EnvironmentVariables?.Select(decode).ToList() ?? [];
                node.ContainerCommand = decode(nodeData.ContainerCommand);
                node.ContainerTty = nodeData.ContainerTty;
                node.ContainerMemoryMb = nodeData.ContainerMemoryMb;
                node.ContainerCpuCount = nodeData.ContainerCpuCount;
                node.ContainerNetworkMode = nodeData.ContainerNetworkMode ?? string.Empty;
                node.NetworkIpMap = nodeData.NetworkStaticIps ?? [];
                node.NetworkOptionsMap = nodeData.NetworkOptions?.ToDictionary(kv => kv.Key, kv => kv.Value.Clone()) ?? [];
                node.DockerVolumeName = nodeData.DockerVolumeName ?? string.Empty;
                node.VolumeRuntimeVersion = nodeData.VolumeRuntimeVersion ?? string.Empty;
                node.VolumeExternal = nodeData.VolumeExternal;
                node.VolumeLabels = nodeData.VolumeLabels ?? [];
                node.VolumeDriverOptions = nodeData.VolumeDriverOptionsProtected
                    ? MapOptions(nodeData.VolumeDriverOptions, decode)
                    : nodeData.VolumeDriverOptions ?? [];
                node.RestartPolicy = nodeData.RestartPolicy ?? "no";
                node.ComposeProjectName = nodeData.ComposeProjectName ?? string.Empty;
                node.ComposeProjectIdentity = nodeData.ComposeProjectIdentity ?? string.Empty;
                node.ComposeServiceName = nodeData.ComposeServiceName ?? string.Empty;
                node.ComposeContainerNumber = nodeData.ComposeContainerNumber;
                node.ComposeLayoutInstanceId = nodeData.ComposeLayoutInstanceId ?? string.Empty;
                node.ComposePlacementWarning = nodeData.ComposePlacementWarning ?? string.Empty;
                node.ComposeRawServiceYaml = decode(nodeData.ComposeRawServiceYaml);
                if (node.Type == NodeType.Container && !nodeData.ComposeContainerFieldsInitialized &&
                    !string.IsNullOrWhiteSpace(node.ComposeRawServiceYaml))
                {
                    ComposeYamlHelper.RestoreLegacyContainerFields(node,
                        ComposeYamlHelper.GetServiceMap(originalComposeRoot.Value, node.ComposeServiceName));
                }
                node.ComposeRawVolumeYaml = decode(nodeData.ComposeRawVolumeYaml);
                node.IsSwarmService = nodeData.IsSwarmService;
                node.SwarmMode = nodeData.SwarmMode ?? string.Empty;
                node.SwarmDesiredReplicas = nodeData.SwarmDesiredReplicas;
                node.SwarmRunningReplicas = nodeData.SwarmRunningReplicas;
                node.SwarmDiagramManagesPublishedPorts = nodeData.SwarmDiagramManagesPublishedPorts;
                node.SwarmDiagramManagesMounts = nodeData.SwarmDiagramManagesMounts;
                node.SwarmDiagramManagesNetworks = nodeData.SwarmDiagramManagesNetworks;
                node.SwarmDiagramManagesSecrets = nodeData.SwarmDiagramManagesSecrets;
                node.SwarmDiagramManagesConfigs = nodeData.SwarmDiagramManagesConfigs;
                node.IsSwarmDiagramDirty = nodeData.IsSwarmDiagramDirty;
                node.SwarmServiceDesignJson = decode(nodeData.SwarmServiceDesignJson);
                node.SwarmDesignManagesPlacement = nodeData.SwarmDesignManagesPlacement;
                node.IsAutoGeneratedSwarmTopologyNode = nodeData.IsAutoGeneratedSwarmTopologyNode;
                node.TargetSwarmReplicas = nodeData.SwarmDesiredReplicas;
                node.IsKubernetesPod = nodeData.IsKubernetesPod;
                node.KubernetesKind = nodeData.KubernetesKind ?? string.Empty;
                node.KubernetesApiResource = nodeData.KubernetesApiResource ?? string.Empty;
                node.KubernetesApiVersion = nodeData.KubernetesApiVersion ?? string.Empty;
                node.KubernetesNamespace = nodeData.KubernetesNamespace ?? string.Empty;
                node.KubernetesNodeName = nodeData.KubernetesNodeName ?? string.Empty;
                node.KubernetesReady = nodeData.KubernetesReady ?? string.Empty;
                node.KubernetesRestarts = nodeData.KubernetesRestarts;
                node.KubernetesDesiredReplicas = nodeData.KubernetesDesiredReplicas;
                node.KubernetesReadyReplicas = nodeData.KubernetesReadyReplicas;
                node.TargetKubernetesReplicas = nodeData.KubernetesDesiredReplicas;
                node.KubernetesPodIp = nodeData.KubernetesPodIp ?? string.Empty;
                node.KubernetesPodDescribeText = decode(nodeData.KubernetesPodDescribeText);
                node.KubernetesPodYamlText = decode(nodeData.KubernetesPodYamlText);
                node.KubernetesPodJsonText = decode(nodeData.KubernetesPodJsonText);
                node.KubernetesDesignYaml = decode(nodeData.KubernetesDesignYaml);
                node.StatusColor = !node.IsDraft && (nodeData.IsSwarmService || nodeData.IsKubernetesPod)
                    ? StatusColors.Running
                    : StatusColors.Unknown; // 초기 색상은 회색(Unknown)으로 고정, 이후 실시간 갱신됨

                nodeVm.SetMountSpecifications(nodeData.MountSpecifications);

                nodeVm.ParentSheet = sheetVm;
                sheetVm.Nodes.Add(nodeVm);
                if (!itemMap.TryAdd(nodeVm.Id, nodeVm))
                    throw new InvalidDataException($"'{sheetData.Title}' 시트에 중복된 요소 ID가 있습니다.");
            }

            // ==========================================
            // 의존성 복원 단계 2: 그룹 (노드를 품어야 하므로 두 번째)
            // ==========================================
            foreach (var groupData in sheetData.Groups)
            {

                var groupVm = new GroupViewModel(
                    groupData.X,
                    groupData.Y,
                    groupData.Width,
                    groupData.Height,
                    currentNetworkSvc,
                    dialogService,
                    groupData.Title,
                    groupData.Type
                )
                {
                    Id = string.IsNullOrWhiteSpace(groupData.Id) ? Guid.NewGuid().ToString() : groupData.Id,
                    ParentSheet = sheetVm,
                    RuntimeKind = groupData.ResourceKind == RuntimeResourceKind.Unspecified
                        ? sheetData.RuntimeKind
                        : groupData.RuntimeKind,
                    ResourceKind = groupData.ResourceKind,
                    BindingState = groupData.BindingState,
                    SyncBindingId = groupData.SyncBindingId,
                    ResourceOwnership = groupData.ResourceOwnership,
                    ResourceSyncState = groupData.ResourceSyncState,
                    RuntimeResourceId = groupData.RuntimeResourceId ?? string.Empty,
                    OwnershipLabel = groupData.OwnershipLabel ?? string.Empty,
                    LastAppliedFingerprint = groupData.LastAppliedFingerprint ?? string.Empty,
                    LastSyncVerifiedAtUtc = groupData.LastSyncVerifiedAtUtc,
                    HasEverApplied = groupData.HasEverApplied,
                    LastSyncError = decode(groupData.LastSyncError),
                    Driver = string.IsNullOrWhiteSpace(groupData.Driver) ? "bridge" : groupData.Driver,
                    Subnet = groupData.Subnet,
                    Gateway = groupData.Gateway,
                    IpRange = groupData.IpRange,
                    Internal = groupData.Internal,
                    Attachable = groupData.Attachable,
                    EnableIPv6 = groupData.EnableIPv6,
                    External = groupData.External,
                    ComposeNetworkName = groupData.ComposeNetworkName ?? string.Empty,
                    ComposeProjectName = groupData.ComposeProjectName ?? string.Empty,
                    ComposeProjectIdentity = groupData.ComposeProjectIdentity ?? string.Empty,
                    ComposeLayoutInstanceId = groupData.ComposeLayoutInstanceId ?? string.Empty,
                    ComposeRawNetworkYaml = decode(groupData.ComposeRawNetworkYaml),
                    Labels = groupData.Labels ?? [],
                    DriverOptions = groupData.DriverOptions ?? [],
                    AuxAddresses = groupData.AuxAddresses ?? []
                };

                // 그룹 안에 저장되어 있던 노드들을 다시 묶어줌
                foreach (var nodeId in groupData.ContainedNodeIds)
                {
                    if (itemMap.TryGetValue(nodeId, out var item) && item is NodeViewModel node)
                    {
                        // isRestoring 플래그를 통해 불필요한 도커 API(ConnectNetwork 등) 호출 방지
                        await groupVm.AddNodeAsync(node, isRestoring: true);
                    }
                }
                sheetVm.Groups.Add(groupVm);
                if (!itemMap.TryAdd(groupVm.Id, groupVm))
                    throw new InvalidDataException($"'{sheetData.Title}' 시트에 중복된 요소 ID가 있습니다.");
            }

            RestoreSavedNetworkOptionKeys(sheetVm);

            // ==========================================
            // 의존성 복원 단계 3: 연결선 (노드와 그룹이 모두 있어야 하므로 마지막)
            // ==========================================
            foreach (var connData in sheetData.Connections)
            {
                IConnectableItem source = itemMap[connData.SourceNodeId];
                IConnectableItem target = itemMap[connData.TargetNodeId];
                var connVm = new ConnectorViewModel(source, target, connData.SourceDir, connData.TargetDir, dialogService)
                {
                    Id = string.IsNullOrWhiteSpace(connData.Id) ? Guid.NewGuid().ToString("N") : connData.Id,
                    RelationType = restoreLegacyRelationships && sheetVm.RuntimeKind == RuntimeKind.DockerEngine &&
                                   connData.RelationType == RelationType.Dependency &&
                                   (source is not NodeViewModel { Type: NodeType.Container } ||
                                    target is not NodeViewModel { Type: NodeType.Container })
                        ? RelationType.DiagramFlow
                        : connData.RelationType,
                    IsBidirectional = connData.IsBidirectional,
                    SourceDataLabel = connData.SourceDataLabel,
                    TargetDataLabel = connData.TargetDataLabel,
                    MountPath = connData.MountPath,
                    MountKind = connData.MountKind,
                    MountReadOnly = connData.MountReadOnly,
                    MountOptions = connData.MountOptions ?? string.Empty,
                    IpAddress = connData.IpAddress,
                    PublishedPort = connData.PublishedPort ?? string.Empty,
                    TargetPort = connData.TargetPort ?? string.Empty,
                    Protocol = string.IsNullOrWhiteSpace(connData.Protocol) ? "tcp" : connData.Protocol,
                    PublishMode = string.IsNullOrWhiteSpace(connData.PublishMode) ? "ingress" : connData.PublishMode,
                    SwarmReferenceTarget = connData.SwarmReferenceTarget ?? string.Empty,
                    SwarmReferenceUid = string.IsNullOrWhiteSpace(connData.SwarmReferenceUid) ? "0" : connData.SwarmReferenceUid,
                    SwarmReferenceGid = string.IsNullOrWhiteSpace(connData.SwarmReferenceGid) ? "0" : connData.SwarmReferenceGid,
                    SwarmReferenceMode = string.IsNullOrWhiteSpace(connData.SwarmReferenceMode) ? "0444" : connData.SwarmReferenceMode
                };

                if (connVm.RelationType is RelationType.SwarmSecretReference or RelationType.SwarmConfigReference &&
                    string.IsNullOrWhiteSpace(connVm.SwarmReferenceTarget))
                {
                    NodeViewModel? resourceNode = new[] { source, target }
                        .OfType<NodeViewModel>()
                        .FirstOrDefault(node => node.ResourceKind is RuntimeResourceKind.SwarmSecret or RuntimeResourceKind.SwarmConfig);
                    connVm.SwarmReferenceTarget = resourceNode?.Name ?? "resource";
                }

                sheetVm.Connectors.Add(connVm);
            }

            if (restoreLegacyRelationships)
            {
                RestoreLegacyConnectorSettings(sheetVm);
                KubernetesRelationshipService.RefreshRelationships(sheetVm);
            }
        }

        private static StagedConnection CreateStagedConnection(MainViewModel mainVm, ConnectionProfile profile)
        {
            if (profile.Type == EndpointType.Local && !profile.RequiresRuntimeAttachment &&
                profile.RuntimeKind != RuntimeKind.Kubernetes)
                return new StagedConnection(profile, mainVm.SheetManager.DefaultDockerService, false);

            try
            {
                return new StagedConnection(profile, mainVm.DockerServiceFactory.Create(profile), true);
            }
            catch (Exception ex) when (profile.Type == EndpointType.DockerContext && !profile.RequiresRuntimeAttachment)
            {
                profile.RequiresRuntimeAttachment = true;
                profile.RuntimeAttachmentError = $"Docker 연결을 복원하지 못했습니다. 연결 관리에서 다시 연결해 주세요.\n{ex.GetBaseException().Message}";
                AppLog.Warning("저장된 Docker 연결을 오프라인으로 열었습니다.", ex);
                return new StagedConnection(profile, mainVm.DockerServiceFactory.Create(profile), true);
            }
        }

        private static void PreparePortableProject(DiagramFile file)
        {
            file.EditRevision = null;
            file.Recovery = null;
            file.RecoveredRevisions = null;
            foreach (SheetData sheet in file.Sheets)
            {
                ConnectionProfile profile = sheet.Profile;
                profile.RequiresRuntimeAttachment = true;
                profile.SshKeyFilePath = null;
                profile.DockerTlsRequiresCustomCa = profile.UsesCustomDockerCa;
                profile.DockerTlsCaPath = null;
                profile.DockerTlsCertPath = null;
                profile.DockerTlsKeyPath = null;
                profile.SshTunnel = null;
                sheet.SyncParticipation = SheetSyncParticipation.Excluded;
                ResetSheetRuntimeState(sheet);
            }
        }

        internal static void ResetSheetRuntimeState(SheetData sheet)
        {
            sheet.SyncCondition = SheetSyncCondition.Clean;
            sheet.DesiredRevision = 0;
            sheet.AppliedRevision = 0;
            sheet.HasEverApplied = false;
            sheet.LastSyncVerifiedAtUtc = null;
            sheet.ResourceBindings.Clear();
            sheet.SyncIssues.Clear();
            sheet.OfflineChangedBindingIds.Clear();
            foreach (NodeData node in sheet.Nodes)
            {
                node.DockerId = string.Empty;
                node.RuntimeResourceId = string.Empty;
                node.BindingState = RuntimeBindingState.Draft;
                node.ResourceOwnership = DiagramResourceOwnership.LocalOnly;
                node.ResourceSyncState = DiagramResourceSyncState.LocalOnly;
                node.OwnershipLabel = string.Empty;
                node.LastAppliedFingerprint = string.Empty;
                node.LastSyncVerifiedAtUtc = null;
                node.HasEverApplied = false;
                node.LastSyncError = string.Empty;
                node.VolumeRuntimeVersion = string.Empty;
                node.VolumeDriverOptionsProtected = false;
            }

            foreach (GroupData group in sheet.Groups)
            {
                group.RuntimeResourceId = string.Empty;
                group.BindingState = RuntimeBindingState.Draft;
                group.ResourceOwnership = DiagramResourceOwnership.LocalOnly;
                group.ResourceSyncState = DiagramResourceSyncState.LocalOnly;
                group.OwnershipLabel = string.Empty;
                group.LastAppliedFingerprint = string.Empty;
                group.LastSyncVerifiedAtUtc = null;
                group.HasEverApplied = false;
                group.LastSyncError = string.Empty;
            }
        }

        private static void ValidatePortableProject(DiagramFile file)
        {
            if (file.Sheets.Count == 0 || file.ActiveSheetIndex < 0 || file.ActiveSheetIndex >= file.Sheets.Count ||
                file.WasSynchronizationMetadataMigrated)
                throw new InvalidDataException("이동용 프로젝트의 시트 또는 동기화 데이터가 올바르지 않습니다.");

            foreach (SheetData sheet in file.Sheets)
            {
                if (sheet.Profile == null || string.IsNullOrWhiteSpace(sheet.WorkspaceId) ||
                    !Enum.IsDefined(sheet.RuntimeKind) || !Enum.IsDefined(sheet.Profile.Type))
                    throw new InvalidDataException($"'{sheet.Title}' 시트의 워크스페이스 정보가 올바르지 않습니다.");

                var nodes = sheet.Nodes.Select(node => node.Id).ToHashSet(StringComparer.Ordinal);
                var ids = new HashSet<string>(nodes, StringComparer.Ordinal);
                var connectorIds = new HashSet<string>(StringComparer.Ordinal);
                if (sheet.Connections.Any(connection => string.IsNullOrWhiteSpace(connection.Id) ||
                    !connectorIds.Add(connection.Id) || !Enum.IsDefined(connection.RelationType) ||
                    !Enum.IsDefined(connection.SourceDir) || !Enum.IsDefined(connection.TargetDir)))
                    throw new InvalidDataException($"'{sheet.Title}' 시트의 연결선 ID 또는 종류가 올바르지 않습니다.");
                if (nodes.Count != sheet.Nodes.Count || nodes.Any(string.IsNullOrWhiteSpace) ||
                    sheet.Groups.Any(group => string.IsNullOrWhiteSpace(group.Id) || !ids.Add(group.Id) ||
                        group.ContainedNodeIds == null || group.ContainedNodeIds.Any(id => !nodes.Contains(id))))
                {
                    throw new InvalidDataException($"'{sheet.Title}' 시트에 중복된 요소 ID 또는 존재하지 않는 그룹 구성원이 있습니다.");
                }
            }

            ValidateConnectorEndpoints(file);
        }

        private static int ValidateConnectorEndpoints(DiagramFile fileData, bool skipMissing = false)
        {
            int skipped = 0;
            foreach (SheetData sheet in fileData.Sheets)
            {
                var elementIds = sheet.Nodes.Select(node => node.Id)
                    .Concat(sheet.Groups.Select(group => group.Id))
                    .Where(id => !string.IsNullOrWhiteSpace(id))
                    .ToHashSet(StringComparer.Ordinal);

                if (skipMissing)
                {
                    skipped += sheet.Connections.RemoveAll(connection => !elementIds.Contains(connection.SourceNodeId) ||
                                                                        !elementIds.Contains(connection.TargetNodeId));
                    continue;
                }

                for (int index = 0; index < sheet.Connections.Count; index++)
                {
                    ConnectionData connection = sheet.Connections[index];
                    bool hasSource = elementIds.Contains(connection.SourceNodeId);
                    bool hasTarget = elementIds.Contains(connection.TargetNodeId);
                    if (hasSource && hasTarget) continue;

                    var missing = new List<string>(2);
                    if (!hasSource)
                        missing.Add($"출발점 ID '{DisplayEndpointId(connection.SourceNodeId)}'");
                    if (!hasTarget)
                        missing.Add($"도착점 ID '{DisplayEndpointId(connection.TargetNodeId)}'");
                    throw new InvalidDataException(
                        $"'{sheet.Title}' 시트의 {index + 1}번째 연결선에서 {string.Join(", ", missing)}에 해당하는 요소를 찾을 수 없습니다.");
                }
            }
            return skipped;
        }

        private static string DisplayEndpointId(string? id) => string.IsNullOrWhiteSpace(id) ? "비어 있음" : id;

        private static void RestoreLegacyConnectorSettings(SheetViewModel sheet)
        {
            // 구버전 파일의 연결에서 마운트 사양과 Swarm 관리 플래그를 복원합니다.
            var mountsByContainer = new Dictionary<NodeViewModel, List<ContainerMountSpec>>(ReferenceEqualityComparer.Instance);
            foreach (ConnectorViewModel connector in sheet.Connectors)
            {
                var source = connector.Source as NodeViewModel;
                var target = connector.Target as NodeViewModel;
                RestoreSwarmConnectorFlag(source, connector.RelationType);
                RestoreSwarmConnectorFlag(target, connector.RelationType);
                if (connector.RelationType != RelationType.VolumeMount)
                    continue;

                NodeViewModel? storage = source is { Type: NodeType.Volume or NodeType.HostPath } ? source : target;
                if (storage?.Type is not (NodeType.Volume or NodeType.HostPath))
                    continue;

                bool isBind = storage.Type == NodeType.HostPath;
                if (isBind)
                    connector.MountKind = MountKind.Bind;

                NodeViewModel? container = ReferenceEquals(storage, source) ? target : source;
                if (container is not { Type: NodeType.Container, MountSpecifications.Count: 0 } ||
                    string.IsNullOrWhiteSpace(connector.MountPath))
                    continue;

                if (!mountsByContainer.TryGetValue(container, out var mounts))
                    mountsByContainer[container] = mounts = [];
                mounts.Add(new ContainerMountSpec
                {
                    Kind = isBind ? MountKind.Bind : MountKind.Volume,
                    Source = isBind ? storage.HostPath : storage.EffectiveVolumeName,
                    Target = connector.MountPath,
                    ReadOnly = connector.MountReadOnly
                });
            }

            foreach (var (container, mounts) in mountsByContainer)
                container.SetMountSpecifications(mounts);

            foreach (GroupViewModel overlay in sheet.Groups.Where(group => group.ResourceKind == RuntimeResourceKind.SwarmOverlayNetwork))
            {
                foreach (NodeViewModel node in overlay.ContainedNodes.Where(node => node.ResourceKind == RuntimeResourceKind.SwarmService))
                    node.SwarmDiagramManagesNetworks = true;
            }
        }

        private static void RestoreSwarmConnectorFlag(NodeViewModel? node, RelationType relation)
        {
            if (node?.ResourceKind != RuntimeResourceKind.SwarmService)
                return;

            switch (relation)
            {
                case RelationType.SwarmPublishedPort:
                    node.SwarmDiagramManagesPublishedPorts = true;
                    break;
                case RelationType.VolumeMount:
                    node.SwarmDiagramManagesMounts = true;
                    break;
                case RelationType.SwarmSecretReference:
                    node.SwarmDiagramManagesSecrets = true;
                    break;
                case RelationType.SwarmConfigReference:
                    node.SwarmDiagramManagesConfigs = true;
                    break;
            }
        }

        private static void RestoreSavedNetworkOptionKeys(SheetViewModel sheet)
        {
            // Previous saves keyed the options by title. Use the already restored
            // membership and transfer only keys that identify exactly one group.
            GroupViewModel[] groups = sheet.Groups.Where(group => group.Type == GroupType.Network).ToArray();
            var reservedKeys = groups.SelectMany(group => new[] { group.NetworkOptionsKey, group.DockerNetworkId })
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var names = groups
                .SelectMany(group => new[] { group.Title, group.DockerNetworkName }
                    .Where(name => !string.IsNullOrWhiteSpace(name) && !reservedKeys.Contains(name))
                    .Distinct(StringComparer.Ordinal).Select(name => (Name: name, Group: group)))
                .ToLookup(entry => entry.Name, StringComparer.Ordinal);
            foreach (var name in names.Where(matches => matches.Count() == 1))
            {
                GroupViewModel group = name.First().Group;
                foreach (NodeViewModel node in group.ContainedNodes)
                    node.Network.MoveOptions(name.Key, group.NetworkOptionsKey);
            }
        }

        private static DiagramFile DeserializeAndValidateDiagram(string json) => DeserializeDiagram(json, portable: false);

        private static DiagramFile DeserializeDiagram(string json, bool portable)
        {
            using JsonDocument document = JsonDocument.Parse(json);
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("Docker Diagram 파일의 최상위 값은 JSON 객체여야 합니다.");

            if (!root.TryGetProperty(nameof(DiagramFile.Sheets), out JsonElement sheetsElement) ||
                sheetsElement.ValueKind != JsonValueKind.Array)
            {
                throw new InvalidDataException(
                    "Docker Diagram 파일에 필수 Sheets 배열이 없습니다. 다른 종류의 JSON 파일일 수 있습니다.");
            }

            if (portable && !root.TryGetProperty(nameof(DiagramFile.Version), out _))
                throw new InvalidDataException("프로젝트 JSON의 버전이 없습니다.");

            if (root.TryGetProperty(nameof(DiagramFile.Version), out JsonElement versionElement))
            {
                if (versionElement.ValueKind != JsonValueKind.String ||
                    !Version.TryParse(versionElement.GetString(), out Version? fileVersion))
                {
                    throw new InvalidDataException("Docker Diagram 파일 버전 형식이 올바르지 않습니다.");
                }

                Version supportedVersion = Version.Parse(DiagramFile.CurrentVersion);
                if (fileVersion > supportedVersion)
                {
                    throw new InvalidDataException(
                        $"이 파일은 더 새로운 Docker Diagram 버전({fileVersion})에서 만들어졌습니다. " +
                        $"현재 지원 버전은 {supportedVersion}까지입니다.");
                }
            }

            DiagramFile? fileData = JsonSerializer.Deserialize<DiagramFile>(json, portable ? PortablePayloadOptions : null);
            if (fileData?.Sheets == null)
                throw new InvalidDataException("Docker Diagram 파일 내용을 읽을 수 없습니다.");

            for (int i = 0; i < fileData.Sheets.Count; i++)
            {
                SheetData sheet = fileData.Sheets[i];
                JsonElement savedSheet = sheetsElement[i];
                if (!portable && string.IsNullOrWhiteSpace(sheet.WorkspaceId) &&
                    savedSheet.TryGetProperty(nameof(SheetData.Profile), out JsonElement profile) &&
                    profile.ValueKind == JsonValueKind.Object &&
                    profile.TryGetProperty(nameof(ConnectionProfile.ProfileId), out JsonElement id) &&
                    id.ValueKind == JsonValueKind.String &&
                    !string.IsNullOrWhiteSpace(id.GetString()))
                {
                    sheet.WorkspaceId = id.GetString();
                }
            }

            fileData.WasSynchronizationMetadataMigrated = NormalizeSynchronizationMetadata(fileData);

            return fileData;
        }

        private static bool NormalizeSynchronizationMetadata(DiagramFile fileData)
        {
            bool migrated = false;
            var sheetIds = new HashSet<string>(StringComparer.Ordinal);

            foreach (SheetData sheet in fileData.Sheets)
            {
                sheet.Nodes ??= [];
                sheet.Groups ??= [];
                sheet.Connections ??= [];
                sheet.ResourceBindings ??= [];
                sheet.SyncIssues ??= [];
                sheet.OfflineChangedBindingIds ??= [];

                if (sheet.SynchronizationMetadataVersion < 0 ||
                    sheet.SynchronizationMetadataVersion > SheetData.CurrentSynchronizationMetadataVersion)
                {
                    throw new InvalidDataException(
                        $"'{sheet.Title}' 시트의 동기화 데이터 버전({sheet.SynchronizationMetadataVersion})을 지원하지 않습니다.");
                }

                if (sheet.SynchronizationMetadataVersion == 0)
                {
                    migrated = true;
                    sheet.SynchronizationMetadataVersion = SheetData.CurrentSynchronizationMetadataVersion;
                    sheet.SheetId = CreateUniqueIdentifier(sheetIds);
                    sheet.SyncParticipation = SheetSyncParticipation.Included;
                    sheet.SyncCondition = SheetSyncCondition.Clean;
                    sheet.DesiredRevision = 0;
                    sheet.AppliedRevision = 0;
                    sheet.LastSyncVerifiedAtUtc = null;
                    sheet.HasEverApplied = HasLegacyRuntimeAssociation(sheet);
                    sheet.ResourceBindings.Clear();
                    sheet.SyncIssues.Clear();
                    sheet.OfflineChangedBindingIds.Clear();

                    foreach (NodeData node in sheet.Nodes)
                    {
                        node.SyncBindingId = Guid.NewGuid().ToString("N");
                        node.ResourceOwnership = DiagramResourceOwnership.LocalOnly;
                        node.ResourceSyncState = DiagramResourceSyncState.LocalOnly;
                        node.RuntimeResourceId = node.DockerId ?? string.Empty;
                        node.OwnershipLabel = string.Empty;
                        node.LastAppliedFingerprint = string.Empty;
                        node.LastSyncVerifiedAtUtc = null;
                        node.HasEverApplied = !string.IsNullOrWhiteSpace(node.DockerId);
                        node.LastSyncError = string.Empty;
                    }

                    foreach (GroupData group in sheet.Groups)
                    {
                        group.SyncBindingId = Guid.NewGuid().ToString("N");
                        group.ResourceOwnership = DiagramResourceOwnership.LocalOnly;
                        group.ResourceSyncState = DiagramResourceSyncState.LocalOnly;
                        group.RuntimeResourceId = string.Empty;
                        group.OwnershipLabel = string.Empty;
                        group.LastAppliedFingerprint = string.Empty;
                        group.LastSyncVerifiedAtUtc = null;
                        group.HasEverApplied = group.Type == GroupType.Network &&
                                               group.BindingState == RuntimeBindingState.Bound;
                        group.LastSyncError = string.Empty;
                    }

                    continue;
                }

                ValidateCurrentSynchronizationMetadata(sheet, sheetIds);
            }

            return migrated;
        }

        private static void ValidateCurrentSynchronizationMetadata(
            SheetData sheet,
            HashSet<string> sheetIds)
        {
            if (string.IsNullOrWhiteSpace(sheet.SheetId) || !sheetIds.Add(sheet.SheetId))
            {
                throw new InvalidDataException(
                    $"'{sheet.Title}' 시트의 동기화 식별자가 비어 있거나 다른 시트와 중복됩니다.");
            }

            var itemBindingIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (string bindingId in sheet.Nodes.Select(node => node.SyncBindingId)
                         .Concat(sheet.Groups.Select(group => group.SyncBindingId)))
            {
                if (string.IsNullOrWhiteSpace(bindingId) || !itemBindingIds.Add(bindingId))
                {
                    throw new InvalidDataException(
                        $"'{sheet.Title}' 시트에 비어 있거나 중복된 리소스 동기화 식별자가 있습니다.");
                }
            }

            var registeredBindingIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (DiagramResourceBinding binding in sheet.ResourceBindings)
            {
                if (string.IsNullOrWhiteSpace(binding.BindingId) ||
                    !registeredBindingIds.Add(binding.BindingId))
                {
                    throw new InvalidDataException(
                        $"'{sheet.Title}' 시트에 비어 있거나 중복된 Docker 리소스 바인딩이 있습니다.");
                }
            }
        }

        private static bool HasLegacyRuntimeAssociation(SheetData sheet) =>
            sheet.Nodes.Any(node => !string.IsNullOrWhiteSpace(node.DockerId)) ||
            sheet.Groups.Any(group =>
                group.Type == GroupType.Network &&
                group.BindingState == RuntimeBindingState.Bound);

        private static string CreateUniqueIdentifier(HashSet<string> existingIds)
        {
            string identifier;
            do
            {
                identifier = Guid.NewGuid().ToString("N");
            }
            while (!existingIds.Add(identifier));

            return identifier;
        }

        private sealed record StagedConnection(
            ConnectionProfile Profile,
            IDockerService DockerService,
            bool OwnsService);

        /// <summary>
        /// 프로그램이 다시 켜졌을 때 마지막으로 작업하던 파일을 자동으로 불러오기 위해 경로를 레지스트리/설정에 저장합니다.
        /// </summary>
        private static void SaveLastFilePath(string path)
        {
            try
            {
                Properties.Settings.Default.LastFilePath = path;
                Properties.Settings.Default.Save();
            }
            catch (Exception ex)
            {
                AppLog.Warning($"최근 파일 경로 저장 실패: {path}", ex);
            }
        }
    }
}
