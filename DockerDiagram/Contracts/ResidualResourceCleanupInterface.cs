using DockerDiagram.Models;

namespace DockerDiagram.Contracts
{
    public interface IResidualCleanupSource
    {
        event Action<ResidualCleanupOperation>? ResidualCleanupReported;
    }

    public interface IResidualResourceCleanupStore
    {
        string? ErrorMessage => null;
        IReadOnlyList<ResidualCleanupOperation> Load();
        void Save(IReadOnlyCollection<ResidualCleanupOperation> operations);
    }

    public interface IResidualResourceCleanupService : IDisposable
    {
        event EventHandler? Changed;

        string? StorageError { get; }
        IReadOnlyList<ResidualCleanupOperation> GetOperations();

        ResidualCleanupOperation Register(ResidualCleanupOperation operation);

        Task<ResidualCleanupAttemptResult> RetryAsync(
            string operationId,
            IReadOnlyCollection<string>? targetIds,
            ConnectionProfile connectionProfile,
            IDockerService dockerService,
            IProgress<ResidualCleanupProgress>? progress = null,
            CancellationToken cancellationToken = default);

        bool RemoveResolvedOperation(string operationId);
    }
}
