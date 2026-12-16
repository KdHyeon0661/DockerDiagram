using DockerDiagram.Models;

namespace DockerDiagram.Contracts
{
    public interface IComposeService
    {
        Task<string> ResolveProjectNameAsync(
            string composeFilePath,
            ConnectionProfile profile,
            CancellationToken cancellationToken = default);

        Task<ComposeCommandResult> UpAsync(
            string composeFilePath,
            string projectName,
            ConnectionProfile profile,
            bool updateExisting,
            CancellationToken cancellationToken = default);

        Task<ComposeCommandResult> UpTemplateAsync(
            string composeFilePath,
            string projectName,
            ConnectionProfile profile,
            IReadOnlyDictionary<string, string> environment,
            CancellationToken cancellationToken = default);

        Task<ComposeCommandResult> ListContainerIdsAsync(
            string composeFilePath,
            string projectName,
            ConnectionProfile profile,
            CancellationToken cancellationToken = default);

        Task<ComposeCommandResult> DownTemplateAsync(
            string composeFilePath,
            string projectName,
            ConnectionProfile profile,
            IReadOnlyDictionary<string, string> environment,
            CancellationToken cancellationToken = default);
    }

    public class ComposeCommandResult
    {
        public bool Success { get; set; }
        public int ExitCode { get; set; }
        public string StandardOutput { get; set; } = string.Empty;
        public string StandardError { get; set; } = string.Empty;

        public string CombinedOutput =>
            string.Join(Environment.NewLine, new[] { StandardOutput, StandardError }
                .Where(text => !string.IsNullOrWhiteSpace(text)));
    }
}
