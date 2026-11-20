using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using DockerDiagram.Common;
using DockerDiagram.Contracts;
using DockerDiagram.Models;

namespace DockerDiagram.Infrastructure
{
    public sealed class JsonResidualResourceCleanupStore : IResidualResourceCleanupStore
    {
        private static readonly JsonSerializerOptions SerializerOptions = new()
        {
            WriteIndented = true,
            PropertyNameCaseInsensitive = true,
            Converters = { new JsonStringEnumConverter() }
        };

        private readonly string _filePath;
        private bool _loadFailed;

        public string? ErrorMessage { get; private set; }

        public JsonResidualResourceCleanupStore(string? filePath = null)
        {
            _filePath = string.IsNullOrWhiteSpace(filePath)
                ? Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "DockerDiagram",
                    "residual-cleanup.json")
                : Path.GetFullPath(filePath);
        }

        public IReadOnlyList<ResidualCleanupOperation> Load()
        {
            try
            {
                string json = File.ReadAllText(_filePath);
                var operations = JsonSerializer.Deserialize<List<ResidualCleanupOperation>>(json, SerializerOptions)
                    ?? throw new JsonException("정리 기록은 작업 목록이어야 합니다.");
                if (operations.Any(operation => operation == null || operation.Targets == null ||
                        operation.Targets.Any(target => target == null)))
                    throw new JsonException("정리 기록에 비어 있는 작업 또는 리소스가 있습니다.");
                return operations;
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                return [];
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                _loadFailed = true;
                ErrorMessage = $"저장된 정리 기록을 읽지 못했습니다. 원본 파일을 보존했으며 새 기록은 현재 실행 중에만 유지됩니다. ({_filePath})";
                AppLog.Warning("잔여 Docker 리소스 정리 기록을 불러오지 못했습니다.", ex);
                return [];
            }
        }

        public void Save(IReadOnlyCollection<ResidualCleanupOperation> operations)
        {
            ArgumentNullException.ThrowIfNull(operations);
            if (_loadFailed)
                return;

            ResidualCleanupOperation[] pending = operations
                .Where(operation => !operation.IsResolved && operation.Targets.Count > 0)
                .Select(operation => new ResidualCleanupOperation
                {
                    OperationId = operation.OperationId,
                    Origin = operation.Origin,
                    Description = operation.Description,
                    InitialFailureMessage = operation.InitialFailureMessage,
                    CreatedAtUtc = operation.CreatedAtUtc,
                    UpdatedAtUtc = operation.UpdatedAtUtc,
                    ConnectionProfileId = operation.ConnectionProfileId,
                    ConnectionIdentity = operation.ConnectionIdentity,
                    ConnectionName = operation.ConnectionName,
                    ConnectionType = operation.ConnectionType,
                    RuntimeKind = operation.RuntimeKind,
                    SheetTitle = operation.SheetTitle,
                    Targets = operation.Targets
                        .Where(target => !target.IsResolved)
                        .ToList()
                })
                .ToArray();

            try
            {
                string? directory = Path.GetDirectoryName(_filePath);
                if (string.IsNullOrWhiteSpace(directory))
                    throw new InvalidOperationException("잔여 리소스 저장 폴더를 확인할 수 없습니다.");

                Directory.CreateDirectory(directory);
                if (pending.Length == 0)
                {
                    if (File.Exists(_filePath)) File.Delete(_filePath);
                    ErrorMessage = null;
                    return;
                }

                string temporaryPath = _filePath + ".tmp";
                File.WriteAllText(
                    temporaryPath,
                    JsonSerializer.Serialize(pending, SerializerOptions));
                File.Move(temporaryPath, _filePath, overwrite: true);
                ErrorMessage = null;
            }
            catch (Exception ex)
            {
                ErrorMessage = $"현재 정리 기록을 디스크에 저장하지 못했습니다. ({_filePath})";
                AppLog.Warning("잔여 Docker 리소스 정리 기록을 저장하지 못했습니다.", ex);
            }
        }
    }
}
