using Docker.DotNet.Models;
using DockerDiagram.Contracts;
using DockerDiagram.Models;

namespace DockerDiagram.Infrastructure
{
    public sealed class DockerBuildxHostCapabilityProvider : IBuildxHostCapabilityProvider
    {
        private readonly IContainerService _containerService;

        public DockerBuildxHostCapabilityProvider(IContainerService containerService)
        {
            _containerService = containerService ?? throw new ArgumentNullException(nameof(containerService));
        }

        public async Task<BuildxHostCapabilities> GetCapabilitiesAsync(
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            SystemInfoResponse info = await _containerService.GetSystemInfoAsync();
            cancellationToken.ThrowIfCancellationRequested();

            string driverType = FindDriverStatusValue(info.DriverStatus, "driver-type");
            bool? supportsMultiPlatform = string.IsNullOrWhiteSpace(driverType)
                ? null
                : driverType.Contains("containerd.snapshotter", StringComparison.OrdinalIgnoreCase);
            string description = !string.IsNullOrWhiteSpace(driverType)
                ? driverType
                : string.IsNullOrWhiteSpace(info.Driver)
                    ? "이미지 저장소 확인 불가"
                    : info.Driver;
            return new BuildxHostCapabilities(supportsMultiPlatform, description);
        }

        internal static string FindDriverStatusValue(
            IEnumerable<string[]>? driverStatus,
            string key)
        {
            if (driverStatus == null) return string.Empty;

            foreach (string[] entry in driverStatus)
            {
                if (entry.Length >= 2 && entry[0].Equals(key, StringComparison.OrdinalIgnoreCase))
                    return entry[1].Trim();
            }

            return string.Empty;
        }
    }
}
