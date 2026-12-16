using System.IO;
using Docker.DotNet.Models;
using DockerDiagram.Common;
using DockerDiagram.Contracts;
using DockerDiagram.Infrastructure;
using DockerDiagram.Models;
using DockerDiagram.ViewModels;

namespace DockerDiagram.ApplicationServices
{
    internal readonly record struct ContainerRecoveryResult(
        bool KeepBackup,
        string UserMessage,
        ResidualCleanupOperation? CleanupOperation,
        bool OriginalRestored = false);

    /// <summary>
    /// Shared rollback and cleanup policy for mount changes that replace a container.
    /// </summary>
    internal static class ContainerReplacementRecovery
    {
        internal const string SnapshotRepository = "dockerdiagram-recreate-snapshot";
        private const string SnapshotReferenceLabel = "com.dockerdiagram.snapshot-ref";
        private const string SnapshotDesignImageLabel = "com.dockerdiagram.snapshot-design-image";

        internal static string? FindManagedSnapshot(string? image, IEnumerable<KeyValuePair<string, string>>? labels) =>
            image?.StartsWith(SnapshotRepository + ":", StringComparison.Ordinal) == true &&
            labels?.Any(pair => pair.Key == SnapshotReferenceLabel && pair.Value == image) == true
                ? image
                : null;

        internal static string GetDesignImage(string? runtimeImage, IEnumerable<KeyValuePair<string, string>>? labels)
        {
            string? designImage = FindManagedSnapshot(runtimeImage, labels) != null
                ? labels?.FirstOrDefault(pair => pair.Key == SnapshotDesignImageLabel).Value
                : null;
            return string.IsNullOrWhiteSpace(designImage) ? runtimeImage ?? string.Empty : designImage;
        }

        internal static void SetSnapshotLabels(IDictionary<string, string> labels, string reference, string designImage)
        {
            labels[SnapshotReferenceLabel] = reference;
            labels[SnapshotDesignImageLabel] = designImage;
        }

        public static async Task<string> CaptureWritableLayerAsync(
            IContainerService containerService,
            string containerId,
            ContainerInspectResponse inspect,
            CancellationToken cancellationToken)
        {
            if (inspect.Config == null || inspect.HostConfig == null)
                throw new InvalidOperationException("컨테이너 재생성에 필요한 inspect 설정이 없습니다.");
            _ = DockerNetworkSafety.ResolveRecreationMode(inspect);

            string tag = $"mount-{Guid.NewGuid():N}";
            string imageId = await containerService.CommitContainerAsync(
                containerId,
                SnapshotRepository,
                tag,
                "DockerDiagram mount reconfiguration",
                "DockerDiagram",
                pause: true,
                cancellationToken: cancellationToken);
            if (string.IsNullOrWhiteSpace(imageId))
                throw new InvalidOperationException("컨테이너의 변경 내용을 이미지로 보존하지 못했습니다.");

            string designImage = GetDesignImage(inspect.Config.Image, inspect.Config.Labels);
            string reference = $"{SnapshotRepository}:{tag}";
            inspect.Config.Labels ??= new Dictionary<string, string>();
            SetSnapshotLabels(inspect.Config.Labels, reference, designImage);
            inspect.Config.Image = reference;
            return imageId;
        }

        public static async Task RemoveUnusedSnapshotAsync(
            IContainerService containerService,
            string originalContainerId,
            string? imageId)
        {
            if (string.IsNullOrWhiteSpace(imageId) || containerService is not IImageService imageService)
                return;

            try
            {
                // 삭제 요청의 결과가 불확실하면 백업 이미지를 보존합니다.
                await containerService.InspectContainerAsync(originalContainerId);
                await imageService.DeleteImageAsync(imageId);
            }
            catch (Exception exception)
            {
                AppLog.Warning($"사용하지 않은 컨테이너 백업 이미지 정리 실패: {imageId}", exception);
            }
        }

        public static void UpdateContainerIdentity(
            NodeViewModel containerNode,
            string originalContainerId,
            string replacementId)
        {
            DateTime verifiedAt = DateTime.UtcNow;
            SheetViewModel? sheet = containerNode.ParentSheet;
            using IDisposable? tracking = sheet?.SuppressSynchronizationTracking();
            containerNode.ContainerId = replacementId;
            containerNode.RuntimeResourceId = replacementId;
            containerNode.LastSyncVerifiedAtUtc = verifiedAt;

            DiagramResourceBinding? binding = sheet?.ResourceBindings.FirstOrDefault(candidate =>
                string.Equals(candidate.BindingId, containerNode.SyncBindingId, StringComparison.Ordinal));
            if (binding == null)
                return;

            if (DiagramSynchronizationOwnership.IsExplicitlyClaimed(binding, originalContainerId))
            {
                string ownershipLabel = DiagramSynchronizationOwnership.CreateExplicitClaim(replacementId);
                containerNode.OwnershipLabel = ownershipLabel;
                binding.OwnershipLabel = ownershipLabel;
            }
            binding.RuntimeResourceId = replacementId;
            binding.LastVerifiedAtUtc = verifiedAt;
        }

