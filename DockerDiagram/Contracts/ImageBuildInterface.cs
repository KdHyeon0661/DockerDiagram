using DockerDiagram.Models;

namespace DockerDiagram.Contracts
{
    public interface IImageBuildBackend
    {
        ImageBuildBackend Backend { get; }

        Task<ImageBuildResult> BuildAsync(
            ImageBuildRequest request,
            IProgress<ImageBuildProgress>? progress = null,
            CancellationToken cancellationToken = default);
    }

    public interface IImageBuildCoordinator
    {
        Task<ImageBuildResult> BuildAsync(
            ImageBuildRequest request,
            IProgress<ImageBuildProgress>? progress = null,
            CancellationToken cancellationToken = default);
    }

    public interface IBuildxCommandRunner
    {
        Task<BuildxCommandResult> RunAsync(
            IReadOnlyList<string> arguments,
            IProgress<BuildxOutputLine>? progress = null,
            CancellationToken cancellationToken = default);
    }

    public interface IBuildxBuilderProvider
    {
        Task<IReadOnlyList<BuildxBuilderInfo>> GetBuildersAsync(CancellationToken cancellationToken = default);
    }

    public interface IBuildxHostCapabilityProvider
    {
        Task<BuildxHostCapabilities> GetCapabilitiesAsync(CancellationToken cancellationToken = default);
    }
}
