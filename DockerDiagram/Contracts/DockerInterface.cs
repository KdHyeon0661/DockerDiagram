using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Docker.DotNet.Models;
using DockerDiagram.ApplicationServices;
using DockerDiagram.Models;

namespace DockerDiagram.Contracts
{
    public interface IDockerServiceFactory : IDisposable
    {
        IDockerService Create(ConnectionProfile profile);
        void Register(IDockerService service);
        bool Release(IDockerService service);
        void ReleaseAll();
    }

    /// <summary>
    /// 도커 엔진과의 통신을 담당하는 최상위 서비스 인터페이스입니다.
    /// 하위 서비스(컨테이너, 볼륨, 네트워크, 이미지, 시스템)들을 하나로 묶어 제공하며, 자원 해제(IDisposable)를 지원합니다.
    /// </summary>
    public interface IDockerService : IContainerService, IVolumeService, INetworkService, IImageService, ISystemService, ISwarmService, IKubernetesService, IDisposable
    {
    }

    /// <summary>
    /// 컨테이너의 생성, 실행, 중지, 삭제 등 전체 생명주기를 관리하는 인터페이스입니다.
    /// </summary>
    public interface IContainerService
    {
        Task<List<DockerContainer>> GetContainersAsync(CancellationToken cancellationToken = default);
        Task<ContainerInspectResponse> InspectContainerAsync(string containerId, CancellationToken cancellationToken = default);
        Task StartContainerAsync(string id);
        Task StopContainerAsync(string id);
        Task PauseContainerAsync(string id);
        Task UnpauseContainerAsync(string id);
        Task RestartContainerAsync(string id);
        Task KillContainerAsync(string id, string signal = "SIGKILL");
        Task RenameContainerAsync(string id, string newName, CancellationToken cancellationToken = default);
        Task RemoveContainerAsync(string id, CancellationToken cancellationToken = default);
        Task<string> CommitContainerAsync(string containerId, string repository, string tag, string comment, string author, bool pause, CancellationToken cancellationToken = default);
        Task ExportContainerAsync(string containerId, string tarFilePath, CancellationToken cancellationToken = default);

        Task<string> CreateAndStartContainerAsync(string name, string image, string tag, List<string> ports, List<string> envs, List<string> volumes, string restartPolicy, long memoryMb, double cpuCount, string command = "", bool tty = false, string networkName = "", Dictionary<string, string>? labels = null, IProgress<ContainerCreationProgress>? progress = null, CancellationToken cancellationToken = default);
        Task<string> CreateAndStartContainerAsync(
            string name,
            string image,
            string tag,
            List<string> ports,
            List<string> envs,
            IReadOnlyList<ContainerMountSpec> mounts,
            string restartPolicy,
            long memoryMb,
            double cpuCount,
            string command = "",
            bool tty = false,
            string networkName = "",
            Dictionary<string, string>? labels = null,
            IProgress<ContainerCreationProgress>? progress = null,
            CancellationToken cancellationToken = default,
            ContainerNetworkOptions? primaryNetworkOptions = null);
        Task<string> CreateContainerAsync(
            string name,
            string image,
            string tag,
            List<string> ports,
            List<string> envs,
            IReadOnlyList<ContainerMountSpec> mounts,
            string restartPolicy,
            long memoryMb,
            double cpuCount,
            string command = "",
            bool tty = false,
            string networkName = "",
            Dictionary<string, string>? labels = null,
            IProgress<ContainerCreationProgress>? progress = null,
            CancellationToken cancellationToken = default,
            ContainerNetworkOptions? primaryNetworkOptions = null) =>
            throw new NotSupportedException("이 컨테이너 서비스는 시작하지 않는 생성을 지원하지 않습니다.");
        Task<string> RecreateContainerFromInspectAsync(
            string name,
            ContainerInspectResponse source,
            IList<string> binds,
            bool startContainer,
            IList<Mount>? mounts = null,
            IList<string>? environment = null,
            IDictionary<string, IList<PortBinding>>? portBindings = null,
            IDictionary<string, EmptyStruct>? exposedPorts = null) =>
            throw new NotSupportedException("이 컨테이너 서비스는 inspect 기반 재생성을 지원하지 않습니다.");
        Task UpdateContainerResourcesAsync(string containerId, double cpuCount, long memoryMb);