        public static async Task<ContainerRecoveryResult> RecoverAsync(
            NodeViewModel containerNode,
            IContainerService containerService,
            string originalContainerId,
            ContainerInspectResponse? inspect,
            bool originalRemoved,
            bool wasRunning,
            string? replacementId,
            bool refreshNodeDetails = true)
        {
            ResidualCleanupOperation? cleanupOperation = null;
            if (originalRemoved && inspect != null)
            {
                try
                {
                    if (!string.IsNullOrWhiteSpace(replacementId))
                    {
                        try
                        {
                            await containerService.RemoveContainerAsync(replacementId);
                        }
                        catch (Exception cleanupException) when (
                            DockerErrorClassifier.IsNotFound(cleanupException))
                        {
                            AppLog.Info($"교체 컨테이너가 이미 정리되었습니다: {replacementId}");
                        }
                        catch (Exception cleanupException)
                        {
                            AppLog.Warning(
                                $"실패한 교체 컨테이너 '{replacementId}' 정리 실패",
                                cleanupException);
                            cleanupOperation = CreateCleanupOperation(
                                containerNode,
                                replacementId,
                                cleanupException);
                        }
                    }

                    string restoredId = await containerService.RecreateContainerFromInspectAsync(
                        inspect.Name,
                        inspect,
                        inspect.HostConfig?.Binds?.ToList() ?? [],
                        wasRunning);
                    if (refreshNodeDetails)
                    {
                        UpdateContainerIdentity(containerNode, originalContainerId, restoredId);
                        await containerNode.RefreshDetailsAsync();
                    }
                    else
                    {
                        containerNode.ContainerId = restoredId;
                    }
                    return new ContainerRecoveryResult(
                        KeepBackup: false,
                        UserMessage: "\n원본 컨테이너를 복구했습니다.",
                        CleanupOperation: cleanupOperation,
                        OriginalRestored: true);
                }
                catch (Exception recoveryException)
                {
                    AppLog.Error("원본 컨테이너 자동 복구 실패", recoveryException);
                    return new ContainerRecoveryResult(
                        KeepBackup: true,
                        UserMessage:
                            $"\n원본 컨테이너 자동 복구도 실패했습니다: " +
                            recoveryException.GetBaseException().Message,
                        CleanupOperation: cleanupOperation);
                }
            }

            if (wasRunning)
            {
                try
                {
                    await containerService.StartContainerAsync(originalContainerId);
                }
                catch (Exception restartException)
                {
                    AppLog.Warning(
                        $"원본 컨테이너 '{originalContainerId}' 재시작 실패",
                        restartException);
                    return new ContainerRecoveryResult(
                        KeepBackup: true,
                        UserMessage:
                            $"\n원본 컨테이너 재시작도 실패했습니다: " +
                            restartException.GetBaseException().Message,
                        CleanupOperation: cleanupOperation);
                }
            }

            return new ContainerRecoveryResult(
                KeepBackup: true,
                UserMessage: string.Empty,
                CleanupOperation: cleanupOperation);
        }

        private static ResidualCleanupOperation? CreateCleanupOperation(
            NodeViewModel containerNode,
            string replacementId,
            Exception exception)
        {
            SheetViewModel? sheet = containerNode.ParentSheet;
            if (sheet == null) return null;

            DateTimeOffset now = DateTimeOffset.UtcNow;
            return new ResidualCleanupOperation
            {
                Origin = ResidualCleanupOrigin.ContainerReplacement,
                Description = $"교체 컨테이너 '{containerNode.Name}' 정리",
                InitialFailureMessage = exception.GetBaseException().Message,
                CreatedAtUtc = now,
                UpdatedAtUtc = now,
                ConnectionProfileId = sheet.Profile.ProfileId,
                ConnectionIdentity = ResidualCleanupConnectionIdentity.Create(sheet.Profile),
                ConnectionName = sheet.Profile.Name,
                ConnectionType = sheet.Profile.Type,
                RuntimeKind = sheet.Profile.RuntimeKind,
                SheetTitle = sheet.Title,
                Targets =
                [
                    new ResidualCleanupTarget
                    {
                        ResourceKind = ResidualCleanupResourceKind.Container,
                        ResourceId = replacementId,
                        ResourceName = containerNode.Name,
                        CreatedByOperation = true,
                        State = DockerErrorClassifier.IsConflict(exception)
                            ? ResidualCleanupState.Blocked
                            : ResidualCleanupState.Failed,
                        AttemptCount = 1,
                        LastError = exception.GetBaseException().Message,
                        LastAttemptedAtUtc = now
                    }
                ]
            };
        }

        public static void DeleteTemporaryDirectory(string path)
        {
            if (!Directory.Exists(path))
                return;

            try
            {
                Directory.Delete(path, recursive: true);
            }
            catch (Exception cleanupException)
            {
                AppLog.Warning($"임시 백업 폴더 정리 실패: {path}", cleanupException);
            }
        }
    }
}
