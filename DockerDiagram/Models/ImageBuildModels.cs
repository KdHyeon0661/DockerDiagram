namespace DockerDiagram.Models
{
    public enum ImageBuildBackend
    {
        DockerEngineApi,
        Buildx
    }

    public enum ImageBuildOutputType
    {
        DockerImageStore,
        Registry,
        OciArchive,
        DockerArchive,
        LocalDirectory,
        CacheOnly
    }

    public enum ImageBuildProgressPhase
    {
        Preparing,
        Building,
        Exporting,
        Completed,
        Failed,
        Canceled
    }

    public sealed record ImageBuildRequest(
        string ImageReference,
        string BuildContextPath,
        string DockerfilePath,
        ImageBuildBackend Backend = ImageBuildBackend.DockerEngineApi)
    {
        public BuildxImageBuildOptions? BuildxOptions { get; init; }
    }

    public sealed record BuildxImageBuildOptions(
        string BuilderName,
        IReadOnlyList<string> Platforms,
        IReadOnlyDictionary<string, string> BuildArguments,
        string TargetStage,
        bool Pull,
        bool NoCache,
        ImageBuildOutputType OutputType,
        string OutputLocation,
        IReadOnlyList<BuildxBuildSecret>? Secrets = null);

    public enum BuildxSecretSourceType
    {
        File,
        Environment
    }

    public sealed record BuildxBuildSecret(
        string Id,
        BuildxSecretSourceType SourceType,
        string Source);

    public sealed record ImageBuildProgress(
        ImageBuildProgressPhase Phase,
        string Message,
        string Detail,
        double? Percent = null,
        string Error = "")
    {
        public double Value => Math.Clamp(Percent ?? 0, 0, 100);
        public bool IsIndeterminate => !Percent.HasValue;
    }

    public sealed record ImageBuildResult(
        ImageBuildBackend Backend,
        string ImageReference,
        ImageBuildOutputType OutputType,
        string OutputLocation = "",
        string Digest = "")
    {
        public bool UpdatesLocalImageStore => OutputType == ImageBuildOutputType.DockerImageStore;
    }

    public enum BuildxOutputChannel
    {
        StandardOutput,
        StandardError
    }

    public sealed record BuildxOutputLine(BuildxOutputChannel Channel, string Text);

    public sealed record BuildxCommandResult(
        int ExitCode,
        string StandardOutput,
        string StandardError);

    public enum BuildxEndpointMatch
    {
        Unknown,
        MatchesActiveConnection,
        DifferentConnection
    }

    public sealed record BuildxBuilderNodeInfo(
        string Name,
        string Endpoint,
        string Status,
        string BuildKitVersion,
        IReadOnlyList<string> Platforms,
        string Error,
        BuildxEndpointMatch EndpointMatch = BuildxEndpointMatch.Unknown)
    {
        public bool IsAvailable => string.IsNullOrWhiteSpace(Error);
        public bool IsRunning => Status.Equals("running", StringComparison.OrdinalIgnoreCase);
    }

    public sealed record BuildxBuilderInfo(
        string Name,
        bool IsCurrent,
        string Driver,
        string Status,
        string BuildKitVersion,
        IReadOnlyList<string> Platforms,
        string Error,
        IReadOnlyList<BuildxBuilderNodeInfo>? Nodes = null)
    {
        public IReadOnlyList<BuildxBuilderNodeInfo> NodeDetails => Nodes ?? [];
        public bool IsAvailable =>
            !string.IsNullOrWhiteSpace(Name) &&
            string.IsNullOrWhiteSpace(Error) &&
            (NodeDetails.Count == 0 || NodeDetails.Any(node => node.IsAvailable));
        public string DisplayName => IsCurrent ? $"{Name} (현재)" : Name;
        public string EndpointSummary => NodeDetails.Count == 0
            ? string.Empty
            : string.Join(", ", NodeDetails
                .Select(node => node.Endpoint)
                .Where(endpoint => !string.IsNullOrWhiteSpace(endpoint))
                .Distinct(StringComparer.OrdinalIgnoreCase));
        public string AllErrors => string.Join(
            Environment.NewLine,
            new[] { Error }
                .Concat(NodeDetails.Select(node => node.Error))
                .Where(error => !string.IsNullOrWhiteSpace(error))
                .Distinct(StringComparer.Ordinal));
    }

    public sealed record BuildxHostCapabilities(
        bool? SupportsMultiPlatformLocalImages,
        string ImageStoreDescription)
    {
        public static BuildxHostCapabilities Unknown { get; } = new(null, "이미지 저장소 확인 불가");
    }
}