        Task CopyFromContainerAsync(string containerId, string containerPath, string hostPath, CancellationToken cancellationToken = default);
        Task CopyToContainerAsync(string containerId, string hostPath, string containerPath, CancellationToken cancellationToken = default);
        Task<bool> OpenTerminalAsync(string containerId, CancellationToken cancellationToken = default);
        Task<ExecCommandResult> ExecuteCommandWithOutputAsync(string containerId, string command, CancellationToken cancellationToken = default);
        Task<ContainerStats> GetContainerStatsAsync(string containerId);
        Task<string> GetContainerLogsAsync(string containerId, int tailCount = 500, CancellationToken cancellationToken = default);
        Task<SystemInfoResponse> GetSystemInfoAsync();
        Task StreamContainerLogsAsync(string containerId, Action<string> onLogLineReceived, CancellationToken cancellationToken, int initialTailCount = 100);
    }

    /// <summary>
    /// 데이터를 영구적으로 저장하기 위한 도커 볼륨을 관리하는 인터페이스입니다.
    /// </summary>
    public interface IVolumeService
    {
        Task<List<DockerVolume>> GetVolumesAsync(CancellationToken cancellationToken = default);
        Task<VolumeResponse> InspectVolumeAsync(string name, CancellationToken cancellationToken = default);
        Task CreateVolumeAsync(string name, string driver, CancellationToken cancellationToken = default);
        Task CreateVolumeAsync(VolumeCreateOptions options, CancellationToken cancellationToken = default);
        Task RemoveVolumeAsync(string name, bool force = false, CancellationToken cancellationToken = default);
        Task<List<string>> GetContainersUsingVolumeAsync(string volumeName, CancellationToken cancellationToken = default);
        Task<List<VolumeUsageInfo>> GetVolumeUsageDetailsAsync(string volumeName, CancellationToken cancellationToken = default);
        Task BackupVolumeAsync(string volumeName, string hostTarFilePath, CancellationToken cancellationToken = default);
        Task RestoreVolumeAsync(string volumeName, string hostTarFilePath, CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// 컨테이너 간 통신을 위한 도커 네트워크(다이어그램의 그룹)를 관리하는 인터페이스입니다.
    /// </summary>
    public interface INetworkService
    {
        Task<List<DockerNetworkGroup>> GetNetworksAsync(CancellationToken cancellationToken = default);
        Task<NetworkResponse> InspectNetworkAsync(string networkId, CancellationToken cancellationToken = default);
        Task<string> CreateNetworkAsync(string name, string driver, CancellationToken cancellationToken = default);
        Task<string> CreateNetworkAsync(NetworkCreateOptions options, CancellationToken cancellationToken = default);
        Task RemoveNetworkAsync(string id, CancellationToken cancellationToken = default);
        Task ConnectNetworkAsync(string networkId, string containerId, ContainerNetworkOptions? options = null, CancellationToken cancellationToken = default);
        Task DisconnectNetworkAsync(string networkId, string containerId, CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// 도커 엔진의 기본 상태를 확인하는 시스템 인터페이스입니다.
    /// </summary>
    public interface ISystemService
    {
        Task<bool> PingAsync(CancellationToken cancellationToken = default);
        Task MonitorDockerEventsAsync(IProgress<Message> progress, CancellationToken cancellationToken);
        Task<SystemDiskUsage> GetSystemDiskUsageAsync();
        Task<DockerPruneResult> PruneAsync(DockerPruneOptions options);
    }

    /// <summary>
    /// 도커 이미지를 관리하는 인터페이스입니다.
    /// </summary>
    public interface IImageService
    {
        Task<List<DockerImage>> GetImagesAsync();
        Task<ImageInspectResponse> InspectImageAsync(string imageReference, CancellationToken cancellationToken = default);
        Task PullImageAsync(string image, string tag, string? username = null, string? password = null, string? serverAddress = null, CancellationToken cancellationToken = default);
        Task DeleteImageAsync(string imageId, bool force = false);
        Task ImportImageFromTarAsync(string tarFilePath, string repository, string tag, string message, CancellationToken cancellationToken = default);
        Task TagImageAsync(string sourceImage, string repository, string tag, bool force = true, CancellationToken cancellationToken = default);
        Task PushImageAsync(string repository, string tag, string? username = null, string? password = null, string? serverAddress = null, CancellationToken cancellationToken = default);
        Task SaveImageAsync(string image, string expectedImageId, string tarFilePath, CancellationToken cancellationToken = default);
        Task LoadImageFromTarAsync(string tarFilePath, CancellationToken cancellationToken = default);
        Task BuildImageAsync(string targetImageName, string buildContextPath, string dockerfilePath, IProgress<JSONMessage>? progress = null, CancellationToken cancellationToken = default);
        Task<List<ImageSearchResponse>> SearchImagesAsync(string term, int limit = 20);
        Task<ContainerImageMetadata?> GetImageMetadataAsync(
            string imageReference,
            string? username = null,
            string? password = null,
            string? serverAddress = null,
            CancellationToken cancellationToken = default);
        Task PullImageWithProgressAsync(string image, string tag, IProgress<JSONMessage> progress, string? username = null, string? password = null, string? serverAddress = null, CancellationToken cancellationToken = default);
    }

    public interface ISwarmService
    {
        Task<SwarmClusterState> GetSwarmStateAsync(CancellationToken cancellationToken = default);
        Task<string> InitializeSwarmAsync(SwarmInitializeOptions options, CancellationToken cancellationToken = default);
        Task<SwarmJoinTokens> GetJoinTokensAsync(CancellationToken cancellationToken = default);
        Task JoinSwarmAsync(SwarmJoinOptions options, CancellationToken cancellationToken = default);
        Task LeaveSwarmAsync(bool force = false, CancellationToken cancellationToken = default);
        Task<List<DockerContainer>> GetSwarmServicesAsync();
        Task<List<DockerSwarmNode>> GetSwarmNodesAsync();
        Task<List<DockerSwarmTask>> GetSwarmServiceTasksAsync(string serviceId);
        Task<SwarmServiceTaskSnapshot> GetSwarmServiceTaskSnapshotAsync(string serviceId);
        Task<object> InspectSwarmServiceRawAsync(string serviceId);
        Task ScaleSwarmServiceAsync(string serviceId, ulong replicas);
        Task RemoveSwarmServiceAsync(string serviceId);
    }

    public interface IKubernetesService
    {
        Task<List<DockerContainer>> GetKubernetesPodsAsync();
        Task<List<DockerContainer>> GetKubernetesDeploymentsAsync();
        Task<List<DockerContainer>> GetKubernetesReplicaSetsAsync();
        Task<List<DockerContainer>> GetKubernetesServicesAsync();
        Task<List<DockerContainer>> GetKubernetesConfigMapsAsync();
        Task<List<DockerContainer>> GetKubernetesSecretsAsync();
        Task<List<DockerContainer>> GetKubernetesIngressesAsync();
        Task<List<DockerContainer>> GetKubernetesPersistentVolumeClaimsAsync();
        Task<List<DockerKubernetesNode>> GetKubernetesNodesAsync();
        Task<object> InspectKubernetesPodRawAsync(string namespaceName, string podName);
        Task<object> InspectKubernetesResourceRawAsync(string apiResource, string namespaceName, string resourceName);
        Task<string> GetKubernetesResourceYamlAsync(string apiResource, string namespaceName, string resourceName);
        Task<string> DescribeKubernetesResourceAsync(string apiResource, string namespaceName, string resourceName);
        Task<string> GetKubernetesPodYamlAsync(string namespaceName, string podName);
        Task<string> DescribeKubernetesPodAsync(string namespaceName, string podName);
        Task<string> GetKubernetesPodLogsAsync(string namespaceName, string podName, int tailCount = 500);
        Task ScaleKubernetesDeploymentAsync(string namespaceName, string deploymentName, int replicas, string expectedUid);
        Task RolloutRestartKubernetesResourceAsync(string apiResource, string namespaceName, string resourceName, string expectedUid);
        Task DeleteKubernetesResourceAsync(string apiResource, string namespaceName, string resourceName, string expectedUid);
        Task<KubernetesManifestReview> ReviewKubernetesManifestAsync(string manifestPath);
        Task ApplyKubernetesManifestAsync(KubernetesManifestReview review);
        void OpenKubernetesLogsFollow(string namespaceName, string podName);
        void OpenKubernetesPortForward(string apiResource, string namespaceName, string resourceName, int localPort, int remotePort);
    }
}
