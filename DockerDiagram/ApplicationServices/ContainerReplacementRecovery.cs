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
                    containerNode.ContainerId = restoredId;
                    if (refreshNodeDetails)
                        await containerNode.RefreshDetailsAsync();
                    return new ContainerRecoveryResult(
                        KeepBackup: false,
                        UserMessage: "\n원본 컨테이너 설정은 복구했습니다.",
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
